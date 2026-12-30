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
	/// a LOD1 fake is rendered view x frame for each animation into a per-key tableau whose render-target alpha IS the transparency,
	/// persisted as PNGs keyed by character/culture/variant and animation.</summary>
	public static class FakeImpostorCache
	{
		internal static readonly ImpostorAnimation[] AllAnimations = { ImpostorAnimation.Idle, ImpostorAnimation.Walk };

		internal static string AnimationName(ImpostorAnimation animation) =>
			animation == ImpostorAnimation.Idle ? "idle" : "walk";

		internal static string AtlasKey(string key, ImpostorAnimation animation) =>
			key + "|" + AnimationName(animation);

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

		private sealed class AtlasSet
		{
			public Texture Idle;
			public Texture Walk;

			public Texture Get(ImpostorAnimation animation) =>
				animation == ImpostorAnimation.Idle ? Idle : Walk;

			public void Set(ImpostorAnimation animation, Texture texture)
			{
				if (animation == ImpostorAnimation.Idle) Idle = texture;
				else Walk = texture;
			}

			public bool Complete => Idle != null && Walk != null;
		}

		private static readonly Queue<Request> _pending = new Queue<Request>();
		private static readonly Dictionary<string, AtlasSet> _atlases = new Dictionary<string, AtlasSet>(StringComparer.Ordinal);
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
		private static ImpostorAnimation _captureAnimation;

		/// <summary>Impostor views packed into one atlas, captured by rotating the model in 45° steps.</summary>
		internal const int ViewCount = 8;
		/// <summary>Per-tile capture resolution; atlases are ViewCount tiles wide and their animation's frame count tiles tall.</summary>
		internal const int TileWidth = 128;
		internal const int TileHeight = 256;
		/// <summary>Walk frames sampled per view (grid rows); args vertical offsets wrap over exactly these rows.</summary>
		internal const int FrameCount = 16;
		/// <summary>Idle is static, so only its first frame is baked (one row per view).</summary>
		internal const int IdleFrameCount = 1;
		internal static int FrameCountFor(ImpostorAnimation animation) => animation == ImpostorAnimation.Idle ? IdleFrameCount : FrameCount;
		internal const int AtlasWidth = ViewCount * TileWidth;
		internal static int AtlasHeightFor(ImpostorAnimation animation) => FrameCountFor(animation) * TileHeight;
		/// <summary>UV inset (atlas pixels) per tile, so bilinear sampling never reaches the neighbouring tile.</summary>
		private const float TileInsetPixels = 2f;

		/// <summary>Atlas tile UV rectangle of a frame index and view, sized to that animation's atlas grid.</summary>
		internal static void GetTileUv(int view, int frame, ImpostorAnimation animation, out float uMin, out float uMax, out float vMin, out float vMax)
		{
			view &= ViewCount - 1;
			int frameCount = FrameCountFor(animation);
			frame %= frameCount;
			if (frame < 0) frame += frameCount;
			float uInset = TileInsetPixels / AtlasWidth;
			float vInset = TileInsetPixels / AtlasHeightFor(animation);
			uMin = (float)view / ViewCount + uInset;
			uMax = (float)(view + 1) / ViewCount - uInset;
			vMax = 1f - (float)frame / frameCount - vInset;
			vMin = vMax - 1f / frameCount + 2f * vInset;
		}

		/// <summary>Texture-scaler args for an atlas tile, under the calibrated semantics UV' = UV * (x,y) + (z,w):
		/// maps the normalized base quad UVs to the target tile rectangle of the animation's atlas.</summary>
		internal static void GetTileArgs(int view, int frame, ImpostorAnimation animation, out float x, out float y, out float z, out float w)
		{
			GetTileUv(view, frame, animation, out float uMin, out float uMax, out float vMin, out float vMax);
			x = uMax - uMin;
			y = vMax - vMin;
			z = uMin;
			w = vMin;
		}

		private const float DefaultCycleSeconds = 1f;
		/// <summary>Per-key walk clip duration (seconds); the dwell per frame is duration / FrameCount.</summary>
		private static readonly Dictionary<string, float> _walkCycleSeconds = new Dictionary<string, float>(StringComparer.Ordinal);

		internal static void SetWalkCycleSeconds(string key, float seconds)
		{
			// Reject implausible durations (unloaded/invalid clips): too short flickers, too long freezes movers.
			if (string.IsNullOrEmpty(key) || seconds < 0.2f || seconds > 10f) return;
			_walkCycleSeconds[key] = seconds;
		}

		internal static float GetWalkCycleSeconds(string key)
		{
			if (!string.IsNullOrEmpty(key) && _walkCycleSeconds.TryGetValue(key, out float seconds)) return seconds;
			return DefaultCycleSeconds;
		}

		/// <summary>Walk animation frame from the fake's cached cycle/offset; the shared clock is refreshed every 256 calls.</summary>
		internal static int CurrentWalkFrameFor(FakeAgent fake)
		{
			if (_frameCallCounter-- <= 0)
			{
				_frameNow = System.Diagnostics.Stopwatch.GetTimestamp() * (1.0 / System.Diagnostics.Stopwatch.Frequency);
				_frameCallCounter = 256;
			}
			double phase = _frameNow / System.Math.Max(fake._walkCycleSecondsCached, 0.01f) * FrameCount;
			// Counting down plays the captured gait forward (the grid rows map to clip time in reverse).
			// Same formula as the batched movers' pose, so a fake keeps its phase across the individual/batched boundary.
			return ((fake._impostorFrameOffset - (int)phase) % FrameCount + FrameCount) % FrameCount;
		}

		private static double _frameNow;
		private static int _frameCallCounter;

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

		/// <summary>Impostor key; optional variants only append a marker when active (mounted captures use a wider frame, swapped colors need their own atlas).</summary>
		public static string KeyOf(AllianceData.CharacterDefinition character, string cultureId, bool swapColors, bool mounted)
		{
			string key = $"{character?.Id}|{cultureId}";
			if (mounted) key += "|mounted";
			if (swapColors) key += "|swapped";
			return key;
		}

		private static Texture GetAtlas(string key, ImpostorAnimation animation)
		{
			return key != null && _atlases.TryGetValue(key, out AtlasSet set) ? set.Get(animation) : null;
		}

		internal static bool GetAtlases(string key, out Texture idle, out Texture walk)
		{
			idle = null;
			walk = null;
			if (key == null || !_atlases.TryGetValue(key, out AtlasSet set) || !set.Complete) return false;
			idle = set.Idle;
			walk = set.Walk;
			return true;
		}

		internal static bool GetAnyCached(out Texture idle, out Texture walk)
		{
			foreach (AtlasSet set in _atlases.Values)
			{
				if (!set.Complete) continue;
				idle = set.Idle;
				walk = set.Walk;
				return true;
			}
			idle = null;
			walk = null;
			return false;
		}

		private static void SetAtlas(string key, ImpostorAnimation animation, Texture texture)
		{
			if (!_atlases.TryGetValue(key, out AtlasSet set))
			{
				set = new AtlasSet();
				_atlases[key] = set;
			}
			set.Set(animation, texture);
		}

		/// <summary>Walk poses where the legs are together, so a walk-to-idle switch reads as a step settle.</summary>
		internal static bool IsBlendFriendlyPose(int pose)
		{
			pose = ((pose % FrameCount) + FrameCount) % FrameCount;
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
			if (GetAtlases(key, out _, out _) || _inFlight.Contains(key) || _pending.Any(r => r.Key == key))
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
			if (_atlases.Count + _pending.Count + _inFlight.Count >= MaxTextures)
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
			if (GetAtlases(key, out _, out _)) return true;
			if (_keyAvailability.TryGetValue(key, out bool available)) return available;
			available = FakeImpostorFiles.IsCompleteAtlas(key, ImpostorAnimation.Idle)
				&& FakeImpostorFiles.IsCompleteAtlas(key, ImpostorAnimation.Walk)
				&& FakeImpostorFiles.TryLoadFrameHeight(key, out _);
			_keyAvailability[key] = available;
			return available;
		}

		private static void ServeFromDiskIfAvailable(string key)
		{
			if (string.IsNullOrEmpty(key) || !_diskServeAttempted.Add(key)) return;
			if (GetAtlases(key, out _, out _) || _inFlight.Contains(key)) return;
			try
			{
				if (!TryServeFromPersistedAtlases(key)) return;
				if (GetAtlases(key, out _, out _))
				{
					Log($"[FakeImpostorCache] '{key}' served from the pre-baked atlases on disk.", LogLevel.Debug);
					AssignTextures(key);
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
			if (GetAtlases(key, out _, out _) || _inFlight.Contains(key) || _pending.Any(r => r.Key == key)) return false;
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
					// Try the persisted PNGs from a previous session first - a hit skips the whole generation.
					if (_pending.Count > 0 && TryServeFromPersistedAtlases(_pending.Peek().Key))
					{
						Request served = _pending.Dequeue();
						AssignTextures(served.Key);
						break;
					}
					if (_pending.Count == 0)
					{
						if (!_generationSummaryLogged && _atlases.Count > 0)
						{
							_generationSummaryLogged = true;
							Log($"[FakeImpostorCache] impostor generation complete ({_atlases.Count} atlas set(s) cached).", LogLevel.Warning);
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
						// One dump per animation, view and frame; SaveToFile is asynchronous, so each dump gets grace frames before the model rotates / pose swaps.
						if (!_viewDumped)
						{
							DumpTexture(FakeImpostorFiles.ViewDumpPath(_current.Key, _captureAnimation, _viewIndex, _captureFrame));
							_viewDumped = true;
							_graceFrames = 2;
						}
						else if (_graceFrames > 0) _graceFrames--;
						else
						{
							if (++_captureFrame >= FrameCountFor(_captureAnimation))
							{
								_captureFrame = 0;
								if (++_viewIndex >= ViewCount)
								{
									_viewIndex = 0;
									if (_captureAnimation == ImpostorAnimation.Idle)
									{
										_captureAnimation = ImpostorAnimation.Walk;
										FakeImpostorCaptureScene.ApplyCaptureView(_model, 0);
									}
									else
									{
										FinishCurrent();
										return;
									}
								}
								else FakeImpostorCaptureScene.ApplyCaptureView(_model, _viewIndex);
								ApplyCapturePose(_captureAnimation, 0);
							}
							else ApplyCapturePose(_captureAnimation, _captureFrame);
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

		/// <summary>True when the persisted atlases (or complete tile dumps) exist and are usable for this key. When
		/// the engine loader answers null the key is still considered served: missing textures are loaded in the
		/// background by <see cref="RetryPendingEngineLoads"/> instead of recapturing the whole key.</summary>
		private static bool TryServeFromPersistedAtlases(string key)
		{
			if (GetAtlases(key, out _, out _)) return true;
			string idlePath = FakeImpostorFiles.AtlasPath(key, ImpostorAnimation.Idle);
			string walkPath = FakeImpostorFiles.AtlasPath(key, ImpostorAnimation.Walk);
			if (!FakeImpostorFiles.IsCompleteAtlas(key, ImpostorAnimation.Idle) || !FakeImpostorFiles.IsCompleteAtlas(key, ImpostorAnimation.Walk))
			{
				// No complete keyed PNG pair yet: compose the atlases from the per-tile dumps instead of recapturing.
				return TryLoadDumpedAtlases(key);
			}
			try
			{
				if (!FakeImpostorFiles.TryLoadFrameHeight(key, out _)) return false;
				// Missing engine textures are retried in the background; the files themselves are authoritative.
				EnsureAtlasLoaded(key, ImpostorAnimation.Idle, idlePath);
				EnsureAtlasLoaded(key, ImpostorAnimation.Walk, walkPath);
				return true;
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] loading the persisted transparent PNGs for '{key}' failed ({ex.Message}).", LogLevel.Warning);
				return false;
			}
		}

		private static bool EnsureAtlasLoaded(string key, ImpostorAnimation animation, string pngPath)
		{
			if (GetAtlas(key, animation) != null)
			{
				CancelEngineLoadRetry(key, animation);
				return true;
			}
			Texture texture = LoadKeyedTexture(key, animation, pngPath);
			if (texture == null) return false;
			// Loaded through this path: drop any older retry so it cannot load and overwrite the atlas again.
			CancelEngineLoadRetry(key, animation);
			SetAtlas(key, animation, texture);
			return true;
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
				if (TryLoadDumpedAtlases(key))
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

		/// <summary>Composes the atlases from the per-tile dumps and serves them;
		/// false while any dump is incomplete or the engine loader is not ready yet (caller retries).</summary>
		private static bool TryLoadDumpedAtlases(string key)
		{
			// Also the retry point for async dumps: a tile file appearing one frame late is picked up, not recaptured.
			FakeImpostorFiles.ComposeAtlases(key);
			string idlePath = FakeImpostorFiles.AtlasPath(key, ImpostorAnimation.Idle);
			string walkPath = FakeImpostorFiles.AtlasPath(key, ImpostorAnimation.Walk);
			if (!FakeImpostorFiles.IsCompleteAtlas(key, ImpostorAnimation.Idle) || !FakeImpostorFiles.IsCompleteAtlas(key, ImpostorAnimation.Walk)) return false;
			if (GetAtlas(key, ImpostorAnimation.Idle) == null)
			{
				byte[] pixels = FakeImpostorImage.LoadPngPixels(idlePath, out int width, out int height);
				FakeImpostorImage.LogSilhouetteFill(key, pixels, width, height, FakeImpostorFiles.GetStoredFrameHeight(key), _requestByKey.TryGetValue(key, out Request silhouetteRequest) ? silhouetteRequest.CaptureScale : 1f);
			}
			// Null = the engine loader is not ready yet; retried.
			bool idleLoaded = EnsureAtlasLoaded(key, ImpostorAnimation.Idle, idlePath);
			bool walkLoaded = EnsureAtlasLoaded(key, ImpostorAnimation.Walk, walkPath);
			if (!idleLoaded || !walkLoaded) return false;
			_inFlight.Remove(key);
			FakeImpostorFiles.DeleteViewDumps(key);
			AssignTextures(key);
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
			if (!RuntimeGenerationEnabled || _current?.Key == key || _pending.Any(r => r.Key == key) || _pendingDumpedKeys.Contains(key)) return;
			if (_recaptureCounts.TryGetValue(key, out int count) && count >= MaxRecapturesPerKey) return;
			if (!_requestByKey.TryGetValue(key, out Request request)) return;
			_recaptureCounts[key] = count + 1;
			_atlases.Remove(key);
			_inFlight.Remove(key);
			CancelEngineLoadRetries(key);
			_pending.Enqueue(request);
			Log($"[FakeImpostorCache] '{key}' re-queued for a fresh capture (attempt {count + 1}/{MaxRecapturesPerKey}).", LogLevel.Warning);
		}

		/// <summary>Loads a keyed atlas through <see cref="Texture.CreateTextureFromPath"/> - the only loader that keeps the alpha channel;
		/// null when the native loader has nothing yet (retry queued).</summary>
		private static Texture LoadKeyedTexture(string key, ImpostorAnimation animation, string pngPath)
		{
			Texture fromPath = TryCreateEngineTextureFromPath(pngPath, AtlasWidth, AtlasHeightFor(animation));
			if (fromPath != null)
			{
				return fromPath;
			}
			ScheduleEngineLoadRetry(key, animation, pngPath);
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
			public ImpostorAnimation Animation;
			public string FilePath;
			public int Attempts;
		}

		private static readonly Dictionary<string, EngineLoadRetry> _engineLoadRetries =
			new Dictionary<string, EngineLoadRetry>();

		private static void ScheduleEngineLoadRetry(string key, ImpostorAnimation animation, string filePath)
		{
			if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(filePath)) return;
			string atlasKey = AtlasKey(key, animation);
			// Re-scheduling the same key must not restart the attempt budget (the dump-retry path calls
			// EnsureAtlasLoaded every tick, which would otherwise keep the 30-attempt timeout unreachable).
			int attempts = _engineLoadRetries.TryGetValue(atlasKey, out EngineLoadRetry existing) ? existing.Attempts : 0;
			_engineLoadRetries[atlasKey] = new EngineLoadRetry { Key = key, Animation = animation, FilePath = filePath, Attempts = attempts };
		}

		private static void CancelEngineLoadRetry(string key, ImpostorAnimation animation)
		{
			if (_engineLoadRetries.Count == 0) return;
			_engineLoadRetries.Remove(AtlasKey(key, animation));
		}

		private static void CancelEngineLoadRetries(string key)
		{
			if (_engineLoadRetries.Count == 0) return;
			List<string> entries = null;
			foreach (EngineLoadRetry retry in _engineLoadRetries.Values)
			{
				if (retry.Key == key) (entries ??= new List<string>()).Add(AtlasKey(retry.Key, retry.Animation));
			}
			if (entries == null) return;
			foreach (string entry in entries) _engineLoadRetries.Remove(entry);
		}

		private static void RetryPendingEngineLoads()
		{
			if (_engineLoadRetries.Count == 0) return;
			List<EngineLoadRetry> retries = new List<EngineLoadRetry>(_engineLoadRetries.Values);
			List<EngineLoadRetry> finished = null;
			HashSet<string> failedKeys = null;
			foreach (EngineLoadRetry retry in retries)
			{
				retry.Attempts++;
				Texture texture = File.Exists(retry.FilePath)
					? TryCreateEngineTextureFromPath(retry.FilePath, AtlasWidth, AtlasHeightFor(retry.Animation))
					: null;
				if (texture != null)
				{
					SetAtlas(retry.Key, retry.Animation, texture);
					(finished ??= new List<EngineLoadRetry>()).Add(retry);
					if (GetAtlases(retry.Key, out _, out _))
					{
						AssignTextures(retry.Key);
						Log($"[FakeImpostorCache] engine texture loader served '{Path.GetFileName(retry.FilePath)}' after {retry.Attempts} frame(s) - impostor active.", LogLevel.Warning);
					}
				}
				else if (retry.Attempts >= 30)
				{
					Log($"[FakeImpostorCache] engine texture loader never returned '{Path.GetFileName(retry.FilePath)}' - recapturing.", LogLevel.Warning);
					(failedKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(retry.Key);
					(finished ??= new List<EngineLoadRetry>()).Add(retry);
				}
			}
			if (finished != null)
			{
				if (failedKeys != null)
				{
					// Drop sibling retries too: the key is recaptured as a whole.
					foreach (EngineLoadRetry retry in retries)
						if (failedKeys.Contains(retry.Key)) finished.Add(retry);
				}
				foreach (EngineLoadRetry retry in finished) _engineLoadRetries.Remove(AtlasKey(retry.Key, retry.Animation));
			}
			if (failedKeys != null)
			{
				foreach (string key in failedKeys) TryRequeueGeneration(key);
			}
		}

		private static long _waitingSinceTimestamp;
		private static bool _generationSummaryLogged;

		private static void AssignTextures(string key)
		{
			if (!GetAtlases(key, out Texture idle, out Texture walk)) return;
			for (int i = _waitingImpostors.Count - 1; i >= 0; i--)
			{
				FakeAgent impostor = _waitingImpostors[i];
				if (impostor == null || !impostor.IsValid) { _waitingImpostors.RemoveAt(i); continue; }
				if (impostor.ImpostorTextureKey != key) continue;
				// Keep the waiter registered on failure so a later assignment can retry instead of losing the fake.
				if (FakeAgentImpostor.OnImpostorTextureReady(impostor, idle, walk))
					_waitingImpostors.RemoveAt(i);
			}
		}

		private static void StartNext(Request request)
		{
			_current = request;
			try
			{
				_inFlight.Add(request.Key);
				CancelEngineLoadRetries(request.Key);
				// A recapture must never compose the previous attempt's leftovers: SaveToFile is async and attempts reuse the same raw file names.
				try
				{
					foreach (ImpostorAnimation animation in AllAnimations)
						File.Delete(FakeImpostorFiles.AtlasPath(request.Key, animation));
					FakeImpostorFiles.DeleteViewDumps(request.Key);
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
				SetWalkCycleSeconds(request.Key, FakeAgentHelper.ResolveImpostorWalkCycleSeconds(_model, request.Character, request.EquipmentSeed, request.Mounted));
				// Calibration may have corrected the entity yaw; the view captures are offsets around this corrected front.
				request.CaptureScale = FakeImpostorCaptureScene.CaptureFrameScale(_model);
				FakeImpostorCaptureScene._captureFrontYaw = FakeAgentHelper.ExtractYaw(_model.Root.GetGlobalFrame());
				FakeImpostorCaptureScene.ApplyCaptureView(_model, 0);
				_captureAnimation = ImpostorAnimation.Idle;
				_captureFrame = 0;
				ApplyCapturePose(_captureAnimation, 0);
				_pendingFrameHeight = FakeImpostorCaptureScene.FrameCamera(_model, request);
				// EnsureTableau LAST so the settle runs with the new camera in place; LastCaptureRT is switched on first paint (a fresh RT is black).
				EnsureTableau(FakeImpostorCaptureScene._scene);
				_phase = Phase.Spawning;
				_renderFrames = 0;
				_viewIndex = 0;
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

		/// <summary>Samples one frame of the given animation clip and locks the skeleton there.</summary>
		private static void ApplyCapturePose(ImpostorAnimation animation, int frame)
		{
			if (_model == null) return;
			FakeAgentHelper.SetCapturePose(_model, idle: animation == ImpostorAnimation.Idle, phase: frame / (float)FrameCountFor(animation));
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
				_atlases.Clear();
				_walkCycleSeconds.Clear();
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
				_frameCallCounter = 0;
				// Park before nulling: the FSM may sit in Spawning/WaitingRender at mission end.
				_phase = Phase.Idle;
				ParkActiveView();
				_model?.Despawn();
				_model = null;
				_current = null;
				_activeView = null;
				_activeTexture = null;
				_captureAnimation = ImpostorAnimation.Idle;
				_captureFrame = 0;
				_viewIndex = 0;
				_viewDumped = false;
				_graceFrames = 0;
				_renderFrames = 0;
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
