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
	/// <summary>
	/// Generates and caches impostor textures for the FakeAgent Lod2 tier. One request at a
	/// time, streamed over frames: a LOD1 FakeAgent is rendered into its
	/// own tableau in a dedicated capture scene, and the render target's alpha channel IS the
	/// transparency (clear color 0, like the native character tableaus) - dumped to disk as-is.
	/// Textures are keyed by character + culture + colors + mounted and persisted as PNGs.
	///
	/// The texture is a view x pose atlas: four captures (front/right/back/left) in columns,
	/// an idle pose plus evenly spaced walk poses in rows, produced by rotating the frozen
	/// model in 90 deg steps around its calibrated front under the same camera/lights. Quads
	/// sample one tile, so the crowd keeps one texture and one draw call per batch; only
	/// capture time and texture memory grow.
	/// </summary>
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
		/// <summary>Lod2 fakes waiting for their texture (registered by <see cref="Enqueue"/>).</summary>
		private static readonly List<FakeAgent> _waitingImpostors = new List<FakeAgent>();
		/// <summary>Original request per key - lets a failed key be re-queued for a fresh capture
		/// (self-heal: the impostors keep their waiter registration and get the new texture).</summary>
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
		/// <summary>Which impostor view is being rendered.</summary>
		private static int _viewIndex;
		/// <summary>A view capture has been dumped and is waiting for the async save to drain.</summary>
		private static bool _viewDumped;
		private static int _graceFrames;
		/// <summary>Which captured walk pose is being rendered (inside the current view).</summary>
		private static int _captureFrame;

		/// <summary>Impostor views packed into ONE atlas texture: front (+0°), right (+90°),
		/// back (+180°), left (-90°) around the character's heading, captured by rotating the model.</summary>
		internal const int ViewCount = 4;
		/// <summary>Per-tile capture resolution: the atlas is ViewCount tiles wide and
		/// FrameCount tiles tall.</summary>
		internal const int TileWidth = 128;
		internal const int TileHeight = 256;
		/// <summary>UV inset (atlas pixels) per tile: bilinear sampling exactly on the tile
		/// boundary blended each quad's top edge with the bottom row of the tile above (the
		/// previous pose's feet/shadow). Two texels also cover the nearest mip levels.</summary>
		private const float TileInsetPixels = 2f;
		/// <summary>Walk-cycle poses sampled per view (moving impostors only): frame 0 is the
		/// captured IDLE pose used by every standing/batched quad, frames 1..WalkFrameCount are
		/// evenly spaced walk phases. Changing the tile layout requires bumping <see cref="AtlasTag"/>
		/// so persisted atlases of the old layout are ignored.</summary>
		internal const int WalkFrameCount = 8;
		/// <summary>Atlas row of the standing idle pose.</summary>
		internal const int IdleFrame = 0;
		/// <summary>Atlas rows: idle + every walk pose.</summary>
		internal const int FrameCount = WalkFrameCount + 1;

		/// <summary>Atlas tile of a view and pose row; the rectangle is inset so bilinear
		/// sampling never reaches the neighbouring tile.</summary>
		internal static void GetTileUv(int view, int frame, out float uMin, out float uMax, out float vMin, out float vMax)
		{
			view &= ViewCount - 1;
			frame %= FrameCount;
			if (frame < 0) frame += FrameCount;
			float uInset = TileInsetPixels / (ViewCount * TileWidth);
			float vInset = TileInsetPixels / (FrameCount * TileHeight);
			uMin = (float)view / ViewCount + uInset;
			uMax = (float)(view + 1) / ViewCount - uInset;
			vMax = 1f - (float)frame / FrameCount - vInset;
			vMin = vMax - 1f / FrameCount + 2f * vInset;
		}

		/// <summary>Idle (frame 0) tile of a view: static batches and stationary individual
		/// quads use it.</summary>
		internal static void GetViewUv(int view, out float uMin, out float uMax, out float vMin, out float vMax) =>
			GetTileUv(view, IdleFrame, out uMin, out uMax, out vMin, out vMax);

		/// <summary>Fallback walk-cycle duration when a key's clip duration was not recorded.</summary>
		private const float DefaultWalkCycleSeconds = 1f;
		/// <summary>Per-key duration (seconds) of the walk clip the poses were sampled from:
		/// the eight captured poses span one full clip cycle, so the dwell per pose is
		/// <c>duration / WalkFrameCount</c>.</summary>
		private static readonly Dictionary<string, float> _walkCycleSeconds = new Dictionary<string, float>(StringComparer.Ordinal);
		private static long _walkStartTimestamp;

		internal static void SetWalkCycleSeconds(string key, float seconds)
		{
			if (string.IsNullOrEmpty(key) || seconds < 0.2f || seconds > 10f) return;
			_walkCycleSeconds[key] = seconds;
		}

		private static float WalkCycleSeconds(string key)
		{
			if (!string.IsNullOrEmpty(key) && _walkCycleSeconds.TryGetValue(key, out float seconds)) return seconds;
			return DefaultWalkCycleSeconds;
		}

		/// <summary>Walk pose (1..WalkFrameCount) a MOVING fake of this key shows right now,
		/// advancing at the captured walk clip's real duration. The per-key offset keeps a crowd
		/// out of perfect lockstep. Standing fakes use <see cref="IdleFrame"/>.</summary>
		internal static int CurrentWalkFrame(string key)
		{
			long now = System.Diagnostics.Stopwatch.GetTimestamp();
			if (_walkStartTimestamp == 0) _walkStartTimestamp = now;
			double seconds = (now - _walkStartTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
			double phase = seconds / System.Math.Max(WalkCycleSeconds(key), 0.01f) * WalkFrameCount;
			int offset = string.IsNullOrEmpty(key) ? 0 : (key.GetHashCode() & 0x7fffffff) % WalkFrameCount;
			return 1 + ((int)phase + offset) % WalkFrameCount;
		}

		/// <summary>Picks the captured view for a fake with the given heading seen from the
		/// given camera position: 0 when the camera is in front of it, 1 at its right side,
		/// 2 behind, 3 at its left side (the same offsets the capture uses).</summary>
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
			// floor(x + 0.5): plain Math.Round's banker's rounding maps the +45° boundary
			// back to view 0 and the +135° boundary to view 2, giving asymmetric sectors.
			return (int)Math.Floor(relative / sectorSize + 0.5f) & (ViewCount - 1);
		}

		/// <summary>Impostor texture key. The mounted flag is part of the key: a mounted
		/// character is captured with a wider frame (horse + rider) that would leave a foot
		/// impostor too small in its quad.</summary>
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

		/// <summary>Queued + in-flight texture keys (diagnostics).</summary>
		public static int PendingTextureCount => _pending.Count + _inFlight.Count;

		/// <summary>True while impostor textures are still queued, being captured, dumped or
		/// matted. Benchmarks use this to avoid measuring the cold-cache capture (an atlas
		/// captures 4 views x 9 poses = 36 renders per key) instead of
		/// steady-state crowd cost. The waiter list is NOT a signal: fakes stay registered to
		/// receive later recaptures of their key.</summary>
		public static bool HasPendingTextures => _current != null || _inFlight.Count > 0 || _pending.Count > 0 || _pendingDumpedKeys.Count > 0;

		/// <summary>Registers the impostor as a texture waiter and queues a generation request
		/// (no-op when that key is already cached or queued). Returns false when the texture cap
		/// was reached - the caller should fall back to a cached texture instead of waiting.</summary>
		public static bool Enqueue(FakeAgent impostor, AllianceData.CharacterDefinition character, string cultureId, bool swapColors, int equipmentSeed, bool mounted)
		{
			string key = KeyOf(character, cultureId, swapColors, mounted);
			if (_textures.ContainsKey(key) || _inFlight.Contains(key) || _pending.Any(r => r.Key == key))
			{
				// Already cached, queued or being captured - just wait for the texture to be pushed.
				Register(impostor);
				return true;
			}
			// Memory guard: every GENERATED impostor key owns a live tableau + render target for
			// the rest of the session - uncapped generation lets crowd usage allocate unbounded.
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

		// Generated impostor textures keep engine-side resources alive for the session - cap them.
		// 48 covers a full character sweep; below that, keys past the cap all shared ONE fallback
		// texture and whole crowds rendered as a single character.
		private const int MaxTextures = 48;
		private static bool _textureCapLogged;

		/// <summary>Drains the pipeline one impostor at a time. Owned by the host SubModules'
		/// OnApplicationTick (runs between missions too) - the only caller.</summary>
		public static void Tick()
		{
			// Replenish the individual impostor view-switch budget (one per application tick).
			FakeAgentImpostor.ResetImpostorViewBudget();
			// Budgeted batch rebuilds + camera-drift re-yaws come first (they never early-return).
			FakeImpostorBatch.Tick(FakeImpostorBatch.LastTickCameraOrigin);
			// Keys served by a fallback decoder: keep asking the native loader for the real,
			// alpha-carrying texture (it can answer a few frames later).
			RetryPendingEngineLoads();
			switch (_phase)
			{
				case Phase.Idle:
					// 1) Process a dumped impostor PNG (load back -> chroma-key -> transparent).
					ProcessOneDumpedKey();
					// 2) New generation requests: try the persisted transparent PNG first (from a
					// previous session) - a hit skips the whole generation.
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
					// Let the model settle a few frames, then wait until its meshes/textures are
					// actually loaded: captures taken too early showed missing heads/armor for
					// the first poses (resources stream in over ~a dozen frames). The wait is
					// capped so a resource check that never clears (e.g. an unpumped queue)
					// cannot stall the whole capture; the warning marks such captures.
					if (++_settleFrames < ModelSettleFrames) break;
					bool resourcesReady = _model == null || FakeAgentHelper.AreVisualResourcesReady(_model);
					if (_settleFrames < MaxSettleFrames && !resourcesReady) break;
					if (!resourcesReady)
						Log($"[FakeImpostorCache] '{_current?.Key}' resources still not ready after {_settleFrames} frames - capturing anyway.", LogLevel.Warning);
					BeginRender();
					break;
				case Phase.WaitingRender:
					// The render handler counts the rendered frames of this tableau.
					if (_renderFrames >= 2)
					{
						// One dump per view and pose (the tableau render target carries the alpha
						// channel natively: clear color 0 + opaque model, no matte needed).
						// SaveToFile is asynchronous, so each dump gets two grace frames before
						// the model rotates / the pose swaps; the dumps are composed into the
						// atlas during the deferred load step (which retries incomplete files
						// and recaptures when needed).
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
						// Never stall silently: the render callback stopped firing.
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
				// No keyed PNG yet, but the per-tile dumps may already be on disk: compose the
				// atlas from them (fast) instead of recapturing.
				return TryLoadDumpedAtlas(key);
			}
			try
			{
				if (!FakeImpostorFiles.TryLoadFrameHeight(key, out _)) return false;
				Texture texture = LoadKeyedTexture(key, alphaPath);
				if (texture == null) return false;
				_textures[key] = texture;
				Log($"[FakeImpostorCache] '{key}' served from the persisted transparent PNG (no generation).", LogLevel.Warning);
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

		/// <summary>Processes a dumped capture: the dumps are validated (SaveToFile completes
		/// asynchronously), composed into the atlas and served. Incomplete dumps are retried,
		/// then the key is recaptured.</summary>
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

		/// <summary>Composes the transparent atlas from the per-tile dumps and serves the
		/// texture. Returns false while any dump is incomplete or the engine loader is not
		// ready yet (the caller retries).</summary>
		private static bool TryLoadDumpedAtlas(string key)
		{
			// Dumps are composed into the atlas first; this is also the retry point for async
			// dumps, so a tile file that appears one frame late is picked up instead of
			// forcing a recapture.
			FakeImpostorFiles.ComposeAtlases(key);
			string alphaPath = FakeImpostorFiles.AlphaPath(key);
			if (!FakeImpostorFiles.IsCompletePng(alphaPath)) return false;
			byte[] pixels = FakeImpostorImage.LoadPngPixels(alphaPath, out int width, out int height);
			FakeImpostorImage.LogSilhouetteFill(key, pixels, width, height, FakeImpostorFiles.GetStoredFrameHeight(key), _requestByKey.TryGetValue(key, out Request silhouetteRequest) ? silhouetteRequest.CaptureScale : 1f);
			// The keyed PNG goes through Texture.CreateTextureFromPath (the loader that
			// preserves alpha); see LoadKeyedTexture. Null = loader not ready yet, retried.
			Texture keyed = LoadKeyedTexture(key, alphaPath);
			if (keyed == null) return false;
			_textures[key] = keyed;
			_inFlight.Remove(key);
			FakeImpostorFiles.DeleteViewDumps(key);
			AssignTexture(key, keyed);
			Log($"[FakeImpostorCache] '{key}' transparent atlas composed ({ViewCount}-view x {FrameCount}-pose) - impostor active.", LogLevel.Warning);
			return true;
		}

		private const int MaxDumpRetries = 20;
		private const int MaxRecapturesPerKey = 4;
		private const int ModelSettleFrames = 6;
		/// <summary>Upper bound on the resource wait in Phase.Spawning (~1.5 s at 60 fps): past
		/// it the capture proceeds even if the check still reports unfinished resources, so an
		/// unpumped queue can never stall generation forever.</summary>
		private const int MaxSettleFrames = 90;

		/// <summary>Self-heal for a permanently failed dump: re-queue a fresh capture of the same
		/// key (bounded per session). The waiting impostors keep their registration, so a new
		/// capture replaces the raw texture live - the first-run invisible planes heal.</summary>
		private static void TryRequeueGeneration(string key)
		{
			if (_recaptureCounts.TryGetValue(key, out int count) && count >= MaxRecapturesPerKey) return;
			_recaptureCounts[key] = count + 1;
			if (!_requestByKey.TryGetValue(key, out Request request)) return;
			_pending.Enqueue(request);
			Log($"[FakeImpostorCache] '{key}' re-queued for a fresh capture (attempt {count + 1}/{MaxRecapturesPerKey}).", LogLevel.Warning);
		}


		private static bool _keyedSourceLogged;

		/// <summary>Loads the keyed atlas as an engine texture through
		/// <see cref="Texture.CreateTextureFromPath"/> - the only loader that keeps the alpha
		/// channel. When the native loader has nothing yet (it may answer on a later tick),
		/// an engine-loader retry is queued.</summary>
		private static Texture LoadKeyedTexture(string key, string pngPath)
		{
			Texture fromPath = TryCreateEngineTextureFromPath(pngPath, FakeImpostorCache.TileWidth * FakeImpostorCache.ViewCount, FakeImpostorCache.TileHeight * FakeImpostorCache.FrameCount);
			if (fromPath != null)
			{
				LogKeyedSource(pngPath, "CreateTextureFromPath");
				return fromPath;
			}
			LogKeyedSource(pngPath, "not loaded yet (retry queued)");
			ScheduleEngineLoadRetry(key, pngPath);
			return null;
		}

		/// <summary>Loads the keyed file through <see cref="Texture.CreateTextureFromPath"/>,
		/// which only accepts User/Application-rooted platform paths. The atlas lives in the
		/// module folder (the store) and is copied once into this host's ProgramData staging
		/// folder (FakeImpostorFiles.TryGetStagingFolder) for the engine to load. Returns null
		/// when the native loader has nothing yet (retried on later ticks).</summary>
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

		/// <summary>Engine-loader retries for keys that were served by a fallback decoder
		/// (mirrors the native online-image loader retrying ten ticks).</summary>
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
					texture = TryCreateEngineTextureFromPath(retry.FilePath, FakeImpostorCache.TileWidth * FakeImpostorCache.ViewCount, FakeImpostorCache.TileHeight * FakeImpostorCache.FrameCount);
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

		private static void LogKeyedSource(string texturePath, string loader)
		{
			if (_keyedSourceLogged) return;
			_keyedSourceLogged = true;
			Log($"[FakeImpostorCache] keyed texture source: '{Path.GetFileName(texturePath)}' via {loader}.", LogLevel.Warning);
		}

		private static long _waitingSinceTimestamp;
		private static bool _generationSummaryLogged;

		/// <summary>Pushes a final texture to exactly the impostors waiting for this key
		/// (pruning waiters whose entity died meanwhile).</summary>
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
				// A recapture must never compose the previous attempt's leftovers: SaveToFile is
				// asynchronous and every attempt reuses the same per-key raw file names.
				try
				{
					File.Delete(FakeImpostorFiles.AlphaPath(request.Key));
					for (int view = 0; view < ViewCount; view++)
						for (int pose = 0; pose < FrameCount; pose++)
							File.Delete(FakeImpostorFiles.ViewDumpPath(request.Key, view, pose));
				}
				catch { }
				// The capture scene is EMPTY with our own studio lighting - nothing but the
				// model and the clear color (alpha 0, like the native character tableaus) can
				// enter the frame, and the render target's alpha channel IS the transparency:
				// single pass, no matte. Postfx stays ON (tableau-requires-postfx); the billboard
				// renders after postfx so the mission does not tonemap the captured pixels a
				// second time.
				FakeImpostorCaptureScene.EnsureCaptureScene();
				if (FakeImpostorCaptureScene._camera == null) FakeImpostorCaptureScene._camera = Camera.CreateCamera();
				EnsureTableau(FakeImpostorCaptureScene._scene);
				MatrixFrame frame = new MatrixFrame(Mat3.Identity, FakeImpostorCaptureScene._captureAnchor);
				// Face the impostor camera (camera on the +X side, same heading math as the fakes).
				frame.rotation.ApplyEulerAngles(new Vec3(0f, 0f, -(float)Math.PI / 2f));

				// The model is a Lod1 (simple skeleton) fake: synchronous mesh loads, no FaceGen /
				// AgentVisuals budget dependency. Good enough quality for a distant billboard.
				// Not registered: it is ticked by the tableau renders themselves, despawned right
				// after the capture.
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
				// Record the walk clip's real duration so moving impostors play the captured
				// poses at the same cadence as the animation instead of a guessed speed.
				SetWalkCycleSeconds(request.Key, FakeAgentHelper.GetCaptureWalkCycleSeconds(_model));
				// Calibration may have corrected the entity yaw; the four captures are offsets
				// around this corrected front. Rotate back to the front before the first render.
				request.CaptureScale = FakeImpostorCaptureScene.CaptureFrameScale(_model);
				FakeImpostorCaptureScene._captureFrontYaw = FakeAgentHelper.ExtractYaw(_model.Root.GetGlobalFrame());
				FakeImpostorCaptureScene.ApplyCaptureView(_model, 0);
				_captureFrame = 0;
				ApplyCapturePose(0);
				_pendingFrameHeight = FakeImpostorCaptureScene.FrameCamera(_model, request);
				Log($"[FakeImpostorCache] capturing '{request.Key}' ({ViewCount} views x {FrameCount} frames) in the capture scene (frame {_pendingFrameHeight:0.00} m, race scale {FakeImpostorCaptureScene.CaptureFrameScale(_model):0.00}).", LogLevel.Debug);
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
			// Freeze the pose: the tableau scene advances fake skeletons on EVERY tableau render
			// (tableau-skeleton-advance-per-render). Without freezing, the model drifts between
			// tile renders and the composed atlas bakes inconsistent poses.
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
				// Cloth keeps simulating on scene ticks; freeze it so every dumped tile renders
				// the exact same silhouette.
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

		/// <summary>Samples the idle pose (frame 0) or one walk pose (frames 1..WalkFrameCount)
		/// and locks the skeleton there. The render loop switches poses between dumped tiles;
		/// each tile always renders the same frozen pose (see FreezeCapturePose).</summary>
		private static void ApplyCapturePose(int frame)
		{
			if (_model == null) return;
			if (frame <= IdleFrame)
			{
				FakeAgentHelper.SetCapturePose(_model, idle: true, phase: 0f);
				return;
			}
			FakeAgentHelper.SetCapturePose(_model, idle: false, phase: (frame - 1f) / WalkFrameCount);
		}

		private static void AbortCurrent()
		{
			_phase = Phase.Idle;
			// Drop the references only after parking: EnsureTableau/OnRender left the view in
			// continuous rendering, and an unparked tableau keeps rendering (and burning GPU)
			// every frame for the rest of the session - the capture scene lives on by design.
			ParkActiveView();
			if (_current != null) _inFlight.Remove(_current.Key);
			_model?.Despawn();
			_model = null;
			_current = null;
			_activeView = null;
			_activeTexture = null;
		}

		/// <summary>Stops the active capture tableau from rendering every frame. The teardown
		/// and abort paths drop it without FinishCurrent's parking step - and the offscreen
		/// capture scene is deliberately kept alive, so an unparked view never stops.</summary>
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
			// Stop accepting render callbacks before parking the view: OnRender re-enables
			// continuous rendering on every callback, so a late callback could unpark it.
			_phase = Phase.Idle;
			try
			{
				if (_activeTexture != null)
				{
					FakeImpostorFiles.SaveFrameHeight(_current.Key, _pendingFrameHeight);
					// Park THIS tableau with the recipe proven VISIBLE in-game (SetRenderOnDemand
					// variants made the impostors vanish).
					_activeView.SetContinuousRendering(false);
					_activeView.SetDoNotRenderThisFrame(true);
					// All per-view dumps are on disk: the deferred step composes the transparent
					// atlas from them and serves the texture. The raw tableau texture is NOT
					// assigned meanwhile - impostors stay invisible until composed.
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

		/// <summary>Each impostor key gets its OWN tableau, kept alive and parked after its single
		/// capture (the shared-tableau + readback design failed: readback AVs on tableau targets,
		/// and re-enabling a parked tableau stalled the render callback).</summary>
		private static void EnsureTableau(Scene scene)
		{
			_captureScene = scene;
			_activeTexture = TableauView.AddTableau("FakeImpostor_" + _tableauIndex++, new RenderTargetComponent.TextureUpdateEventHandler(OnRender), scene, TileWidth, TileHeight);
			_activeView = _activeTexture.TableauView;
			// Dedicated empty capture scene: no skybox, the clear color (alpha 0) is the whole
			// background, and the render target's alpha channel is the atlas transparency.
			_activeView.SetSceneUsesSkybox(false);
			_activeView.SetSceneUsesContour(false);
			_activeView.SetDeleteAfterRendering(false);
			_activeView.SetClearColor(0u);
			// AA/filtering/sharpen would blend background pixels into the silhouette
			// (docs/native_limitations.md#tableau-postfx-aa-blends-capture-background).
			// Tonemapping stays: the billboard must match the Lod1 look.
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
				// Tableaus REQUIRE postfx (tableau-requires-postfx: without it the render is
				// partial/black). The texture therefore carries tonemapped pixels; the billboard
				// renders AFTER postfx so the mission frame does not tonemap them a second time.
				_activeView.SetRenderWithPostfx(true);
				// The view flags are not sticky across tableau renders: the engine re-applies
				// its own defaults. Native tableaus re-apply the whole recipe in every
				// continuous-render callback - do the same
				// (docs/native_limitations.md#tableau-view-flags-not-sticky).
				_activeView.SetCamera(FakeImpostorCaptureScene._camera);
				_activeView.SetScene(_captureScene);
				_activeView.SetClearColor(0u);
				_activeView.SetPostfxConfigParams(unchecked((int)0xFFFBF83F));
				_activeView.SetSceneUsesSkybox(false);
				_activeView.SetDeleteAfterRendering(false);
				_activeView.SetContinuousRendering(true);
				_renderFrames++;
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

		/// <summary>Mission teardown: the engine releases runtime textures at scene transitions
		/// (billboards came back BLACK after re-entering a mission) and batch entities die with
		/// their scene. Called while the scene is still alive: tears the batches down safely,
		/// drops the session texture cache (the next mission reloads from the persisted PNGs)
		/// and resets the pipeline. The offscreen capture scene itself lives on (tableau-scene-
		/// lifetime: destroying it deadlocks the render thread).</summary>
		public static void OnMissionEnded()
		{
			try
			{
				FakeImpostorBatch.Clear();
				_textures.Clear();
				_inFlight.Clear();
				_pending.Clear();
				_requestByKey.Clear();
				_recaptureCounts.Clear();
				_dumpRetryCounts.Clear();
				_engineLoadRetries.Clear();
				_waitingImpostors.Clear();
				_pendingDumpedKeys.Clear();
				// Park before nulling: the capture FSM may sit in Spawning/WaitingRender when the
				// mission ends - EnsureTableau/OnRender left the view in continuous rendering.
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
