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
	/// time, streamed over frames: a one-off simple-skeleton model fake is rendered into its
	/// own tableau INSIDE the mission scene (lighting matches the billboards' scene), dumped to
	/// disk, and keyed to transparency with a two-background difference matte (magenta/cyan
	/// unlit backdrop). Textures are keyed by character + culture + colors + mounted and
	/// persisted as PNGs, so later sessions skip generation.
	///
	/// The texture is a view x pose atlas: four captures (front/right/back/left) in columns,
	/// an idle pose plus evenly spaced walk poses in rows, produced by rotating the frozen
	/// model in 90 deg steps around its calibrated front under the same camera/sun. Quads
	/// sample one tile, so the crowd keeps one texture and one draw call per batch; only
	/// capture time and texture memory grow. Engine invariants (tableau/postfx/skybox/matte
	/// rules) live in the method comments below and in docs/native_limitations.md.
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
			/// <summary>Race scale of the captured model (1 for mounted captures: the rotated
			/// mount root is unscaled, the rider's scale sits in its local frame). Used by the
			/// silhouette diagnostic to catch a capture that lost its entity scale.</summary>
			public float CaptureScale = 1f;
			/// <summary>Scene of the requesting impostor: its time of day drives the capture
			/// atmosphere so billboards match the lighting of the mission they appear in.</summary>
			public Scene SourceScene;
			/// <summary>Set only for THIS key after repeated unusable in-mission mattes. A
			/// session-wide fallback flag was the v13 bug: one bad capture repointed every later
			/// billboard at the offscreen scene, which is lit by blue sky ambient only.</summary>
			public bool UseOffscreen;
		}

		private static readonly Queue<Request> _pending = new Queue<Request>();
		private static readonly Dictionary<string, Texture> _textures = new Dictionary<string, Texture>();
		/// <summary>Lod2 fakes waiting for their texture (registered by <see cref="Enqueue"/>).</summary>
		private static readonly List<FakeAgent> _waitingImpostors = new List<FakeAgent>();
		/// <summary>Original request per key - lets a failed key be re-queued for a fresh capture
		/// (self-heal: the impostors keep their waiter registration and get the new texture).</summary>
		private static readonly Dictionary<string, Request> _requestByKey = new Dictionary<string, Request>();
		private static readonly Dictionary<string, int> _recaptureCounts = new Dictionary<string, int>();
		/// <summary>In-mission matte retries per key before only that key uses the offscreen scene.</summary>
		private static readonly Dictionary<string, int> _inMissionAttempts = new Dictionary<string, int>();
		/// <summary>Keys currently being captured (raw texture no longer cached while in flight).</summary>
		private static readonly HashSet<string> _inFlight = new HashSet<string>(StringComparer.Ordinal);

		private static TableauView _activeView;
		private static Texture _activeTexture;
		private static FakeAgent _model;
		private enum Phase { Idle, Spawning, WaitingRender }
		private static Phase _phase = Phase.Idle;
		private static Request _current;
		private static int _renderFrames;
		private static int _tableauIndex;
		/// <summary>Capture pass: 0 = magenta background, 1 = cyan background (difference matte).</summary>
		private static int _renderPass;
		/// <summary>Which impostor view is being rendered for the current pass.</summary>
		private static int _viewIndex;
		/// <summary>A view capture has been dumped and is waiting for the async save to drain.</summary>
		private static bool _viewDumped;
		private static int _graceFrames;
		/// <summary>Which captured walk pose is being rendered (inside the current view/pass).</summary>
		private static int _captureFrame;
		private const uint MagentaClear = 0xFFFF00FF;
		private const uint CyanClear = 0xFF00FFFF;

		/// <summary>Impostor views packed into ONE atlas texture: front (+0°), right (+90°),
		/// back (+180°), left (-90°) around the character's heading, captured by rotating the
		/// model in place under the mission lighting.</summary>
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
		/// matted. Benchmarks use this to avoid measuring the cold-cache capture (a v20 atlas
		/// captures 4 views x 9 poses x 2 matte passes = 72 renders per key) instead of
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
			Request request = new Request { Key = key, Character = character, CultureId = cultureId, SwapColors = swapColors, EquipmentSeed = equipmentSeed, Mounted = mounted, SourceScene = impostor.Scene };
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
						// One dump per view, pose and pass. SaveToFile is asynchronous, so each
						// dump gets two grace frames before the model rotates / the pose or the
						// background swaps; the dumps are composed into the atlas during the
						// deferred matte step (which retries incomplete files and recaptures
						// when needed).
						if (!_viewDumped)
						{
							DumpTexture(FakeImpostorFiles.ViewPngFile(_current.Key, _renderPass, _viewIndex, _captureFrame));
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
									if (_renderPass == 0)
									{
										_renderPass = 1;
										FakeImpostorCaptureScene.ApplyCaptureView(_model, 0);
									}
									else
									{
										FinishCurrent();
										return;
									}
								}
								else FakeImpostorCaptureScene.ApplyCaptureView(_model, _viewIndex);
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
			string alphaPath = Path.Combine(FakeImpostorFiles.GetImpostorDirectory(), FakeImpostorFiles.AlphaPngFile(key));
			if (!File.Exists(alphaPath))
			{
				// No keyed PNG yet, but both raw captures may already be on disk from an earlier
				// matting version: re-matte from them (fast) instead of recapturing.
				float reMatteTod = _pending.Count > 0 ? _pending.Peek().SourceScene?.TimeOfDay ?? -1f : -1f;
				// A rejected pair is left for the normal capture path: the pending request is
				// still queued, so it will be regenerated instead of served from stale dumps.
				if (TryMatteFromDumps(key, allowChromaFallback: false, out _) && FakeImpostorFiles.LoadFrameHeight(key, reMatteTod)) return true;
				return false;
			}
			try
			{
				// Persisted textures bake their capture lighting: reuse them only under the same
				// time of day, otherwise recapture for the current mission's lighting.
				float expectedTod = _pending.Count > 0 ? _pending.Peek().SourceScene?.TimeOfDay ?? -1f : -1f;
				if (!FakeImpostorFiles.LoadFrameHeight(key, expectedTod)) return false;
				byte[] pixels = FakeImpostorImage.LoadPngPixels(alphaPath, out int width, out int height);
				// Upgrade a PNG baked before the bleed pass existed: rewrite it once so the
				// engine's mip generation and bilinear filtering see model colors, not the
				// magenta matte, in the transparent texels.
				if (FakeImpostorImage.BleedBackgroundColor(pixels, width, height)) FakeImpostorImage.SavePng(alphaPath, pixels, width, height);
				Texture texture = LoadKeyedTexture(key, alphaPath, pixels, width, height);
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

		/// <summary>Processes a dumped capture pair: the dumps are validated (SaveToFile completes
		/// asynchronously), matted from disk and served. Incomplete dumps are retried, then the
		/// key is recaptured.</summary>
		private static void ProcessOneDumpedKey()
		{
			if (_pendingDumpedKeys.Count == 0) return;
			string key = _pendingDumpedKeys.Dequeue();
			try
			{
				if (TryMatteFromDumps(key, allowChromaFallback: false, out bool rejected))
				{
					_dumpRetryCounts.Remove(key);
					_recaptureCounts.Remove(key);
					return;
				}
				if (rejected)
				{
					// The pair rendered successfully but its background is not a controllable
					// matte color (e.g. the mission sky). Retry this key in-mission first; only a
					// key that keeps failing falls back to the offscreen scene.
					_dumpRetryCounts.Remove(key);
					OnUnusableCapture(key);
					return;
				}
				int attempts = (_dumpRetryCounts.TryGetValue(key, out int count) ? count : 0) + 1;
				_dumpRetryCounts[key] = attempts;
				if (attempts < MaxDumpRetries)
				{
					_pendingDumpedKeys.Enqueue(key);
					return;
				}
				// Give up waiting for the cyan pass: chroma-key the magenta render alone (halos
				// possible) when it exists, otherwise recapture the key.
				if (TryMatteFromDumps(key, allowChromaFallback: true, out rejected))
				{
					Log($"[FakeImpostorCache] cyan pass for '{key}' never completed - chroma-key fallback.", LogLevel.Warning);
					_dumpRetryCounts.Remove(key);
					_recaptureCounts.Remove(key);
					return;
				}
				if (rejected)
				{
					_dumpRetryCounts.Remove(key);
					OnUnusableCapture(key);
					return;
				}
				Log($"[FakeImpostorCache] dumped PNG for '{key}' never completed - recapturing.", LogLevel.Warning);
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

		/// <summary>Mattes a key from the raw capture pair on disk and serves the texture.
		/// Returns false while the dumps are incomplete (rejected stays false) or when the
		/// backgrounds are unusable (rejected = true; the caller retries in-mission or switches
		/// that key to the offscreen scene).</summary>
		private static bool TryMatteFromDumps(string key, bool allowChromaFallback, out bool rejected)
		{
			rejected = false;
			// v15 captures dump one PNG per view/pass; compose the atlas first. This is also the
			// retry point for async dumps, so a view file that appears one frame late is picked
			// up instead of forcing a recapture.
			FakeImpostorFiles.EnsureComposedAtlas(key);
			string rawPath = Path.Combine(FakeImpostorFiles.GetImpostorDirectory(), FakeImpostorFiles.RawPngFile(key));
			string cyanPath = Path.Combine(FakeImpostorFiles.GetImpostorDirectory(), FakeImpostorFiles.RawCyanPngFile(key));
			bool magentaReady = FakeImpostorFiles.IsCompletePng(rawPath);
			bool cyanReady = FakeImpostorFiles.IsCompletePng(cyanPath);
			if (!magentaReady || (!cyanReady && !allowChromaFallback)) return false;
			byte[] pixels = FakeImpostorImage.LoadPngPixels(rawPath, out int width, out int height);
			if (cyanReady)
			{
				byte[] cyan = FakeImpostorImage.LoadPngPixels(cyanPath, out int cyanWidth, out int cyanHeight);
				if (cyanWidth == width && cyanHeight == height)
				{
					if (!FakeImpostorImage.DifferenceMatte(pixels, cyan, width, height, key))
					{
						// The passes do not share a controllable background: retrying in-mission
						// is the caller's job, then the offscreen fallback for this key only.
						rejected = true;
						return false;
					}
				}
				else if (!allowChromaFallback) return false;
				else if (!FakeImpostorImage.TrySampleBackdrop(pixels, width, height, expectMagenta: true, out _))
				{
					Log($"[FakeImpostorCache] magenta pass of '{key}' has no magenta background - capture rejected.", LogLevel.Warning);
					rejected = true;
					return false;
				}
				else FakeImpostorImage.ChromaKeyWithDespill(pixels, width, height);
			}
			else if (!FakeImpostorImage.TrySampleBackdrop(pixels, width, height, expectMagenta: true, out _))
			{
				Log($"[FakeImpostorCache] magenta pass of '{key}' has no magenta background - capture rejected.", LogLevel.Warning);
				rejected = true;
				return false;
			}
			else FakeImpostorImage.ChromaKeyWithDespill(pixels, width, height);
			string alphaPath = Path.Combine(FakeImpostorFiles.GetImpostorDirectory(), FakeImpostorFiles.AlphaPngFile(key));
			// Transparent texels still hold the matte background RGB; bleed the silhouette color
			// into them before the engine builds mipmaps (the purple fringe on distant quads).
			FakeImpostorImage.BleedBackgroundColor(pixels, width, height);
			FakeImpostorImage.LogSilhouetteFill(key, pixels, width, height, FakeImpostorFiles.GetStoredFrameHeight(key), _requestByKey.TryGetValue(key, out Request silhouetteRequest) ? silhouetteRequest.CaptureScale : 1f);
			FakeImpostorImage.SavePng(alphaPath, pixels, width, height);
			// The keyed PNG goes through Texture.CreateTextureFromPath (the loader that
			// preserves alpha); see LoadKeyedTexture.
			Texture keyed = LoadKeyedTexture(key, alphaPath, pixels, width, height);
			_textures[key] = keyed;
			_inFlight.Remove(key);
			_inMissionAttempts.Remove(key);
			FakeImpostorFiles.DeleteViewDumps(key);
			AssignTexture(key, keyed);
			Log($"[FakeImpostorCache] '{key}' matted ({ViewCount}-view x {FrameCount}-pose atlas) - transparent impostor active.", LogLevel.Warning);
			return true;
		}

		/// <summary>Called when a capture pair cannot be matted: retry in the mission scene for
		/// this key; only after repeated failures does THAT key switch to the offscreen scene
		/// (a session-wide switch made every later billboard blue).</summary>
		private static void OnUnusableCapture(string key)
		{
			_inFlight.Remove(key);
			if (_requestByKey.TryGetValue(key, out Request request) && request.SourceScene != null && !request.UseOffscreen)
			{
				_inMissionAttempts.TryGetValue(key, out int attempts);
				if (attempts < MaxInMissionCaptureRetries)
				{
					_inMissionAttempts[key] = attempts + 1;
					Log($"[FakeImpostorCache] capture of '{key}' has no usable background - retrying in the mission scene (attempt {attempts + 1}/{MaxInMissionCaptureRetries}).", LogLevel.Warning);
				}
				else
				{
					request.UseOffscreen = true;
					Log($"[FakeImpostorCache] capture of '{key}' keeps failing in the mission scene - only this key uses the offscreen fallback.", LogLevel.Warning);
				}
			}
			TryRequeueGeneration(key);
		}

		private const int MaxDumpRetries = 20;
		/// <summary>Budget per key: first in-mission attempts, then the offscreen fallback.</summary>
		private const int MaxRecapturesPerKey = 4;
		private const int MaxInMissionCaptureRetries = 1;
		private const int ModelSettleFrames = 6;
		/// <summary>Upper bound on the resource wait in <see cref="Phase.Spawning"/> (~1.5 s at
		/// 60 fps): past it the capture proceeds even if the check still reports unfinished
		/// resources, so an unpumped queue can never stall generation forever.</summary>
		private const int MaxSettleFrames = 90;

		/// <summary>Self-heal for a permanently failed dump: re-queue a fresh capture of the same
		/// key (bounded per session). The waiting impostors keep their registration, so a new
		/// capture replaces the raw opaque texture live - the first-run magenta planes heal.</summary>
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
		/// channel. In-memory decoders are a fallback; when one of them wins, an engine-loader
		/// retry is queued (the native loader may answer on a later tick).</summary>
		private static Texture LoadKeyedTexture(string key, string pngPath, byte[] keyedPixels, int width, int height)
		{
			if (File.Exists(pngPath))
			{
				Texture fromPath = TryCreateEngineTextureFromPath(pngPath, width, height);
				if (fromPath != null)
				{
					LogKeyedSource(pngPath, width, height, "CreateTextureFromPath");
					return fromPath;
				}
				try
				{
					Texture fromMemory = Texture.CreateFromMemory(File.ReadAllBytes(pngPath));
					if (fromMemory != null)
					{
						LogKeyedSource(pngPath, width, height, "CreateFromMemory");
						ScheduleEngineLoadRetry(key, pngPath, width, height);
						return fromMemory;
					}
				}
				catch (Exception ex)
				{
					Log($"[FakeImpostorCache] engine decode of '{Path.GetFileName(pngPath)}' failed ({ex.Message}) - falling back to raw pixels.", LogLevel.Warning);
				}
			}
			LogKeyedSource(pngPath, width, height, "CreateFromByteArray (raw pixels)");
			ScheduleEngineLoadRetry(key, pngPath, width, height);
			return Texture.CreateFromByteArray(keyedPixels, width, height);
		}

		/// <summary>Impostor staging folder handed to the engine as a RELATIVE platform path:
		/// <c>CreateTextureFromPath</c> returns null for absolute directories (which silently
		/// fell back to the no-alpha loader). The atlas is copied into the user-documents
		/// staging folder first.</summary>
		private static readonly PlatformDirectoryPath EngineImpostorFolder =
			new PlatformDirectoryPath(PlatformFileType.User, "Alliance/Impostors");

		/// <summary>Loads the keyed file through <see cref="Texture.CreateTextureFromPath"/> after
		/// staging it where the relative platform path resolves. Returns null when the native
		/// loader has nothing yet (retried on later ticks).</summary>
		private static Texture TryCreateEngineTextureFromPath(string texturePath, int width, int height)
		{
			try
			{
				string fileName = Path.GetFileName(texturePath);
				if (string.IsNullOrEmpty(fileName)) return null;
				PlatformFilePath relativePath = new PlatformFilePath(EngineImpostorFolder, fileName);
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
				Texture texture = Texture.CreateTextureFromPath(relativePath);
				if (texture == null) return null;
				// A streamed texture can report 0 until loaded; only reject a WRONG size.
				if (texture.Width > 0 && texture.Height > 0 && (texture.Width != width || texture.Height != height))
				{
					Log($"[FakeImpostorCache] texture loader returned {texture.Width}x{texture.Height} for '{fileName}' (expected {width}x{height}) - falling back.", LogLevel.Warning);
					return null;
				}
				return texture;
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] CreateTextureFromPath of '{Path.GetFileName(texturePath)}' failed ({ex.Message}) - trying in-memory decoders.", LogLevel.Warning);
				return null;
			}
		}

		/// <summary>Engine-loader retries for keys that were served by a fallback decoder
		/// (mirrors the native online-image loader retrying ten ticks).</summary>
		private sealed class EngineLoadRetry
		{
			public string Key;
			public string FilePath;
			public int Width;
			public int Height;
			public int Attempts;
		}

		private static readonly Dictionary<string, EngineLoadRetry> _engineLoadRetries =
			new Dictionary<string, EngineLoadRetry>();

		private static void ScheduleEngineLoadRetry(string key, string filePath, int width, int height)
		{
			if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(filePath)) return;
			_engineLoadRetries[key] = new EngineLoadRetry { Key = key, FilePath = filePath, Width = width, Height = height };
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
					texture = TryCreateEngineTextureFromPath(retry.FilePath, retry.Width, retry.Height);
				}
				if (texture != null)
				{
					_textures[retry.Key] = texture;
					AssignTexture(retry.Key, texture);
					Log($"[FakeImpostorCache] engine texture loader served '{Path.GetFileName(retry.FilePath)}' after {retry.Attempts} frame(s) - alpha cutout active.", LogLevel.Warning);
					(finished ??= new List<EngineLoadRetry>()).Add(retry);
				}
				else if (retry.Attempts >= 30)
				{
					Log($"[FakeImpostorCache] engine texture loader never returned '{Path.GetFileName(retry.FilePath)}' - keeping the fallback texture (no alpha cutout).", LogLevel.Warning);
					(finished ??= new List<EngineLoadRetry>()).Add(retry);
				}
			}
			if (finished != null)
			{
				foreach (EngineLoadRetry retry in finished) _engineLoadRetries.Remove(retry.Key);
			}
		}

		private static void LogKeyedSource(string texturePath, int width, int height, string loader)
		{
			if (_keyedSourceLogged) return;
			_keyedSourceLogged = true;
			Log($"[FakeImpostorCache] keyed texture source: '{Path.GetFileName(texturePath)}' {width}x{height} via {loader}.", LogLevel.Warning);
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
				// A recapture must never matte the previous attempt's leftovers: SaveToFile is
				// asynchronous and every attempt reuses the same per-key raw file names.
				try
				{
					string directory = FakeImpostorFiles.GetImpostorDirectory();
					File.Delete(Path.Combine(directory, FakeImpostorFiles.RawPngFile(request.Key)));
					File.Delete(Path.Combine(directory, FakeImpostorFiles.RawCyanPngFile(request.Key)));
					for (int pass = 0; pass < 2; pass++)
						for (int view = 0; view < ViewCount; view++)
							for (int pose = 0; pose < FrameCount; pose++)
								File.Delete(Path.Combine(directory, FakeImpostorFiles.ViewPngFile(request.Key, pass, view, pose)));
				}
				catch { }
				// Capture INSIDE the mission scene: its atmosphere (sun, ambient, fog, weather)
				// lights the model exactly like the agents next to the billboards. The former
				// offscreen scene only approximated it (mission time of day) and always came out
				// tinted - the dark/blue/green billboards. The matte background is an UNLIT
				// BACKDROP QUAD behind the model (magenta/cyan), so the mission skybox stays
				// untouched - SetSceneUsesSkybox(false) blackened the live mission sky. Postfx
				// stays ON (tableau-requires-postfx); the billboard renders after postfx so the
				// mission does not tonemap the captured pixels a second time.
				FakeImpostorCaptureScene.EnsureOffscreenScene();
				if (FakeImpostorCaptureScene._camera == null) FakeImpostorCaptureScene._camera = Camera.CreateCamera();
				// Per-key fallback: one unusable in-mission matte must never repoint the whole
				// session at the offscreen scene (offscreen lighting is sky-ambient only).
				bool useMissionScene = request.SourceScene != null && !request.UseOffscreen;
				Scene captureScene = useMissionScene ? request.SourceScene : FakeImpostorCaptureScene._scene;
				if (useMissionScene) FakeImpostorCaptureScene.PendingTod = request.SourceScene.TimeOfDay;
				else FakeImpostorCaptureScene.ApplyCaptureAtmosphere(request);
				// High above gameplay: nothing occludes, the lighting is the scene's own. The
				// camera framing is ANCHOR-RELATIVE (a 1000 m anchor with absolute bounds broke
				// the auto-frame: big units no longer fit).
				FakeImpostorCaptureScene._captureAnchor = useMissionScene ? new Vec3(0f, 0f, 1000f) : Vec3.Zero;
				EnsureTableau(captureScene);
				MatrixFrame frame = new MatrixFrame(Mat3.Identity, FakeImpostorCaptureScene._captureAnchor);
				// Face the impostor camera (camera on the +X side, same heading math as the fakes).
				frame.rotation.ApplyEulerAngles(new Vec3(0f, 0f, -(float)Math.PI / 2f));

				// The model is a Lod1 (simple skeleton) fake: synchronous mesh loads, no FaceGen /
				// AgentVisuals budget dependency. Good enough quality for a distant billboard.
				// Not registered: it is ticked by the tableau renders themselves, despawned right
				// after the capture.
				_model = new FakeAgent(captureScene, frame, request.Character, request.CultureId, $"ImpostorModel_{request.Key}",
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
				_pendingFrameHeight = FakeImpostorCaptureScene.FrameCamera(_model, request, captureScene);
				Log($"[FakeImpostorCache] capturing '{request.Key}' ({ViewCount} views x {FrameCount} frames) in the {(useMissionScene ? "mission" : "offscreen")} scene (frame {_pendingFrameHeight:0.00} m, race scale {FakeImpostorCaptureScene.CaptureFrameScale(_model):0.00}, quad {(FakeImpostorBackdrop.Ready ? "ready" : "MISSING")}).", LogLevel.Debug);
				_phase = Phase.Spawning;
				_renderFrames = 0;
				_renderPass = 0;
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
			// (tableau-skeleton-advance-per-render). Without freezing, the model moves between
			// the magenta and cyan passes, so the difference matte reads the edge shift as
			// partial coverage and bakes a green/magenta rim around the silhouette.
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
				// Cloth keeps simulating on scene ticks; freeze it before the skeleton so the
				// two matte passes render the exact same silhouette.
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
		/// the two matte passes of a tile always render the same frozen pose (see
		/// <see cref="FreezeCapturePose"/>).</summary>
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
			// every frame for the rest of the session - the offscreen scene lives on by design.
			ParkActiveView();
			if (_current != null) _inFlight.Remove(_current.Key);
			FakeImpostorBackdrop.Remove();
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
					FakeImpostorFiles.SaveFrameHeight(_current.Key, _pendingFrameHeight, FakeImpostorCaptureScene.PendingTod);
					// Park THIS tableau with the recipe proven VISIBLE in-game (SetRenderOnDemand
					// variants made the impostors vanish).
					_activeView.SetContinuousRendering(false);
					_activeView.SetDoNotRenderThisFrame(true);
					// All per-view dumps are on disk: the deferred matte step composes the
					// magenta/cyan atlases from them and serves the transparent texture. The raw
					// tableau texture is NOT assigned meanwhile - impostors stay invisible until
					// matted.
					_pendingDumpedKeys.Enqueue(_current.Key);
				}
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] capturing '{_current.Key}' failed ({ex.Message}).", LogLevel.Error);
			}
			FakeImpostorBackdrop.Remove();
			_model?.Despawn();
			_model = null;
			_current = null;
			_activeView = null;
			_activeTexture = null;
			_phase = Phase.Idle;
		}

		/// <summary>Scene being captured: the live mission when it can be matted, otherwise the
		/// dedicated offscreen fallback scene (per key, see Request.UseOffscreen).</summary>
		private static Scene _captureScene;



		/// <summary>Each impostor key gets its OWN tableau, kept alive and parked after its single
		/// capture (the shared-tableau + readback design failed: readback AVs on tableau targets,
		/// and re-enabling a parked tableau stalled the render callback).</summary>
		private static void EnsureTableau(Scene scene)
		{
			_captureScene = scene;
			_activeTexture = TableauView.AddTableau("FakeImpostor_" + _tableauIndex++, new RenderTargetComponent.TextureUpdateEventHandler(OnRender), scene, TileWidth, TileHeight);
			_activeView = _activeTexture.TableauView;
			// TableauView.AddTableau -> Texture.CreateTableauTexture force-disables the skybox on
			// its view, and that flag blackens the LIVE mission sky when the tableau renders the
			// mission scene (only a scene reload restores it). Re-enable it for the mission scene:
			// the matte backdrop quad covers the capture frame. The offscreen fallback keeps the
			// skybox OFF so its clear color is a guaranteed matte background.
			_activeView.SetSceneUsesSkybox(scene != FakeImpostorCaptureScene._scene);
			_activeView.SetSceneUsesContour(false);
			_activeView.SetDeleteAfterRendering(false);
			// The capture changes its background between passes: AA/filtering/sharpen would blend
			// the previous pass's magenta into the cyan one and into the silhouette (the colored
			// fringe on thin geometry). Tonemapping/bloom stay: the billboard must match the
			// Lod1 look (docs/native_limitations.md#tableau-postfx-aa-blends-capture-background).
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
				// its own defaults (notably SetSceneUsesSkybox(false), the API that blackens the
				// LIVE mission sky). Native tableaus re-apply the whole recipe in every
				// continuous-render callback - do the same
				// (docs/native_limitations.md#tableau-view-flags-not-sticky).
				_activeView.SetCamera(FakeImpostorCaptureScene._camera);
				_activeView.SetScene(_captureScene);
				// Keep the AA/sharpen bits cleared per pass as well: they blend the pass
				// background into the silhouette (tableau-postfx-aa-blends-capture-background).
				_activeView.SetPostfxConfigParams(unchecked((int)0xFFFBF83F));
				// Offscreen fallback scene: keep the skybox OFF so the clear color always
				// provides the matte background even if the backdrop quad failed to spawn.
				// Mission scene: keep it ON - the flag blackens the live mission sky.
				_activeView.SetSceneUsesSkybox(_captureScene != FakeImpostorCaptureScene._scene);
				_activeView.SetDeleteAfterRendering(false);
				_activeView.SetContinuousRendering(true);
				// Two-background difference matte: the unlit backdrop behind the model is solid
				// magenta (pass 0) or cyan (pass 1). The pixel difference between the two renders
				// IS the agent's coverage - independent of the agent's own colors.
				FakeImpostorBackdrop.SetPass(_renderPass);
				_activeView.SetClearColor(_renderPass == 0 ? MagentaClear : CyanClear);
				_renderFrames++;
			}
			catch { }
		}

		private static void DumpTexture(string fileName)
		{
			try
			{
				string path = Path.Combine(FakeImpostorFiles.GetImpostorDirectory(), fileName);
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
				FakeImpostorBackdrop.Remove();
				FakeImpostorBackdrop.ResetResources();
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
				_inMissionAttempts.Clear();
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
