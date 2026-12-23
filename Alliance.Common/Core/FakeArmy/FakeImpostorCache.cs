#if !SERVER
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using Alliance.Common.Core.Utils;
using static Alliance.Common.Utilities.Logger;
using Path = System.IO.Path;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>Generates and caches impostor atlas textures for the FakeAgent Lod2 tier: 
	/// a LOD1 fake is rendered view x pose into a per-key tableau whose render-target alpha IS the transparency, 
	/// persisted as PNGs keyed by character/culture/colors/mounted.</summary>
	public static class FakeImpostorCache
	{
		internal class Request
		{
			public string Key;
			public AllianceData.CharacterDefinition Character;
			public string CultureId;
			public bool SwapColors;
			public int EquipmentSeed;
			public bool Mounted;
			public float CaptureScale = 1f;
		}

		private static readonly Queue<Request> _pending = new Queue<Request>();
		private static readonly Dictionary<string, Texture> _textures = new Dictionary<string, Texture>();
		private static readonly List<FakeAgent> _waitingImpostors = new List<FakeAgent>();
		/// <summary>Original request per key, so a failed key can be re-queued for a fresh capture.</summary>
		private static readonly Dictionary<string, Request> _requestByKey = new Dictionary<string, Request>();
		private static readonly Dictionary<string, int> _recaptureCounts = new Dictionary<string, int>();
		private static readonly HashSet<string> _inFlight = new HashSet<string>(StringComparer.Ordinal);

		private static TableauView _activeView;
		private static Texture _activeTexture;
		private static FakeAgent _model;
		private enum Phase { Idle, Spawning, WaitingRender }
		private static Phase _phase = Phase.Idle;
		private static Request _current;
		private static int _renderFrames;
		private static int _tableauIndex;
		private static int _viewIndex;
		/// <summary>True while the dumped view waits for the async save to drain.</summary>
		private static bool _viewDumped;
		private static int _graceFrames;
		private static int _captureFrame;

		/// <summary>Impostor views packed into one atlas, captured by rotating the model in 45° steps.</summary>
		internal const int ViewCount = 8;
		/// <summary>Per-tile capture resolution; the atlas is (ViewCount + 1) tiles wide and WalkFrameCount tiles tall.</summary>
		internal const int TileWidth = 128;
		internal const int TileHeight = 256;
		internal const int AtlasWidth = (ViewCount + 1) * TileWidth;
		internal const int AtlasHeight = WalkFrameCount * TileHeight;
		/// <summary>UV inset (atlas pixels) per tile, so bilinear sampling never reaches the neighbouring tile.</summary>
		private const float TileInsetPixels = 2f;
		/// <summary>Walk-cycle poses sampled per view (grid rows); the movers' args offset wraps over exactly these rows.</summary>
		internal const int WalkFrameCount = 16;
		/// <summary>Frame index of the idle pose, which lives in the atlas idle column (left strip).</summary>
		internal const int IdleFrame = 16;
		internal const int FrameCount = WalkFrameCount + 1;

		/// <summary>Atlas tile UV rectangle of a frame index and view (the idle frame selects the left strip).</summary>
		internal static void GetTileUv(int view, int frame, out float uMin, out float uMax, out float vMin, out float vMax)
		{
			view &= ViewCount - 1;
			frame %= FrameCount;
			if (frame < 0) frame += FrameCount;
			float uInset = TileInsetPixels / AtlasWidth;
			float vInset = TileInsetPixels / AtlasHeight;
			bool idle = frame >= WalkFrameCount;
			int column = idle ? 0 : 1 + view;
			int row = idle ? view : frame;
			uMin = (float)column / (ViewCount + 1) + uInset;
			uMax = (float)(column + 1) / (ViewCount + 1) - uInset;
			vMax = 1f - (float)row / WalkFrameCount - vInset;
			vMin = vMax - 1f / WalkFrameCount + 2f * vInset;
		}

		internal static void GetViewUv(int view, out float uMin, out float uMax, out float vMin, out float vMax) =>
			GetTileUv(view, IdleFrame, out uMin, out uMax, out vMin, out vMax);

		/// <summary>Texture-scaler args for an atlas tile, under the calibrated semantics UV' = UV * (x,y) + (z,w) 
		/// (z: view column shift, w: pose row shift).</summary>
		internal static void GetTileArgs(int view, int frame, out float x, out float y, out float z, out float w)
		{
			view &= ViewCount - 1;
			frame %= FrameCount;
			if (frame < 0) frame += FrameCount;
			x = 1f;
			y = 1f;
			if (frame >= WalkFrameCount)
			{
				z = 0f;
				w = -(float)view / WalkFrameCount;
				return;
			}
			z = (float)(1 + view) / (ViewCount + 1);
			w = -(float)frame / WalkFrameCount;
		}

		private const float DefaultWalkCycleSeconds = 1f;
		/// <summary>Per-key walk clip duration (seconds); the dwell per pose is duration / WalkFrameCount.</summary>
		private static readonly Dictionary<string, float> _walkCycleSeconds = new Dictionary<string, float>(StringComparer.Ordinal);
		/// <summary>Per-key lockstep offset (key hash mod WalkFrameCount).</summary>
		private static readonly Dictionary<string, int> _walkFrameOffsetByKey = new Dictionary<string, int>(StringComparer.Ordinal);

		internal static void SetWalkCycleSeconds(string key, float seconds)
		{
			if (string.IsNullOrEmpty(key) || seconds < 0.2f || seconds > 10f) return;
			_walkCycleSeconds[key] = seconds;
			_walkFrameOffsetByKey[key] = (key.GetHashCode() & 0x7fffffff) % WalkFrameCount;
		}

		private static float WalkCycleSeconds(string key)
		{
			if (!string.IsNullOrEmpty(key) && _walkCycleSeconds.TryGetValue(key, out float seconds)) return seconds;
			return DefaultWalkCycleSeconds;
		}

		internal static float GetWalkCycleSeconds(string key) => WalkCycleSeconds(key);

		internal static int GetWalkFrameOffset(string key)
		{
			return key != null && _walkFrameOffsetByKey.TryGetValue(key, out int offset) ? offset : 0;
		}

		/// <summary>Walk pose from the fake's cached cycle/offset; the shared clock is refreshed every 256 calls.</summary>
		internal static int CurrentWalkFrameFor(FakeAgent fake)
		{
			if (_walkCallCounter-- <= 0)
			{
				_walkNow = System.Diagnostics.Stopwatch.GetTimestamp() * (1.0 / System.Diagnostics.Stopwatch.Frequency);
				_walkCallCounter = 256;
			}
			double phase = _walkNow / System.Math.Max(fake._walkCycleSecondsCached, 0.01f) * WalkFrameCount;
			// Counting down plays the captured gait forward (the grid rows map to clip time in reverse).
			// Same formula as the batched movers' pose, so a fake keeps its phase across the individual/batched boundary.
			return ((fake._walkFrameOffsetCached - (int)phase) % WalkFrameCount + WalkFrameCount) % WalkFrameCount;
		}

		private static double _walkNow;
		private static int _walkCallCounter;

		/// <summary>Picks the captured view sector (0 in front) for a heading seen from the camera.</summary>
		internal static int GetViewIndex(float headingYaw, Vec3 origin, Vec3 cameraOrigin)
		{
			Vec3 toCamera = cameraOrigin - origin;
			toCamera.z = 0f;
			if (toCamera.LengthSquared < 0.0001f) return 0;
			float cameraYaw = (float)Math.Atan2(-toCamera.x, toCamera.y);
			float relative = headingYaw - cameraYaw;
			// Normalize to [-PI, PI] before quantizing, so the wrap at 180° lands in view 2.
			relative -= (float)(Math.Round(relative / (2 * Math.PI)) * 2 * Math.PI);
			float sectorSize = (float)(2 * Math.PI / ViewCount);
			// floor(x + 0.5): plain Math.Round's banker's rounding maps the sector boundaries asymmetrically.
			return (int)Math.Floor(relative / sectorSize + 0.5f) & (ViewCount - 1);
		}

		/// <summary>Impostor texture key; the mounted flag is part of it (mounted captures use a wider frame).</summary>
		public static string KeyOf(AllianceData.CharacterDefinition character, string cultureId, bool swapColors, bool mounted)
		{
			return $"{character?.Id}|{cultureId}|{swapColors}|{mounted}";
		}

		public static Texture GetCached(string key)
		{
			return key != null && _textures.TryGetValue(key, out Texture texture) ? texture : null;
		}

		public static Texture GetAnyCached()
		{
			foreach (Texture texture in _textures.Values) return texture;
			return null;
		}

		/// <summary>Walk poses where the legs are together, so a walk-to-idle switch reads as a step settle.</summary>
		internal static bool IsBlendFriendlyPose(int pose)
		{
			pose = ((pose % WalkFrameCount) + WalkFrameCount) % WalkFrameCount;
			return pose == 5 || pose == 6 || pose == 14 || pose == 15;
		}

		public static int PendingTextureCount => _pending.Count + _inFlight.Count;

		/// <summary>The MP client's tableau readback yields R/B-swapped channels; set on MP client hosts so composed atlases counter-swap.</summary>
		public static bool SwapRedBlueCaptures { get; set; }

		/// <summary>True while impostor textures are queued, being captured or being composed; the waiter list is NOT part of this signal.</summary>
		public static bool HasPendingTextures => _current != null || _inFlight.Count > 0 || _pending.Count > 0 || _pendingDumpedKeys.Count > 0;

		public static bool RuntimeGenerationEnabled { get; set; }

		/// <summary>Registers the impostor as a texture waiter and queues a generation request (no-op when the key is already cached or queued); 
		/// returns false when the texture cap was reached. 
		/// Outside a bake session nothing is queued - the impostor is served from disk or stays invisible.</summary>
		public static bool Enqueue(FakeAgent impostor, AllianceData.CharacterDefinition character, string cultureId, bool swapColors, int equipmentSeed, bool mounted)
		{
			string key = KeyOf(character, cultureId, swapColors, mounted);
			if (_textures.ContainsKey(key) || _inFlight.Contains(key) || _pending.Any(r => r.Key == key))
			{
				Register(impostor);
				return true;
			}
			if (!RuntimeGenerationEnabled)
			{
				Register(impostor);
				ServeFromDiskIfAvailable(key);
				return true;
			}
			if (_textures.Count + _pending.Count + _inFlight.Count >= MaxTextures)
			{
				if (!_textureCapLogged)
				{
					_textureCapLogged = true;
					Log($"[FakeImpostorCache] texture cap reached ({MaxTextures}) - further impostor keys reuse a cached texture.", LogLevel.Warning);
				}
				return false;
			}
			Register(impostor);
			Request request = new Request { Key = key, Character = character, CultureId = cultureId, SwapColors = swapColors, EquipmentSeed = equipmentSeed, Mounted = mounted };
			_requestByKey[key] = request;
			_pending.Enqueue(request);
			return true;
		}

		public static void Register(FakeAgent impostor) => _waitingImpostors.Add(impostor);
		public static void Unregister(FakeAgent impostor) => _waitingImpostors.Remove(impostor);

		// One disk-serve attempt per key per session (a missing file will not appear mid-session).
		private static readonly HashSet<string> _diskServeAttempted = new HashSet<string>(StringComparer.Ordinal);
		/// <summary>Session cache for <see cref="IsKeyAvailable"/> (the tier manager must not stat the store every scan); cleared at mission end.</summary>
		private static readonly Dictionary<string, bool> _keyAvailability = new Dictionary<string, bool>(StringComparer.Ordinal);

		/// <summary>True when the key's texture is cached OR a complete persisted atlas exists on disk; 
		/// lets the tier manager demote fakes only when a Lod2 visual actually exists.</summary>
		public static bool IsKeyAvailable(string key)
		{
			if (string.IsNullOrEmpty(key)) return false;
			if (_textures.ContainsKey(key)) return true;
			if (_keyAvailability.TryGetValue(key, out bool available)) return available;
			available = FakeImpostorFiles.IsCompletePng(FakeImpostorFiles.AlphaPath(key))
				&& FakeImpostorFiles.TryLoadFrameHeight(key, out _);
			_keyAvailability[key] = available;
			return available;
		}

		private static void ServeFromDiskIfAvailable(string key)
		{
			if (string.IsNullOrEmpty(key) || !_diskServeAttempted.Add(key)) return;
			if (_textures.ContainsKey(key) || _inFlight.Contains(key)) return;
			try
			{
				if (!TryServeFromPersistedAlpha(key)) return;
				if (_textures.TryGetValue(key, out Texture texture))
				{
					Log($"[FakeImpostorCache] '{key}' served from the pre-baked atlas on disk.", LogLevel.Debug);
					AssignTexture(key, texture);
				}
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] disk serve of '{key}' failed ({ex.Message}).", LogLevel.Debug);
			}
		}

		/// <summary>Queues a generation request WITHOUT a waiting impostor (bake sessions); 
		/// bypasses MaxTextures. Later sessions serve the persisted atlas.</summary>
		public static bool TryEnqueueGeneration(AllianceData.CharacterDefinition character, string cultureId, bool swapColors, int equipmentSeed)
		{
			bool mounted = FakeAgentImpostor.IsMountedRoster(null, character, equipmentSeed);
			string key = KeyOf(character, cultureId, swapColors, mounted);
			if (_textures.ContainsKey(key) || _inFlight.Contains(key) || _pending.Any(r => r.Key == key)) return false;
			Request request = new Request { Key = key, Character = character, CultureId = cultureId, SwapColors = swapColors, EquipmentSeed = equipmentSeed, Mounted = mounted };
			_requestByKey[key] = request;
			_pending.Enqueue(request);
			return true;
		}

		public static int OutstandingGenerationCount => _pending.Count + _inFlight.Count + _pendingDumpedKeys.Count + _engineLoadRetries.Count;

		public static string CurrentCaptureKey => _current?.Key;

		// Generated textures keep engine-side resources alive for the session - cap them.
		private const int MaxTextures = 48;
		private static bool _textureCapLogged;

		/// <summary>Drains the pipeline one impostor at a time; owned by the hosts' OnApplicationTick (the only caller).</summary>
		public static void Tick()
		{
			_tickCostWatch.Restart();
			TickInternal();
			LastTickCostMs = _tickCostWatch.Elapsed.TotalMilliseconds;
		}

		public static double LastTickCostMs { get; private set; }

		private static readonly System.Diagnostics.Stopwatch _tickCostWatch = new System.Diagnostics.Stopwatch();

		private static void TickInternal()
		{
			// Budgeted batch rebuilds + camera-drift re-yaws come first (they never early-return).
			FakeImpostorBatch.Tick(FakeImpostorBatch.LastTickCameraOrigin);
			// Keys served by a fallback decoder: keep asking the native loader for the real,
			// alpha-carrying texture (it can answer a few frames later).
			RetryPendingEngineLoads();
			switch (_phase)
			{
				case Phase.Idle:
					ProcessOneDumpedKey();
					// Try the persisted PNG from a previous session first - a hit skips the whole generation.
					if (_pending.Count > 0 && TryServeFromPersistedAlpha(_pending.Peek().Key))
					{
						Request served = _pending.Dequeue();
						AssignTexture(served.Key, _textures[served.Key]);
						break;
					}
					if (_pending.Count == 0)
					{
						if (!_generationSummaryLogged && _textures.Count > 0)
						{
							_generationSummaryLogged = true;
							Log($"[FakeImpostorCache] impostor generation complete ({_textures.Count} textures cached).", LogLevel.Warning);
						}
						return;
					}
					StartNext(_pending.Dequeue());
					break;
				case Phase.Spawning:
					if (++_settleFrames < ModelSettleFrames) break;
					bool resourcesReady = _model == null || FakeAgentHelper.AreVisualResourcesReady(_model);
					if (!resourcesReady && _settleFrames < MaxSettleFrames) break;
					long settleWallMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _waitingSinceTimestamp) * 1000 / System.Diagnostics.Stopwatch.Frequency;
					if (settleWallMs < MinSettleWallMs) break;
					if (!resourcesReady)
						Log($"[FakeImpostorCache] '{_current?.Key}' resources still not ready after {_settleFrames} frames - capturing anyway.", LogLevel.Warning);
					BeginRender();
					break;
				case Phase.WaitingRender:
					if (_renderFrames >= 2)
					{
						// One dump per view and pose; SaveToFile is asynchronous, so each dump gets grace frames before the model rotates / pose swaps.
						if (!_viewDumped)
						{
							DumpTexture(FakeImpostorFiles.ViewDumpPath(_current.Key, _viewIndex, _captureFrame));
							_viewDumped = true;
							_graceFrames = 2;
						}
						else if (_graceFrames > 0) _graceFrames--;
						else
						{
							if (++_captureFrame >= FrameCount)
							{
								_captureFrame = 0;
								ApplyCapturePose(0);
								if (++_viewIndex >= ViewCount)
								{
									_viewIndex = 0;
									FinishCurrent();
									return;
								}
								FakeImpostorCaptureScene.ApplyCaptureView(_model, _viewIndex);
							}
							else ApplyCapturePose(_captureFrame);
							_renderFrames = 0;
							_viewDumped = false;
						}
					}
					else if (System.Diagnostics.Stopwatch.GetTimestamp() - _waitingSinceTimestamp > System.Diagnostics.Stopwatch.Frequency * 8)
					{
						Log($"[FakeImpostorCache] render callback stalled for '{_current?.Key}' - aborting this impostor.", LogLevel.Warning);
						AbortCurrent();
					}
					break;
			}
		}

		private static bool TryServeFromPersistedAlpha(string key)
		{
			if (_textures.ContainsKey(key)) return false;
			string alphaPath = FakeImpostorFiles.AlphaPath(key);
			if (!File.Exists(alphaPath))
			{
				// No keyed PNG yet: compose the atlas from the per-tile dumps instead of recapturing.
				return TryLoadDumpedAtlas(key);
			}
			try
			{
				if (!FakeImpostorFiles.TryLoadFrameHeight(key, out _)) return false;
				Texture texture = LoadKeyedTexture(key, alphaPath);
				if (texture == null) return false;
				_textures[key] = texture;
				return true;
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] loading the persisted transparent PNG for '{key}' failed ({ex.Message}).", LogLevel.Warning);
				return false;
			}
		}

		private static readonly Queue<string> _pendingDumpedKeys = new Queue<string>();
		private static readonly Dictionary<string, int> _dumpRetryCounts = new Dictionary<string, int>();

		/// <summary>Composes a dumped capture into the atlas and serves it; incomplete dumps are retried, then the key is recaptured.</summary>
		private static void ProcessOneDumpedKey()
		{
			if (_pendingDumpedKeys.Count == 0) return;
			string key = _pendingDumpedKeys.Dequeue();
			try
			{
				if (TryLoadDumpedAtlas(key))
				{
					_dumpRetryCounts.Remove(key);
					_recaptureCounts.Remove(key);
					return;
				}
				int attempts = (_dumpRetryCounts.TryGetValue(key, out int count) ? count : 0) + 1;
				_dumpRetryCounts[key] = attempts;
				if (attempts < MaxDumpRetries)
				{
					_pendingDumpedKeys.Enqueue(key);
					return;
				}
				Log($"[FakeImpostorCache] dumped PNGs for '{key}' never completed - recapturing.", LogLevel.Warning);
				TryRequeueGeneration(key);
			}
			catch (Exception ex)
			{
				int attempts = (_dumpRetryCounts.TryGetValue(key, out int count) ? count : 0) + 1;
				_dumpRetryCounts[key] = attempts;
				if (attempts < MaxDumpRetries) _pendingDumpedKeys.Enqueue(key);
				else
				{
					Log($"[FakeImpostorCache] processing the dumped PNG for '{key}' failed ({ex.Message}) - recapturing.", LogLevel.Warning);
					TryRequeueGeneration(key);
				}
			}
		}

		/// <summary>Composes the atlas from the per-tile dumps and serves it; 
		/// false while any dump is incomplete or the engine loader is not ready yet (caller retries).</summary>
		private static bool TryLoadDumpedAtlas(string key)
		{
			// Also the retry point for async dumps: a tile file appearing one frame late is picked up, not recaptured.
			FakeImpostorFiles.ComposeAtlases(key);
			string alphaPath = FakeImpostorFiles.AlphaPath(key);
			if (!FakeImpostorFiles.IsCompletePng(alphaPath)) return false;
			byte[] pixels = FakeImpostorImage.LoadPngPixels(alphaPath, out int width, out int height);
			FakeImpostorImage.LogSilhouetteFill(key, pixels, width, height, FakeImpostorFiles.GetStoredFrameHeight(key), _requestByKey.TryGetValue(key, out Request silhouetteRequest) ? silhouetteRequest.CaptureScale : 1f);
			// Null = the engine loader is not ready yet; retried.
			Texture keyed = LoadKeyedTexture(key, alphaPath);
			if (keyed == null) return false;
			_textures[key] = keyed;
			_inFlight.Remove(key);
			FakeImpostorFiles.DeleteViewDumps(key);
			AssignTexture(key, keyed);
			return true;
		}

		private const int MaxDumpRetries = 20;
		private const int MaxRecapturesPerKey = 4;
		private const int ModelSettleFrames = 6;
		/// <summary>Upper bound on the resource wait (~1.5 s at 60 fps) so streaming can never stall generation.</summary>
		private const int MaxSettleFrames = 90;
		/// <summary>Wall-clock floor (ms) on the settle: the resource check can pass while texture streaming is still filling the model in.</summary>
		private const int MinSettleWallMs = 2000;

		/// <summary>Self-heal for a permanently failed dump: re-queues a fresh capture of the same key (bounded per session); 
		/// waiting impostors keep their registration.</summary>
		private static void TryRequeueGeneration(string key)
		{
			if (!RuntimeGenerationEnabled) return;
			if (_recaptureCounts.TryGetValue(key, out int count) && count >= MaxRecapturesPerKey) return;
			_recaptureCounts[key] = count + 1;
			if (!_requestByKey.TryGetValue(key, out Request request)) return;
			_pending.Enqueue(request);
			Log($"[FakeImpostorCache] '{key}' re-queued for a fresh capture (attempt {count + 1}/{MaxRecapturesPerKey}).", LogLevel.Warning);
		}

		private static bool _keyedSourceLogged;

		/// <summary>Loads the keyed atlas through <see cref="Texture.CreateTextureFromPath"/> - the only loader that keeps the alpha channel; 
		/// null when the native loader has nothing yet (retry queued).</summary>
		private static Texture LoadKeyedTexture(string key, string pngPath)
		{
			Texture fromPath = TryCreateEngineTextureFromPath(pngPath, FakeImpostorCache.AtlasWidth, FakeImpostorCache.AtlasHeight);
			if (fromPath != null)
			{
				return fromPath;
			}
			ScheduleEngineLoadRetry(key, pngPath);
			return null;
		}

		/// <summary><see cref="Texture.CreateTextureFromPath"/> only accepts User/Application-rooted platform paths, 
		/// so the module-store atlas is staged once into ProgramData; null when the loader has nothing yet (retried).</summary>
		private static Texture TryCreateEngineTextureFromPath(string texturePath, int width, int height)
		{
			string fileName = Path.GetFileName(texturePath);
			if (string.IsNullOrEmpty(fileName)) return null;
			try
			{
				if (!FakeImpostorFiles.TryGetStagingFolder(out PlatformDirectoryPath stagingFolder))
					stagingFolder = new PlatformDirectoryPath(PlatformFileType.Application, "Alliance/Impostors");
				PlatformFilePath relativePath = new PlatformFilePath(stagingFolder, fileName);
				try
				{
					string stagedPath = relativePath.FileFullPath;
					if (!string.IsNullOrEmpty(stagedPath)
						&& !string.Equals(Path.GetFullPath(stagedPath), Path.GetFullPath(texturePath), StringComparison.OrdinalIgnoreCase))
					{
						string stagedDirectory = Path.GetDirectoryName(stagedPath);
						if (!string.IsNullOrEmpty(stagedDirectory)) Directory.CreateDirectory(stagedDirectory);
						File.Copy(texturePath, stagedPath, overwrite: true);
					}
				}
				catch (Exception ex)
				{
					Log($"[FakeImpostorCache] staging '{fileName}' for the engine loader failed ({ex.Message}).", LogLevel.Debug);
				}
				return TryLoadPlatformPath(relativePath, fileName, width, height);
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] CreateTextureFromPath of '{Path.GetFileName(texturePath)}' failed ({ex.Message}) - trying in-memory decoders.", LogLevel.Warning);
				return null;
			}
		}

		private static Texture TryLoadPlatformPath(PlatformFilePath path, string fileName, int width, int height)
		{
			Texture texture = Texture.CreateTextureFromPath(path);
			if (texture == null) return null;
			// A streamed texture can report 0 until loaded; only reject a WRONG size.
			if (texture.Width > 0 && texture.Height > 0 && (texture.Width != width || texture.Height != height))
			{
				Log($"[FakeImpostorCache] texture loader returned {texture.Width}x{texture.Height} for '{fileName}' (expected {width}x{height}) - falling back.", LogLevel.Warning);
				return null;
			}
			return texture;
		}

		private sealed class EngineLoadRetry
		{
			public string Key;
			public string FilePath;
			public int Attempts;
		}

		private static readonly Dictionary<string, EngineLoadRetry> _engineLoadRetries =
			new Dictionary<string, EngineLoadRetry>();

		private static void ScheduleEngineLoadRetry(string key, string filePath)
		{
			if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(filePath)) return;
			_engineLoadRetries[key] = new EngineLoadRetry { Key = key, FilePath = filePath };
		}

		private static void RetryPendingEngineLoads()
		{
			if (_engineLoadRetries.Count == 0) return;
			List<EngineLoadRetry> finished = null;
			foreach (EngineLoadRetry retry in _engineLoadRetries.Values)
			{
				retry.Attempts++;
				Texture texture = null;
				if (File.Exists(retry.FilePath))
				{
					texture = TryCreateEngineTextureFromPath(retry.FilePath, FakeImpostorCache.AtlasWidth, FakeImpostorCache.AtlasHeight);
				}
				if (texture != null)
				{
					_textures[retry.Key] = texture;
					AssignTexture(retry.Key, texture);
					Log($"[FakeImpostorCache] engine texture loader served '{Path.GetFileName(retry.FilePath)}' after {retry.Attempts} frame(s) - impostor active.", LogLevel.Warning);
					(finished ??= new List<EngineLoadRetry>()).Add(retry);
				}
				else if (retry.Attempts >= 30)
				{
					Log($"[FakeImpostorCache] engine texture loader never returned '{Path.GetFileName(retry.FilePath)}' - recapturing.", LogLevel.Warning);
					TryRequeueGeneration(retry.Key);
					(finished ??= new List<EngineLoadRetry>()).Add(retry);
				}
			}
			if (finished != null)
			{
				foreach (EngineLoadRetry retry in finished) _engineLoadRetries.Remove(retry.Key);
			}
		}

		private static long _waitingSinceTimestamp;
		private static bool _generationSummaryLogged;

		private static void AssignTexture(string key, Texture texture)
		{
			for (int i = _waitingImpostors.Count - 1; i >= 0; i--)
			{
				FakeAgent impostor = _waitingImpostors[i];
				if (impostor == null || !impostor.IsValid) { _waitingImpostors.RemoveAt(i); continue; }
				if (impostor.ImpostorTextureKey == key) FakeAgentImpostor.OnImpostorTextureReady(impostor, texture);
			}
		}

		private static void StartNext(Request request)
		{
			_current = request;
			try
			{
				_inFlight.Add(request.Key);
				// A recapture must never compose the previous attempt's leftovers: SaveToFile is async and attempts reuse the same raw file names.
				try
				{
					File.Delete(FakeImpostorFiles.AlphaPath(request.Key));
					for (int view = 0; view < ViewCount; view++)
						for (int pose = 0; pose < FrameCount; pose++)
							File.Delete(FakeImpostorFiles.ViewDumpPath(request.Key, view, pose));
				}
				catch { }
				// The capture scene is empty with our own lighting; the render target's alpha channel IS the transparency (clear color 0, no matte).
				FakeImpostorCaptureScene.EnsureCaptureScene();
				if (FakeImpostorCaptureScene._camera == null) FakeImpostorCaptureScene._camera = Camera.CreateCamera();

				// The model is a Lod1 fake (synchronous mesh loads), not registered: ticked by the tableau renders, despawned after the capture.
				MatrixFrame frame = new MatrixFrame(Mat3.Identity, FakeImpostorCaptureScene._captureAnchor);
				// Face the impostor camera (camera on the +X side).
				frame.rotation.ApplyEulerAngles(new Vec3(0f, 0f, -(float)Math.PI / 2f));
				_model = new FakeAgent(FakeImpostorCaptureScene._scene, frame, request.Character, request.CultureId, $"ImpostorModel_{request.Key}",
					useFullAgentVisuals: false, equipmentSeed: request.EquipmentSeed, register: false, swapColors: request.SwapColors);
				if (!_model.IsValid)
				{
					Log($"[FakeImpostorCache] model fake invalid for '{request.Key}' - skipping.", LogLevel.Error);
					_model.Despawn();
					_model = null;
					_phase = Phase.Idle;
					_current = null;
					_inFlight.Remove(request.Key);
					return;
				}
				FakeImpostorCaptureScene.CalibrateModelFacing(_model, request);
				SetWalkCycleSeconds(request.Key, FakeAgentHelper.GetCaptureWalkCycleSeconds(_model));
				// Calibration may have corrected the entity yaw; the view captures are offsets around this corrected front.
				request.CaptureScale = FakeImpostorCaptureScene.CaptureFrameScale(_model);
				FakeImpostorCaptureScene._captureFrontYaw = FakeAgentHelper.ExtractYaw(_model.Root.GetGlobalFrame());
				FakeImpostorCaptureScene.ApplyCaptureView(_model, 0);
				_captureFrame = 0;
				ApplyCapturePose(0);
				_pendingFrameHeight = FakeImpostorCaptureScene.FrameCamera(_model, request);
				// EnsureTableau LAST so the settle runs with the new camera in place; LastCaptureRT is switched on first paint (a fresh RT is black).
				EnsureTableau(FakeImpostorCaptureScene._scene);
				_phase = Phase.Spawning;
				_renderFrames = 0;
				_viewIndex = 0;
				_captureFrame = 0;
				_viewDumped = false;
				_graceFrames = 0;
				_settleFrames = 0;
				_waitingSinceTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] spawning the model for '{request.Key}' failed ({ex.Message}).", LogLevel.Error);
				AbortCurrent();
			}
		}

		private static float _pendingFrameHeight;
		private static int _settleFrames;

		private static void BeginRender()
		{
			if (_activeView == null || _model == null) { AbortCurrent(); return; }
			// Freeze the pose: tableau renders advance skeletons every render, so unfrozen poses drift between tile renders.
			FreezeCapturePose();
			_activeView.SetCamera(FakeImpostorCaptureScene._camera);
			_activeView.SetScene(_captureScene);
			_phase = Phase.WaitingRender;
			_waitingSinceTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
		}

		private static void FreezeCapturePose()
		{
			try
			{
				// Cloth keeps simulating on scene ticks; freeze it so every dumped tile renders the exact same silhouette.
				FakeAgentHelper.FreezeClothForCapture(_model);
				_model?.Root?.Skeleton?.Freeze(true);
				Skeleton rider = _model?.RiderSkeleton;
				if (rider != null) rider.Freeze(true);
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] freezing the capture pose failed ({ex.Message}).", LogLevel.Debug);
			}
		}

		/// <summary>Samples one walk pose (evenly spaced over the clip cycle) or the idle pose and locks the skeleton there.</summary>
		private static void ApplyCapturePose(int frame)
		{
			if (_model == null) return;
			if (frame >= IdleFrame)
			{
				FakeAgentHelper.SetCapturePose(_model, idle: true, phase: 0f);
				return;
			}
			FakeAgentHelper.SetCapturePose(_model, idle: false, phase: frame / (float)WalkFrameCount);
		}

		private static void AbortCurrent()
		{
			_phase = Phase.Idle;
			// Park first: an unparked tableau keeps rendering every frame (the capture scene lives on by design).
			ParkActiveView();
			if (_current != null) _inFlight.Remove(_current.Key);
			_model?.Despawn();
			_model = null;
			_current = null;
			_activeView = null;
			_activeTexture = null;
		}

		/// <summary>Stops the active capture tableau from rendering every frame; the offscreen capture scene is deliberately kept alive, 
		/// so an unparked view never stops.</summary>
		private static void ParkActiveView()
		{
			try
			{
				if (_activeView == null) return;
				_activeView.SetContinuousRendering(false);
				_activeView.SetDoNotRenderThisFrame(true);
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] parking the capture tableau failed ({ex.Message}).", LogLevel.Debug);
			}
		}

		private static void FinishCurrent()
		{
			if (_current == null) { _phase = Phase.Idle; return; }
			// Stop accepting render callbacks before parking: OnRender re-enables continuous rendering on every callback.
			_phase = Phase.Idle;
			try
			{
				if (_activeTexture != null)
				{
					FakeImpostorFiles.SaveFrameHeight(_current.Key, _pendingFrameHeight);
					// Park with SetContinuousRendering(false) - on-demand rendering variants are not reliably visible in-game.
					_activeView.SetContinuousRendering(false);
					_activeView.SetDoNotRenderThisFrame(true);
					// The raw tableau texture is NOT assigned meanwhile - impostors stay invisible until the deferred composition.
					_pendingDumpedKeys.Enqueue(_current.Key);
				}
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] capturing '{_current.Key}' failed ({ex.Message}).", LogLevel.Error);
			}
			_model?.Despawn();
			_model = null;
			_current = null;
			_activeView = null;
			_activeTexture = null;
			_phase = Phase.Idle;
		}

		private static Scene _captureScene;

		/// <summary>Each key gets its own tableau, parked after its capture (readback access-violates on tableau targets; 
		/// re-enabling a parked tableau stalls the render callback).</summary>
		private static void EnsureTableau(Scene scene)
		{
			_captureScene = scene;
			_activeTexture = TableauView.AddTableau("FakeImpostor_" + _tableauIndex++, new RenderTargetComponent.TextureUpdateEventHandler(OnRender), scene, TileWidth, TileHeight);
			_activeView = _activeTexture.TableauView;
			// Empty capture scene: the clear color (alpha 0) is the whole background and the atlas transparency.
			_activeView.SetSceneUsesSkybox(false);
			_activeView.SetSceneUsesContour(false);
			_activeView.SetDeleteAfterRendering(false);
			_activeView.SetClearColor(0u);
			// AA/filtering/sharpen would blend background pixels into the silhouette
			// (docs/native_limitations.md#tableau-postfx-aa-blends-capture-background); tonemapping stays.
			_activeView.SetPostfxConfigParams(unchecked((int)0xFFFBF83F));
			_activeView.SetCamera(FakeImpostorCaptureScene._camera);
			_activeView.SetScene(scene);
			_activeView.SetContinuousRendering(true);
			_activeView.SetDoNotRenderThisFrame(false);
		}

		private static void OnRender(Texture sender, EventArgs e)
		{
			if (_phase != Phase.WaitingRender) return;
			try
			{
				// Tableaus require postfx (else the render is partial/black); the billboard renders after postfx so pixels are not tonemapped twice.
				_activeView.SetRenderWithPostfx(true);
				// View flags are not sticky across tableau renders - re-apply the recipe every callback
				// (docs/native_limitations.md#tableau-view-flags-not-sticky).
				_activeView.SetCamera(FakeImpostorCaptureScene._camera);
				_activeView.SetScene(_captureScene);
				_activeView.SetClearColor(0u);
				_activeView.SetPostfxConfigParams(unchecked((int)0xFFFBF83F));
				_activeView.SetSceneUsesSkybox(false);
				_activeView.SetDeleteAfterRendering(false);
				_activeView.SetContinuousRendering(true);
				_renderFrames++;
				// Switch the preview to this RT only once it has painted (a fresh RT is black until first paint).
				if (_renderFrames == 2) FakeImpostorCaptureScene.LastCaptureRT = sender;
			}
			catch { }
		}

		private static void DumpTexture(string fileName)
		{
			try
			{
				string path = FakeImpostorFiles.StorePath(fileName);
				_activeTexture.SaveToFile(path, false);
			}
			catch (Exception dumpEx)
			{
				Log($"[FakeImpostorCache] dumping '{fileName}' failed ({dumpEx.Message}).", LogLevel.Warning);
			}
		}

		/// <summary>Mission teardown: releases runtime textures, tears batches down while the scene is alive and resets the pipeline; 
		/// the capture scene lives on (destroying it deadlocks the render thread).</summary>
		public static void OnMissionEnded()
		{
			try
			{
				FakeImpostorBatch.Clear();
				FakeAgentImpostor.ClearImpostorMaterialCache();
				_textures.Clear();
				_inFlight.Clear();
				_pending.Clear();
				_requestByKey.Clear();
				_recaptureCounts.Clear();
				_dumpRetryCounts.Clear();
				_engineLoadRetries.Clear();
				_waitingImpostors.Clear();
				_pendingDumpedKeys.Clear();
				_diskServeAttempted.Clear();
				_keyAvailability.Clear();
				// Park before nulling: the FSM may sit in Spawning/WaitingRender at mission end.
				_phase = Phase.Idle;
				ParkActiveView();
				_model?.Despawn();
				_model = null;
				_current = null;
				_activeView = null;
				_activeTexture = null;
				_phase = Phase.Idle;
				_generationSummaryLogged = false;
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] mission teardown failed ({ex.Message}).", LogLevel.Warning);
			}
		}
	}
}
#endif
