using System;
using System.Collections.Generic;
using Alliance.Common.Patch.Utilities;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.ObjectSystem;
using Alliance.Common.Core.Utils;

#if !SERVER
using TaleWorlds.MountAndBlade.View.Tableaus.Thumbnails;
#endif
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>
	/// A "fake" agent is a GameEntity dressed as a character, which can move and play raw animation clips.
	/// Used in cinematics, modding kit previews, revive system, as fake soldier, etc.
	/// Animation are raw clips driven by <see cref="TickAll"/>.
	/// Most data comes from <see cref="AllianceData"/>.
	/// Visual fidelity is a LOD tier (see <see cref="FakeAgentTier"/>), chosen at creation
	/// (callers can force one through the constructor's <c>tier</c> parameter), switchable at runtime 
	/// through <see cref="SetTier"/>, and optionally camera-managed by <see cref="UpdateTiers"/>.
	/// This file holds the state + facade + tier builders; shared dressing machinery lives
	/// in FakeAgentHelper.
	/// </summary>
	public class FakeAgent
	{
		/// <summary>
		/// Visual fidelity levels of a <see cref="FakeAgent"/>, from richest (Lod0) to cheapest (Lod2).
		/// </summary>
		public enum FakeAgentTier
		{
			/// <summary>Native body generator on an animation-bound skeleton: face morphs (morph
			/// key), skin tone, hair/beard, culture colors, native gear dressing. No facial
			/// animation pipeline - facial anims play through the raw skeleton API.
			/// Client only, requires a Game (FaceGen) - most expensive.</summary>
			Lod0FullVisuals,

			/// <summary>Raw skeleton wearing body/clothing meshes + rigid weapons bound to
			/// hand/holster bones. No morph key (hair/beard require facegen, the skin defines
			/// none). Relatively cheap, unlimited.</summary>
			Lod1SimpleSkeleton,

			/// <summary>Textured billboard plane standing in for the whole agent (rider + mount),
			/// from pre-generated keyed textures. For distant agents and very large crowds.</summary>
			Lod2Impostor,
		}

		// ----- State (fields) -----
		internal GameEntity _body;
		internal GameEntity _mountEntity;
		internal readonly Scene _scene;
		internal bool _registered = true;
		internal readonly float _walkSpeed;
		internal readonly float _runSpeed;
		internal readonly float _bodyScale;
		internal MatrixFrame _frame;
		internal Vec3? _moveDestination;
		internal float _moveSpeed;
		internal bool _movingWithClip;
		internal bool _followGround;
		internal float _groundSampleDistance;
		internal const float GroundSampleInterval = 0.5f;
		internal bool _groundSampleFailureLogged;
		internal static bool _groundSampleFailureLoggedOnce;
		internal ClipLooper _riderLoop;
		internal ClipLooper _mountLoop;
		internal readonly string _cultureId;
		internal string _bodyActionSetId;
		internal DefaultClips? _bodyClips;
		internal (DefaultClips Mount, DefaultClips Rider)? _mountedClips;
		internal readonly MatrixFrame? _mountFrame;
		internal readonly int _maxSheathed = DefaultMaxSheathed;
		internal readonly int _lodBiasOverride;
		internal bool _seatedOnMount;
		internal FakeAgentTier _tier;
		internal AllianceData.CharacterDefinition _character;
		internal int _equipmentSeed;
		internal AllianceData.SkinDefinition _skin;
		internal AllianceData.MonsterDefinition _monster;
		internal string _bodyPropertiesCode;
		internal uint _color1;
		internal uint _color2;
		internal bool _weaponsDrawn;
		internal bool _swapColors;
		internal int _tickCounter;
		internal bool _visible = true;
		internal bool _impostorTextured = true;
		internal string ImpostorTextureKey { get; set; }
		internal bool _batched;
		/// <summary>The batch already hid this fake's own quad (skips redundant native
		/// visibility calls at every batch publish).</summary>
		internal bool _hiddenByBatch;
		internal bool _allowBatching = true;
		internal float _impostorQuadWidth;
		internal float _impostorQuadHeight;
		internal float _impostorBaseHeight;
		internal float _impostorScale = 1f;
		internal Material _impostorMaterial;
		internal float _impostorBaseWidth;
		/// <summary>The atlas tile args currently applied to the impostor's single mesh
		/// (view and pose selection via the texture scalers) - updated only on change.</summary>
		internal int _impostorArgsView = -1;
		internal int _impostorArgsPose = -1;
		/// <summary>Camera yaw the impostor body was last rotated to (camera-facing pivot,
		/// updated only past a small threshold to spare native transform calls). Parking and
		/// Lod1 swaps invalidate it: a stale yaw left re-shown quads edge-on (invisible).</summary>
		internal float _impostorBodyYaw = 999f;
		internal bool _impostorYawValid;
		/// <summary>Pool key of the currently held Lod1 pooled visuals (null when not pooled).</summary>
		internal string _pooledVisualsKey;
		/// <summary>The fake's OWN impostor body, parked (masked off) while it is Lod1 and
		/// simply re-shown at the next promotion - a full rebuild costs ~1 ms.</summary>
		internal GameEntity _parkedImpostorBody;
		/// <summary>Pivot re-aim cost accounting (perf diagnostics, read/reset by the
		/// benchmark's perf window).</summary>
		private static readonly System.Diagnostics.Stopwatch _pivotWatch = new System.Diagnostics.Stopwatch();
		public static double PivotTotalMs { get; private set; }
		public static void ResetPivotTotal() => PivotTotalMs = 0;
		/// <summary>Walk cycle seconds and lockstep offset, cached at impostor generation.</summary>
		internal float _walkCycleSecondsCached = 1f;
		internal int _walkFrameOffsetCached;
		/// <summary>Heading cache: movers keep their direction for a whole walk, so the atan2
		/// runs once per direction change instead of once per impostor view refresh.</summary>
		internal bool _headingCacheDirty = true;
		internal float _cachedHeadingYaw;
		internal float _lastMoveDirectionX = float.MinValue;
		internal float _lastMoveDirectionY = float.MinValue;

		/// <summary>The fake's movement heading in radians (cached). Same convention as
		/// FakeAgentHelper.ExtractYaw: euler z of a +Y-facing rotation.</summary>
		internal float CachedHeadingYaw
		{
			get
			{
				if (_headingCacheDirty)
				{
					Vec3 forward = _frame.rotation.f;
					_cachedHeadingYaw = (float)Math.Atan2(-forward.x, forward.y);
					_headingCacheDirty = false;
				}
				return _cachedHeadingYaw;
			}
		}

		// ----- Public API (properties) -----
		public bool IsValid => _body != null && _body.WeakEntity.IsValid && (_mountEntity == null || _mountEntity.WeakEntity.IsValid);
		/// <summary>Visibility census (perf diagnostics): true when the fake HAS a body but the
		/// engine considers it invisible - catches fakes that vanished without a replacement.</summary>
		public bool IsVisuallyHidden => _body != null && _body.WeakEntity.IsValid && !_body.IsVisibleIncludeParents();
		/// <summary>An individual impostor whose texture never arrived (the quad stays hidden
		/// by design until textured) - the "demoted fake never replaced by a LOD2" state.</summary>
		public bool IsImpostorTexturePending => _tier == FakeAgentTier.Lod2Impostor && !_batched
			&& !_impostorTextured;
		/// <summary>Visibility census: an impostor hidden while NOT batched (the batch draws
		/// batched members, so their hidden body is by design - individual ones are not).</summary>
		public bool IsImpostorHiddenWhileIndividual => _tier == FakeAgentTier.Lod2Impostor && !_batched
			&& _body != null && _body.WeakEntity.IsValid && !_body.IsVisibleIncludeParents();
		/// <summary>Position census (perf diagnostics): the visual entity lags its logical
		/// frame by a large margin - the "fake left behind/duplicated" state.</summary>
		public bool IsVisualPositionStale
		{
			get
			{
				GameEntity root = Root;
				if (root == null || !root.WeakEntity.IsValid || _character == null) return false;
				return (root.GlobalPosition - _frame.origin).Length > 1.5f;
			}
		}
		/// <summary>True while the fake is walking toward a MoveTo destination.</summary>
		public bool IsMoving => _moveDestination.HasValue;
		/// <summary>Whether the fake is currently batched into a merged impostor mesh.</summary>
		public bool IsBatched => _batched;
		/// <summary>The fake's logical position.</summary>
		public Vec3 Position => _frame.origin;
		public string Name { get; }
		/// <summary>Current visual fidelity level (see <see cref="FakeAgentTier"/>).</summary>
		public FakeAgentTier Tier => _tier;
		/// <summary>Entity carrying the fake's world frame: the mount when the fake is actually
		/// seated on it, the body otherwise (unseated preview mounts stand beside the rider).</summary>
		public GameEntity Root => _seatedOnMount && _mountEntity != null ? _mountEntity : _body;
		/// <summary>True when the rider has been re-parented onto its mount's seat.</summary>
		public bool IsSeatedOnMount => _seatedOnMount;
		public Skeleton RiderSkeleton => _body?.Skeleton;
		public string BodyActionSetId => _bodyActionSetId;
		public float FrameScale => _tier == FakeAgentTier.Lod2Impostor ? _impostorScale : _bodyScale;
		public float BodyScale => _bodyScale;
		public bool AutoTier { get; set; }

		public override string ToString() => $"[FakeAgent] '{Name}'";

		// ----- Constants -----
		internal const string DefaultIdleClip = "inventory_idle";
		internal const string DefaultMountedIdleClip = "horse_rider_stand_1";
		internal const string DefaultMountIdleClip = "horse_stand_1";
		internal const string DefaultMountWalkClip = "horse_walkfast";
		internal const string DefaultMountTrotClip = "horse_gait_trot_2";
		internal const float DefaultWalkSpeed = 1.6f;
		internal const float MaxClipOffset = 0.1f;
		internal const float MaxFastClipOffset = 0.01f;
		internal const float MaxMoveClipOffset = 0.5f;

		// Standard action types shared by every humanoid action set
		internal const string BaseIdleAction = "act_inventory_idle";
		internal const string BaseWalkAction = "act_walk_forward_unarmed";
		internal const string BaseRunAction = "act_run_forward_unarmed";
		internal const string HumanActionSet = "as_human_warrior";
		// Fakes farther than this from the camera tick their clip loopers at a reduced rate
		internal const float FarCameraDistance = 100f;
		/// <summary>Walk-direction change threshold (rad): re-normalizing the re-advanced delta
		/// wobbles by ulps even on a straight walk, so an exact compare never settled.</summary>
		private const float DirectionChangeEpsilon = 0.001f;
		// Neutral adult body type used by TaleWorlds' CharacterSpawner
		internal const string DefaultBodyPropertiesString = "<BodyProperties version=\"4\" age=\"23.16\" weight=\"0.3333\" build=\"0\" key=\"00000C07000000010011111211151111000701000010000000111011000101000000500202111110000000000000000000000000000000000000000000A00000\" />";
		// Budget for the Lod0 (full-visuals) tier.
		internal const int MaxLod0Fakes = 64;
		// Perf cap for crowds: at most 2 sheathed weapon/ammo meshes per fake (invisible beyond that).
		internal const int DefaultMaxSheathed = 2;

		internal static readonly List<FakeAgent> _activeAgents = new List<FakeAgent>();
		internal static int _lod0Count;
		internal bool _lod0SlotReleased;
		/// <summary>The Lod0 on-foot idle, action of the hardcoded set - created once.</summary>
		private static readonly ActionIndexCache Lod0IdleAction = ActionIndexCache.Create(BaseIdleAction);

		/// <summary>Frees this fake's Lod0 budget slot. Idempotent; no-op for other tiers.
		/// <see cref="FakeAgentVisuals"/> resets the flag when it takes a new slot.</summary>
		private void ReleaseLod0Count()
		{
			if (_tier == FakeAgentTier.Lod0FullVisuals && !_lod0SlotReleased && _lod0Count > 0)
			{
				_lod0Count--;
				_lod0SlotReleased = true;
			}
		}


#if !SERVER
		/// <summary>The fake's scene (the impostor batcher creates its entities there).</summary>
		internal Scene Scene => _scene;
#endif

		/// <summary>The three default clips (idle / walk / run) a skeleton or a rider can play.</summary>
		public readonly struct DefaultClips
		{
			public DefaultClips(string idle, string walk, string run) { Idle = idle; Walk = walk; Run = run; }
			public string Idle { get; }
			public string Walk { get; }
			public string Run { get; }
			/// <summary>Move clip by pace; falls back down to the idle.</summary>
			public string Gait(bool fast) => fast ? (Run ?? Walk ?? Idle) : (Walk ?? Idle);
		}


		/// <summary>Creates a fake agent from a character definition.</summary>
		/// <param name="cultureId">Pass a culture to use its colors/sigil.</param>
		/// <param name="useFullAgentVisuals">Use the full native visuals (facial animations...). Costly so only use when necessary.</param>
		/// <param name="weaponsDrawn">Wield weapons in hand instead of carrying them sheathed.</param>
		/// <param name="equipmentSeed">Deterministic pick among the character's equipment rosters.</param>
		/// <param name="bodyPropertiesCode">Body properties for the full-visuals path (default face when null).</param>
		/// <param name="clothColor1">Cloth color overrides (culture colors used when null).</param>
		/// <param name="clothColor2">Cloth color overrides (culture colors used when null).</param>
		/// <param name="register">Register in the global registry ticked by <see cref="TickAll"/>. Pass false
		/// when the owner ticks the fake manually (e.g. menu previews) and must not be removed by <see cref="DespawnAll"/>.</param>
		/// <param name="mountFrame">When set, the mount spawns at this frame BESIDE the rider instead of carrying it
		/// (native inventory-preview convention: standing character + horse next to it). The rider stays on foot; only seated fakes move as a mounted pair.</param>
		/// <param name="lodBiasOverride">When >= 0, replaces the per-mesh-type LOD biases (which force degraded LODs for crowds).</param>
		/// <param name="maxSheathedItems">Perf cap on sheathed weapon/ammo meshes.</param>
		/// <param name="allowBatching">When false, the fake never merges into an impostor batch and
		/// keeps its own billboarded quad (A/B lines that must show per-fake billboard variants).</param>
		public FakeAgent(Scene scene, MatrixFrame frame, AllianceData.CharacterDefinition character, string cultureId = null, string name = null, bool useFullAgentVisuals = true, bool weaponsDrawn = false, int equipmentSeed = 0, string bodyPropertiesCode = null, uint? clothColor1 = null, uint? clothColor2 = null, bool register = true, bool swapColors = false, MatrixFrame? mountFrame = null, int lodBiasOverride = -1, int maxSheathedItems = DefaultMaxSheathed, FakeAgentTier? tier = null, bool autoTier = false, bool allowBatching = true)
		{
			Name = name ?? $"Fake {character?.Id ?? "human"}";
			_frame = frame;
			_scene = scene;
			_registered = register;
			_allowBatching = allowBatching;
			_mountFrame = mountFrame;
			_lodBiasOverride = lodBiasOverride;
			_maxSheathed = maxSheathedItems;
			// A forced tier wins over the useFullAgentVisuals convenience flag.
			_tier = tier ?? (useFullAgentVisuals ? FakeAgentTier.Lod0FullVisuals : FakeAgentTier.Lod1SimpleSkeleton);
			// Auto LOD is opt-in so explicit choices (cinematics, UI previews, benchmarks) stay fixed.
			AutoTier = autoTier;

			if (character == null)
			{
				Log($"{this}: no character definition - skipped.", LogLevel.Error);
				return;
			}

			// Shared data: skin/skeleton, monster (speeds, action set), body scale, culture colors.
			string raceId = character.RaceId;
			AllianceData.SkinDefinition skin = AllianceData.Instance.GetSkin(raceId, character.IsFemale) ?? AllianceData.Instance.GetSkin(raceId, false);
			if (string.IsNullOrEmpty(skin?.Skeleton))
			{
				Log($"{this}: no skins.xml entry with a skeleton for race '{raceId}' - skipped.", LogLevel.Error);
				return;
			}
			AllianceData.MonsterDefinition monster = AllianceData.Instance.GetMonster(raceId);
			if (monster == null)
			{
				Log($"{this}: monster '{raceId}' not found in monsters.xml - skipped.", LogLevel.Error);
				return;
			}
			_walkSpeed = monster.WalkingSpeed > 0.01f ? monster.WalkingSpeed : DefaultWalkSpeed;
			if (monster.WalkingSpeed <= 0.01f)
			{
				Log($"{this}: monster '{monster.Id}' has no walking_speed_limit - default {DefaultWalkSpeed} m/s used.", LogLevel.Warning);
			}
			_runSpeed = _walkSpeed * 2f;
			_bodyActionSetId = monster.ActionSetId;
			_bodyClips = FakeAgentHelper.ResolveBodyClips(monster.ActionSetId);
			_bodyScale = skin.MinScale > 0f ? skin.MinScale : 1f;
			// Kept for runtime tier rebuilds (dynamic LOD).
			_character = character;
			_equipmentSeed = equipmentSeed;
			_skin = skin;
			_monster = monster;
			_bodyPropertiesCode = bodyPropertiesCode;

			uint color1 = uint.MaxValue;
			uint color2 = uint.MaxValue;
			_cultureId = string.IsNullOrEmpty(cultureId) ? character.CultureId : cultureId;
			if (cultureId != null && Factions.Instance.AvailableCultures.TryGetValue(cultureId, out BasicCultureObject culture))
			{
				color1 = swapColors ? culture.Color : culture.Color2;
				color2 = swapColors ? culture.Color2 : culture.Color;
			}

			_color1 = color1;
			_color2 = color2;
			_weaponsDrawn = weaponsDrawn;
			_swapColors = swapColors;

			FakeAgentVisuals.GenerateVisualsForTier(this, character, equipmentSeed, skin, monster, bodyPropertiesCode, color1, color2, weaponsDrawn, swapColors);

			PlayAgentIdle();
			if (_registered) _activeAgents.Add(this);
		}


		/// <summary>Ticks this fake without the global registry - for owners that created it with
		/// register: false (e.g. menu previews driven by their own frame loop).</summary>
		public void TickOnce(float dt, Vec3? cameraOrigin = null) => Tick(dt, cameraOrigin);

		/// <summary>Switches this fake to another visual tier in place (dynamic LOD): rebuilds
		/// the visuals while keeping the logical state (world frame, visibility, movement).
		/// Lod0 may still degrade to Lod1 (no Game / budget) - <see cref="Tier"/> reports the
		/// effective tier afterwards.</summary>
		// Tier switch cost accounting (perf diagnostics, read by the benchmark line).
		private static readonly System.Diagnostics.Stopwatch _tierSwitchWatch = new System.Diagnostics.Stopwatch();
		private static double _promoteMsAccum;
		private static double _demoteMsAccum;
		private static int _promoteCount;
		private static int _demoteCount;
		private static double _promoteDestroyMs, _promoteGenerateMs, _promoteClipsMs;
		private static double _demoteDestroyMs, _demoteGenerateMs, _demoteClipsMs;

		/// <summary>Average promotion (Lod2->Lod1) cost in ms over the last reporting window.</summary>
		public static double AvgPromoteMs => _promoteCount > 0 ? _promoteMsAccum / _promoteCount : 0;
		/// <summary>Average demotion (Lod1->Lod2) cost in ms over the last reporting window.</summary>
		public static double AvgDemoteMs => _demoteCount > 0 ? _demoteMsAccum / _demoteCount : 0;
		public static int PromoteCount => _promoteCount;
		public static int DemoteCount => _demoteCount;

		/// <summary>Average SetTier phase breakdown per direction: [destroy/generate/clips] ms,
		/// to locate what a tier switch actually spends its milliseconds on.</summary>
		public static string GetTierSwitchBreakdown()
		{
			double p = _promoteCount > 0 ? _promoteCount : 1;
			double d = _demoteCount > 0 ? _demoteCount : 1;
			return $"p[{_promoteDestroyMs / p:0.00}/{_promoteGenerateMs / p:0.00}/{_promoteClipsMs / p:0.00}] d[{_demoteDestroyMs / d:0.00}/{_demoteGenerateMs / d:0.00}/{_demoteClipsMs / d:0.00}]";
		}

		/// <summary>Clears the switch accounting (called by the benchmark's perf window).</summary>
		public static void ResetTierSwitchStats()
		{
			_promoteMsAccum = 0;
			_demoteMsAccum = 0;
			_promoteCount = 0;
			_demoteCount = 0;
			_promoteDestroyMs = 0;
			_promoteGenerateMs = 0;
			_promoteClipsMs = 0;
			_demoteDestroyMs = 0;
			_demoteGenerateMs = 0;
			_demoteClipsMs = 0;
		}

		public static string GetLod1PoolDiagnostics() => FakeAgentVisuals.GetLod1PoolDiagnostics();
		public static void ResetLod1PoolDiagnostics() => FakeAgentVisuals.ResetLod1PoolDiagnostics();
		public static string GetLod1CreateBreakdown()
		{
			double c = FakeAgentVisuals.Lod1CreateCount > 0 ? FakeAgentVisuals.Lod1CreateCount : 1;
			return $"create[skeleton {FakeAgentVisuals.Lod1EntityMs / c:0.00} + dress {FakeAgentVisuals.Lod1DressMs / c:0.00} ms]";
		}
		public static void ResetLod1CreateBreakdown() => FakeAgentVisuals.ResetLod1CreateStats();

		public void SetTier(FakeAgentTier tier)
		{
			if (tier == _tier || _character == null) return;
			bool promote = tier == FakeAgentTier.Lod1SimpleSkeleton;
			_tierSwitchWatch.Restart();
			// Release per-tier registrations while the old entities are still valid.
			FakeAgentImpostor.UnregisterImpostor(this);
			FakeAgentImpostor.LeaveBatch(this);
			if (_tier == FakeAgentTier.Lod0FullVisuals) ReleaseLod0Count();
			DestroyVisuals();
			double destroyMs = _tierSwitchWatch.Elapsed.TotalMilliseconds;
			_tierSwitchWatch.Restart();
			_tier = tier;
			try
			{
				FakeAgentVisuals.GenerateVisualsForTier(this, _character, _equipmentSeed, _skin, _monster, _bodyPropertiesCode, _color1, _color2, _weaponsDrawn, _swapColors);
			}
			catch (Exception ex)
			{
				// Never leave a fake at a tier it has no visuals for (the Lod0 budget would
				// also account it without an entity): degrade to Lod1 instead.
				Log($"{this}: tier switch to {tier} failed ({ex.Message}) - degrading to Lod1.", LogLevel.Error);
				_body = null;
				_mountEntity = null;
				_tier = FakeAgentTier.Lod1SimpleSkeleton;
				try
				{
					FakeAgentVisuals.GenerateVisualsForTier(this, _character, _equipmentSeed, _skin, _monster, _bodyPropertiesCode, _color1, _color2, _weaponsDrawn, _swapColors);
				}
				catch (Exception ex2)
				{
					Log($"{this}: Lod1 fallback after a failed tier switch also failed ({ex2.Message}) - fake left without visuals.", LogLevel.Error);
					_body = null;
					_mountEntity = null;
				}
			}
			double generateMs = _tierSwitchWatch.Elapsed.TotalMilliseconds;
			_tierSwitchWatch.Restart();
			PlayAgentIdle();
			if (_moveDestination.HasValue) PlayMoveClips(_moveSpeed);
			double clipsMs = _tierSwitchWatch.Elapsed.TotalMilliseconds;
			// Lod2 applies visibility when its texture arrives (and batches static quads); the
			// other tiers follow the logical visibility request immediately.
			if (_tier != FakeAgentTier.Lod2Impostor)
			{
				_body?.SetVisibilityExcludeParents(_visible);
				_mountEntity?.SetVisibilityExcludeParents(_visible);
			}
			if (promote)
			{
				_promoteMsAccum += destroyMs + generateMs + clipsMs;
				_promoteDestroyMs += destroyMs;
				_promoteGenerateMs += generateMs;
				_promoteClipsMs += clipsMs;
				_promoteCount++;
			}
			else
			{
				_demoteMsAccum += destroyMs + generateMs + clipsMs;
				_demoteDestroyMs += destroyMs;
				_demoteGenerateMs += generateMs;
				_demoteClipsMs += clipsMs;
				_demoteCount++;
			}
		}

		/// <summary>Removes the visual entities before a tier rebuild. Mirrors Despawn's
		/// hierarchy rule: a seated rider is a child of the mount entity. Pooled Lod1 visuals
		/// go back to the pool instead of being destroyed.</summary>
		private void DestroyVisuals()
		{
			if (_pooledVisualsKey != null)
			{
				FakeAgentVisuals.ReturnPooledLod1(this);
				_pooledVisualsKey = null;
				_body = null;
				_mountEntity = null;
				return;
			}
			// Lod2 impostor bodies are fake-specific (pose meshes baked for this key): park IN
			// PLACE with every mesh component masked off (draws nothing) - the native render
			// registration is never broken and the next demotion re-shows the body.
			if (_tier == FakeAgentTier.Lod2Impostor && _body != null && _body.WeakEntity.IsValid && ImpostorTextureKey != null)
			{
				_parkedImpostorBody = _body;
				for (int i = 0; i < _body.MultiMeshComponentCount; i++)
					_body.GetMetaMesh(i)?.SetVisibilityMask(0);
				_impostorArgsView = -1;
				_impostorArgsPose = -1;
				// The re-shown body's rotation is meaningless until the pivot re-aims it.
				_impostorYawValid = false;
				_body = null;
				_batched = false;
				return;
			}
			bool bodyAlive = _body != null && _body.WeakEntity.IsValid;
			bool mountAlive = _mountEntity != null && _mountEntity.WeakEntity.IsValid;
			try
			{
				if (bodyAlive && (!_seatedOnMount || !mountAlive)) _body.Remove(0);
			}
			catch (Exception ex) { Log($"{this}: removing body visuals failed ({ex.Message}).", LogLevel.Debug); }
			try
			{
				if (mountAlive) _mountEntity.Remove(0);
			}
			catch (Exception ex) { Log($"{this}: removing mount visuals failed ({ex.Message}).", LogLevel.Debug); }
			_body = null;
			_mountEntity = null;
			_seatedOnMount = false;
			_riderLoop = default;
			_mountLoop = default;
			_batched = false;
			_impostorTextured = true;
			_impostorScale = 1f;
			_impostorMaterial = null;
			_impostorBaseWidth = 0f;
			_impostorArgsView = -1;
			_impostorArgsPose = -1;
			_impostorBodyYaw = 999f;
			_impostorYawValid = false;
			_pooledVisualsKey = null;
			ImpostorTextureKey = null;
		}

		public void PlayClip(string clipName, float speed = 1f, bool loop = false, float maxStartOffset = MaxClipOffset)
		{
			FakeAgentHelper.PlayClipOn(_body?.Skeleton, ref _riderLoop, clipName, speed, loop, "", maxStartOffset);
		}

		public void PlayMountClip(string clipName, float speed = 1f, bool loop = false, float maxStartOffset = MaxClipOffset)
		{
			FakeAgentHelper.PlayClipOn(_mountEntity?.Skeleton, ref _mountLoop, clipName, speed, loop, "mount ", maxStartOffset);
		}

		private void PlayAgentIdle()
		{
#if !SERVER
			// Lod0 skeletons are bound to the hardcoded action set (0): play the ACTION through
			// the bound set instead of a raw clip. A raw clip plays ONCE; when it ends the native
			// agent anim system asserts ("animation_clip_") because it has no clip to continue
			// to. The action channel loops natively (validated over several preview runs).
			// Seated fakes fall through to the raw rider idle clip below: the mount idles are
			// clips, not actions of the hardcoded set. No seated Lod0 fake exists today
			// (cinematic mounted fakes are Lod1); revisit if one appears.
			if (_tier == FakeAgentTier.Lod0FullVisuals && !_seatedOnMount)
			{
				try
				{
					_body?.Skeleton?.SetAgentActionChannel(0, Lod0IdleAction);
					return;
				}
				catch (Exception ex)
				{
					Log($"{this}: action-channel idle failed ({ex.Message}) - falling back to raw clip.", LogLevel.Warning);
				}
			}
#endif
			string clip = _seatedOnMount ? (_mountedClips?.Rider.Idle) : (_bodyClips?.Idle);
			if (!string.IsNullOrEmpty(clip)) PlayClip(clip, loop: true);
		}

		public void PlayIdle()
		{
			PlayAgentIdle();
			if (_seatedOnMount) PlayMountIdle();
		}

		private void PlayMountIdle()
		{
			if (!string.IsNullOrEmpty(_mountedClips?.Mount.Idle)) PlayMountClip(_mountedClips.Value.Mount.Idle, loop: true);
		}

		public void MoveTo(MatrixFrame destination, bool run = false, string moveClip = null, float? speedOverride = null, string mountMoveClip = null, bool followGround = false)
		{
			// A moving impostor leaves its batch and updates its own quad; it rejoins on
			// arrival (see Tick's arrival branch).
			FakeAgentImpostor.LeaveBatch(this);
			if (followGround && TryGetGroundHeight(destination.origin, out float groundHeight))
				destination.origin.z = groundHeight;
			_moveDestination = destination.origin;
			_moveSpeed = speedOverride ?? (run ? _runSpeed : _walkSpeed);
			_followGround = followGround;
			_groundSampleDistance = GroundSampleInterval; // sample on the first step
			PlayMoveClips(_moveSpeed, moveClip, mountMoveClip);
		}

		/// <summary>Samples the mission terrain at an XZ position. Terrain sampling can throw on
		/// scenes without generated terrain data, so failures are swallowed (logged once) and
		/// the caller keeps its current height rather than losing the frame.</summary>
		private bool TryGetGroundHeight(Vec3 position, out float height)
		{
			height = 0f;
			Scene scene = _body?.Scene ?? _scene;
			if (scene == null || !scene.HasTerrainHeightmap) return false;
			try
			{
				scene.GetTerrainHeightAndNormal(position.AsVec2, out height, out _);
				return true;
			}
			catch (Exception ex)
			{
				if (!_groundSampleFailureLogged && !_groundSampleFailureLoggedOnce)
				{
					_groundSampleFailureLogged = true;
					_groundSampleFailureLoggedOnce = true;
					Log($"{this}: terrain height sampling failed ({ex.Message}) - ground following falls back to the current height.", LogLevel.Warning);
				}
				return false;
			}
		}

		/// <summary>Starts the locomotion clip pair matching the current tier. Extracted from
		/// <see cref="MoveTo"/> so a dynamic tier switch can restart the movement animation
		/// without touching the destination.</summary>
		private void PlayMoveClips(float speed, string moveClip = null, string mountMoveClip = null)
		{
			bool hasMove = false;
			bool fast = speed > _walkSpeed * 1.25f;

			if (_seatedOnMount && _mountedClips.HasValue)
			{
				// Mounted: mount and rider play their own idle/walk/run, paired by action type
				// (act_warg_forward_walk -> warg clip on the creature, rider clip on the rider).
				DefaultClips mount = _mountedClips.Value.Mount;
				DefaultClips rider = _mountedClips.Value.Rider;
				string riderGait = rider.Gait(fast);
				if (!string.IsNullOrEmpty(riderGait)) { PlayClip(riderGait, loop: true, maxStartOffset: MaxMoveClipOffset); hasMove = true; }
				else if (!string.IsNullOrEmpty(moveClip) && AllianceData.Instance.ClipExists(moveClip)) { PlayClip(moveClip, loop: true, maxStartOffset: MaxMoveClipOffset); hasMove = true; }
				else { string gait = (_bodyClips ?? FakeAgentHelper.ResolveBodyClips(HumanActionSet)).Gait(fast); if (!string.IsNullOrEmpty(gait)) { PlayClip(gait, loop: true, maxStartOffset: MaxMoveClipOffset); hasMove = true; } }

				string mountGait = !string.IsNullOrEmpty(mountMoveClip) ? mountMoveClip : mount.Gait(fast);
				if (!string.IsNullOrEmpty(mountGait)) { PlayMountClip(mountGait, loop: true, maxStartOffset: MaxMoveClipOffset); hasMove = true; }
			}
			else
			{
				DefaultClips clips = _bodyClips ?? FakeAgentHelper.ResolveBodyClips(HumanActionSet);
				string gait = !string.IsNullOrEmpty(moveClip) && AllianceData.Instance.ClipExists(moveClip) ? moveClip : clips.Gait(fast);
				if (!string.IsNullOrEmpty(gait)) { PlayClip(gait, loop: true, maxStartOffset: MaxMoveClipOffset); hasMove = true; }
			}

			_movingWithClip = hasMove;
		}

		public void Teleport(MatrixFrame frame)
		{
			_moveDestination = null;
			_frame = frame;
			_headingCacheDirty = true;
			Root?.SetGlobalFrame(_seatedOnMount ? frame : FakeAgentHelper.ScaleFrame(frame, FrameScale));
			// Instant reposition: re-merge at the new spot (the batch rebuilds under budget).
			if (_batched)
			{
				FakeAgentImpostor.LeaveBatch(this);
				FakeAgentImpostor.TryBatchJoin(this);
			}
		}

		// Requires the full-visuals path; simple-skeleton fakes cannot play facial
		public void SetFacialAnimation(string animationName, bool loop)
		{
			if (string.IsNullOrEmpty(animationName))
			{
				Log($"{this}: facial animation skipped - no animation name.", LogLevel.Warning);
				return;
			}
#if !SERVER
			if (_tier == FakeAgentTier.Lod0FullVisuals)
			{
				try
				{
					_body?.Skeleton?.SetFacialAnimation(Agent.FacialAnimChannel.Mid, animationName, false, loop);
				}
				catch (Exception ex)
				{
					Log($"{this}: facial animation '{animationName}' failed ({ex.Message}).", LogLevel.Error);
				}
				return;
			}
#endif
			Log($"{this}: facial animation '{animationName}' skipped - facial animations require the full-visuals path (AgentVisuals).", LogLevel.Warning);
		}

		public void SetVisible(bool visible)
		{
			// A Lod2 impostor quad stays hidden until its texture is applied - SetVisible only
			// records the request (OnImpostorTextureReady applies it once textured). Batched
			// impostors leave their batch when hidden and rejoin when shown again.
			_visible = visible;
			if (_tier == FakeAgentTier.Lod2Impostor)
			{
				if (!visible) FakeAgentImpostor.LeaveBatch(this);
				bool entityVisible = visible && !_batched && _impostorTextured;
				if (entityVisible) _hiddenByBatch = false;
				_body?.SetVisibilityExcludeParents(entityVisible);
				if (visible) FakeAgentImpostor.TryBatchJoin(this);
				return;
			}
			_body?.SetVisibilityExcludeParents(visible);
			_mountEntity?.SetVisibilityExcludeParents(visible);
		}

		private void Tick(float dt, Vec3? cameraOrigin = null)
		{
			// Batched impostors are display-only (the batch mesh draws them) - skip the whole
			// per-fake tick: the batcher prunes dead members itself and OnBatchLost restores
			// normal ticking. At 10k impostors this removes ~10k validity native calls/frame.
			if (_batched) return;
			// Remove fakes whose entities have been destroyed (scene removed, or the fake was despawned).
			if (_body != null && !_body.WeakEntity.IsValid)
			{
				ReleaseLod0Count();
				FakeAgentImpostor.UnregisterImpostor(this);
				FakeAgentImpostor.LeaveBatch(this);
				_activeAgents.Remove(this);
				return;
			}
			if (_mountEntity != null && !_mountEntity.WeakEntity.IsValid)
			{
				ReleaseLod0Count();
				FakeAgentImpostor.UnregisterImpostor(this);
				FakeAgentImpostor.LeaveBatch(this);
				_activeAgents.Remove(this);
				return;
			}
			bool nearCamera = !cameraOrigin.HasValue || (cameraOrigin.Value - _frame.origin).LengthSquared < FarCameraDistance * FarCameraDistance;
			_tickCounter++;
			// Far fakes tick their clip loopers at a third rate; they receive the skipped dt
			// in one lump so the loop restarts keep their real cadence.
			if (nearCamera || (_tickCounter % 3 == 0))
			{
				float clipDt = nearCamera ? dt : dt * 3f;
				_riderLoop.Tick(_body?.Skeleton, clipDt);
				_mountLoop.Tick(_mountEntity?.Skeleton, clipDt);
			}

			bool moved = false;
			if (_moveDestination.HasValue)
			{
				Vec3 delta = _moveDestination.Value - _frame.origin;
				delta.z = 0f;
				float distance = delta.Length;
				float step = _moveSpeed * dt;
				bool arrived = distance <= step || distance < 0.05f;
				if (arrived)
				{
					_frame.origin = _moveDestination.Value;
					_moveDestination = null;
					_groundSampleDistance = 0f;
					if (_movingWithClip)
					{
						_movingWithClip = false;
						PlayAgentIdle();
					}
					if (_mountEntity != null) PlayMountIdle();
					// Movement done: re-merge into the impostor batch (static again).
					FakeAgentImpostor.TryBatchJoin(this);
				}
				else
				{
					Vec3 direction = delta / distance;
					_frame.origin += direction * step;
					// Follow the terrain under the new position. MoveTo snapped the final
					// destination, but the path between start and destination can climb a
					// hill - sampling only at the destination left every in-between step at
					// the old height (the "trolls floating" report). Distance-spaced sampling
					// keeps thousands of simultaneous marchers cheap.
					if (_followGround)
					{
						_groundSampleDistance += step;
						if (_groundSampleDistance >= GroundSampleInterval)
						{
							_groundSampleDistance = 0f;
							if (TryGetGroundHeight(_frame.origin, out float groundHeight))
								_frame.origin.z = groundHeight;
						}
					}
					// A straight walk keeps its direction constant: rebuild the heading rotation
					// (and the cached yaw) only when it actually changes.
					if (Math.Abs(direction.x - _lastMoveDirectionX) > DirectionChangeEpsilon
						|| Math.Abs(direction.y - _lastMoveDirectionY) > DirectionChangeEpsilon)
					{
						_lastMoveDirectionX = direction.x;
						_lastMoveDirectionY = direction.y;
						_frame.rotation = Mat3.Identity;
						_frame.rotation.ApplyEulerAngles(new Vec3(0f, 0f, direction.AsVec2.RotationInRadians));
						_headingCacheDirty = true;
					}
				}
				moved = true;
			}

			// Idle fakes keep a constant frame - only touching the transform when it changes
			// removes a native call per idle fake per frame. LOD2 impostors are the exception:
			// in pivot mode their quad is camera-FACING, so the body yaw tracks the camera (a
			// pivot is a free entity rotation); in the A/B OFF mode they stay heading-locked.
#if !SERVER
			bool cameraFacingImpostor = _tier == FakeAgentTier.Lod2Impostor && !_batched
				&& !_seatedOnMount && cameraOrigin.HasValue;
			if (cameraFacingImpostor)
			{
				Vec3 toCamera = cameraOrigin.Value - _frame.origin;
				toCamera.z = 0f;
				if (toCamera.LengthSquared > 0.0001f)
				{
					float cameraYaw = (float)Math.Atan2(-toCamera.x, toCamera.y);
					float yawDelta = cameraYaw - _impostorBodyYaw;
					yawDelta -= (float)Math.Round(yawDelta / (2 * Math.PI)) * 2f * (float)Math.PI;
					// Re-aim immediately when the yaw validity is lost (parking, LOD swaps):
					// a stale yaw left re-shown quads edge-on (invisible).
					if (moved || !_impostorYawValid || Math.Abs(yawDelta) > 0.15f)
					{
						MatrixFrame impostorFrame = _frame;
						impostorFrame.rotation = Mat3.Identity;
						impostorFrame.rotation.ApplyEulerAngles(new Vec3(0f, 0f, cameraYaw));
						impostorFrame.rotation = impostorFrame.rotation * FrameScale;
						_pivotWatch.Restart();
						Root?.SetGlobalFrame(impostorFrame, false);
						PivotTotalMs += _pivotWatch.Elapsed.TotalMilliseconds;
						_impostorBodyYaw = cameraYaw;
						_impostorYawValid = true;
					}
				}
			}
			else if (moved) Root?.SetGlobalFrame(_seatedOnMount ? _frame : FakeAgentHelper.ScaleFrame(_frame, FrameScale), false);
#else
			if (moved) Root?.SetGlobalFrame(_seatedOnMount ? _frame : FakeAgentHelper.ScaleFrame(_frame, FrameScale), false);
#endif

#if !SERVER
			// Multi-view impostor: pick the captured side (front/right/back/left) matching this
			// fake's heading as seen from the camera, and rebuild the quad when it changes (the
			// quad yaw snaps 90 deg to the chosen side; the geometry stays aligned with the fake).
			if (_tier == FakeAgentTier.Lod2Impostor && !_batched && cameraOrigin.HasValue && (nearCamera || _tickCounter % 3 == 0))
				FakeAgentImpostor.RefreshImpostorView(this, cameraOrigin.Value);
#endif
		}

		/// <summary>Ticks every registered fake agent: the only simulation host, called from
		/// the cinematic playback loop (ordinary missions and the benchmark drive their fakes
		/// themselves). <paramref name="cameraOrigin"/> lets far-away fakes tick their clip
		/// loopers at quarter rate.</summary>
		public static void TickAll(float dt, Vec3? cameraOrigin = null, Vec3? cameraForward = null)
		{
#if !SERVER
			// Publish the camera for the impostor batcher: batched fakes early-return in Tick,
			// so without this their merged mesh never re-aims when the camera moves (individual
			// impostors read the camera passed into Tick). Hosts ticking fakes manually (the
			// benchmark) must set FakeImpostorBatch.LastTickCameraOrigin themselves.
			if (cameraOrigin.HasValue) FakeImpostorBatch.LastTickCameraOrigin = cameraOrigin;
#endif
			_tickWatch.Restart();
			int fakes = _activeAgents.Count;
			for (int i = _activeAgents.Count - 1; i >= 0; i--)
			{
				_activeAgents[i]?.Tick(dt, cameraOrigin);
			}
			// Camera-distance tier selection (bounded, throttled). Fakes managed by their owner
			// (benchmarks, cinematics) pass their own list instead.
			FakeAgentTierManager.UpdateTiers(dt, cameraOrigin, null, cameraForward);
			// Rolling perf report (helps spot simulation cost regressions with big crowds)
			_tickAccumulatedMs += _tickWatch.Elapsed.TotalMilliseconds;
			_tickFrames++;
			_tickFakeSamples += fakes;
			if (_tickFrames >= 300)
			{
				Log($"[FakeAgent] tick perf: {_tickFakeSamples / (float)_tickFrames:0} fakes/frame, {_tickAccumulatedMs / _tickFrames:0.00} ms/frame average over the last {_tickFrames} frames.", LogLevel.Debug);
				_tickAccumulatedMs = 0;
				_tickFrames = 0;
				_tickFakeSamples = 0;
			}
		}

		private static readonly System.Diagnostics.Stopwatch _tickWatch = new System.Diagnostics.Stopwatch();
		private static double _tickAccumulatedMs;
		private static int _tickFrames;
		private static int _tickFakeSamples;

		public void Despawn()
		{
			// When seated, the mount is the hierarchy root - removing it takes the rider with it.
			// Unseated (preview mounts standing beside) the two entities are separate siblings.
			// Only remove valid entities. Pooled Lod1 visuals go back to the pool instead.
			FakeAgentImpostor.UnregisterImpostor(this);
			FakeAgentImpostor.LeaveBatch(this);
			if (_parkedImpostorBody != null && _parkedImpostorBody.WeakEntity.IsValid) _parkedImpostorBody.Remove(0);
			_parkedImpostorBody = null;
			if (_pooledVisualsKey != null)
			{
				FakeAgentVisuals.ReturnPooledLod1(this);
			}
			else
			{
				bool bodyAlive = _body != null && _body.WeakEntity.IsValid;
				bool mountAlive = _mountEntity != null && _mountEntity.WeakEntity.IsValid;
				if (bodyAlive && (!_seatedOnMount || !mountAlive)) _body.Remove(0);
				if (mountAlive) _mountEntity.Remove(0);
			}
			// Idempotent now: released even when both entities died externally (the owner of an
			// unticked fake would otherwise leak the slot forever).
			ReleaseLod0Count();
			_body = null;
			_mountEntity = null;
			_pooledVisualsKey = null;
			_moveDestination = null;
			if (_registered) _activeAgents.Remove(this);
		}

		/// <summary>Removes every fake of the given scene (all scenes when null). The registered
		/// fakes are swept too: their visuals are released, their entity references cleared and
		/// they are unregistered - otherwise TickAll would keep ticking destroyed entities.</summary>
		public static void DespawnAll(Scene scene = null)
		{
#if !SERVER
			FakeAgentVisuals.ClearCraftedWeaponCache();
			FakeAgentVisuals.ClearLod1Pool();
			// Mission teardown: batch entities must go while the scene is alive and the engine
			// releases runtime textures at scene transitions (see FakeImpostorCache.OnMissionEnded).
			FakeImpostorCache.OnMissionEnded();
#endif
			for (int i = _activeAgents.Count - 1; i >= 0; i--)
			{
				FakeAgent fake = _activeAgents[i];
				if (fake == null || (scene != null && fake._scene != scene)) continue;
				fake.ReleaseLod0Count();
				FakeAgentImpostor.UnregisterImpostor(fake);
				FakeAgentImpostor.LeaveBatch(fake);
				fake._body = null;
				fake._mountEntity = null;
				fake._moveDestination = null;
				_activeAgents.RemoveAt(i);
			}
			if (scene != null) FakeAgentVisuals.RemoveSceneRoot(scene);
			else FakeAgentVisuals.RemoveAllRoots();
		}

		public struct ClipLooper
		{
			private string _clipName;
			private float _speed;
			private float _period;
			private float _elapsed;

			public void Set(string clipName, float speed, bool loop, float startProgress = 0f)
			{
				_clipName = loop ? clipName : null;
				_speed = speed > 0f ? speed : 1f;
				_period = AllianceData.Instance.GetClipDuration(clipName) / _speed;
				_elapsed = _period * startProgress;
			}

			public void Tick(Skeleton skeleton, float dt)
			{
				if (_clipName == null || _period <= 0f || skeleton == null) return;
				_elapsed += dt;
				if (_elapsed < _period) return;
				skeleton.SetAnimationAtChannel(_clipName, 0, _speed, -1);
				_elapsed %= _period;
			}
		}
	}
}
