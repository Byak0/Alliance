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
	/// <summary>A "fake" agent is a GameEntity dressed as a character, which can move and play raw animation clips (cinematics, previews, revive system...).</summary>
	public class FakeAgent
	{
		/// <summary>Visual fidelity levels of a <see cref="FakeAgent"/>, from richest (Lod0) to cheapest (Lod2).</summary>
		public enum FakeAgentTier
		{
			/// <summary>Native body generator with face morphs, hair and native gear dressing (client only, requires FaceGen; most expensive).</summary>
			Lod0FullVisuals,

			/// <summary>Raw skeleton with body/clothing meshes and rigid weapons on hand bones; cheap and unlimited.</summary>
			Lod1SimpleSkeleton,

			/// <summary>Textured billboard plane standing in for the whole agent; for distant agents and large crowds.</summary>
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
		internal const float FarGroundSampleInterval = 1.5f;
		/// <summary>Max ground-Z correction per second (m/s).</summary>
		internal const float GroundZSmoothRate = 3f;
		internal const float SettleTimeoutSeconds = 2f;
		private bool _forceTransformApply;
		internal bool _groundSampleFailureLogged;
		internal static bool _groundSampleFailureLoggedOnce;
		internal ClipLooper _riderLoop;
		internal ClipLooper _mountLoop;
		internal Skeleton _riderSkeletonCache;
		internal GameEntity _riderSkeletonSource;
		internal Skeleton _mountSkeletonCache;
		internal GameEntity _mountSkeletonSource;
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
#if !SERVER
		internal FakeImpostorBatch.Member _batchMember;
#endif
		internal bool _hiddenByBatch;
		internal bool _allowBatching = true;
		internal float _impostorQuadWidth;
		internal float _impostorQuadHeight;
		internal float _impostorBaseHeight;
		internal float _impostorScale = 1f;
		internal Material _impostorMaterial;
		internal float _impostorBaseWidth;
		/// <summary>Cached wrapper: GameEntity.GetMetaMesh constructs a new wrapper per call.</summary>
		internal MetaMesh _impostorMetaMesh;
		internal GameEntity _impostorMeshSource;
		/// <summary>Atlas tile args currently applied to the impostor mesh (-1 = none yet).</summary>
		internal int _impostorArgsView = -1;
		internal int _impostorArgsPose = -1;
		/// <summary>Camera yaw the impostor body was last rotated to (camera-facing pivot).</summary>
		internal float _impostorBodyYaw = 999f;
		internal bool _impostorYawValid;
		internal string _pooledVisualsKey;
		/// <summary>Own impostor body parked (masked off) while Lod1; re-shown at promotion.</summary>
		internal GameEntity _parkedImpostorBody;
		/// <summary>Pivot re-aim perf accounting, read/reset by the benchmark.</summary>
		private static readonly System.Diagnostics.Stopwatch _pivotWatch = new System.Diagnostics.Stopwatch();
		public static double PivotTotalMs { get; private set; }
		public static void ResetPivotTotal() => PivotTotalMs = 0;
		/// <summary>Walk cycle seconds and lockstep offset, cached at impostor generation.</summary>
		internal float _walkCycleSecondsCached = 1f;
		internal int _walkFrameOffsetCached;
		internal bool _headingCacheDirty = true;
		internal float _cachedHeadingYaw;
		internal Vec3 _moveDirection;
		internal float _moveRemainingDistance;
		internal float _farTransformAccum;
		internal bool _farFromCamera;
		internal float _groundZTarget;
		internal bool _groundZPending;
		internal bool _settlePending;
		internal double _settleDeadline;
		internal double _lastTierSwitchTime = double.NegativeInfinity;

		internal static double TimeSeconds() =>
			System.Diagnostics.Stopwatch.GetTimestamp() * (1.0 / System.Diagnostics.Stopwatch.Frequency);

		/// <summary>Movement heading in radians; same convention as FakeAgentHelper.ExtractYaw.</summary>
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
		/// <summary>Diagnostics: has a valid body but the engine renders it invisible.</summary>
		public bool IsVisuallyHidden => _body != null && _body.WeakEntity.IsValid && !_body.IsVisibleIncludeParents();
		/// <summary>Unbatched impostor whose texture has not arrived yet (quad stays hidden).</summary>
		public bool IsImpostorTexturePending => _tier == FakeAgentTier.Lod2Impostor && !_batched
			&& !_impostorTextured;
		/// <summary>Unbatched impostor whose quad the engine reports hidden.</summary>
		public bool IsImpostorHiddenWhileIndividual => _tier == FakeAgentTier.Lod2Impostor && !_batched
			&& _body != null && _body.WeakEntity.IsValid && !_body.IsVisibleIncludeParents();
		/// <summary>Visual entity lags the logical frame by a large margin (batched fakes excluded).</summary>
		public bool IsVisualPositionStale
		{
			get
			{
				if (_batched) return false;
				GameEntity root = Root;
				if (root == null || !root.WeakEntity.IsValid || _character == null) return false;
				return (root.GlobalPosition - _frame.origin).Length > 1.5f;
			}
		}
		public bool IsMoving => _moveDestination.HasValue;
		public bool IsBatched => _batched;
		/// <summary>Diagnostics: the logical visibility REQUEST (not the engine state).</summary>
		public bool IsVisibleFlag => _visible;
		public bool IsTexturedFlag => _impostorTextured;
		public bool IsSettlePending => _settlePending;
		public Vec3 Position => _frame.origin;
		public string Name { get; }
		public FakeAgentTier Tier => _tier;
		/// <summary>Entity carrying the world frame: the mount when seated, the body otherwise.</summary>
		public GameEntity Root => _seatedOnMount && _mountEntity != null ? _mountEntity : _body;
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

		internal const string BaseIdleAction = "act_inventory_idle";
		internal const string BaseWalkAction = "act_walk_forward_unarmed";
		internal const string BaseRunAction = "act_run_forward_unarmed";
		internal const string HumanActionSet = "as_human_warrior";
		internal const float FarCameraDistance = 100f;
		internal const float FarTransformDistance = 60f;
		internal const float FarTransformInterval = 0.05f;
		/// <summary>Below the atlas view's 22.5 deg quantization, so lagging pivots read the same tile.</summary>
		internal const float PivotYawThreshold = 0.3f;
		internal const float BatchLeaveDistance = 45f;
		/// <summary>Greater than <see cref="BatchLeaveDistance"/> so boundary fakes do not ping-pong.</summary>
		internal const float BatchJoinDistance = 60f;
		// Neutral adult body type used by TaleWorlds' CharacterSpawner
		internal const string DefaultBodyPropertiesString = "<BodyProperties version=\"4\" age=\"23.16\" weight=\"0.3333\" build=\"0\" key=\"00000C07000000010011111211151111000701000010000000111011000101000000500202111110000000000000000000000000000000000000000000A00000\" />";
		internal const int MaxLod0Fakes = 64;
		internal const int DefaultMaxSheathed = 2;

		internal static readonly List<FakeAgent> _activeAgents = new List<FakeAgent>();
		internal static int _lod0Count;
		/// <summary>Precise Lod1 count, enforced against the tier manager's apply-time budget.</summary>
		internal static int Lod1Population;
		internal bool _lod0SlotReleased;
		private bool _lod1PopulationCounted;
		private static readonly ActionIndexCache Lod0IdleAction = ActionIndexCache.Create(BaseIdleAction);

		private void ReleaseLod1Population()
		{
			if (!_lod1PopulationCounted) return;
			_lod1PopulationCounted = false;
			Lod1Population--;
		}

		private void ReleaseLod0Count()
		{
			if (_tier == FakeAgentTier.Lod0FullVisuals && !_lod0SlotReleased && _lod0Count > 0)
			{
				_lod0Count--;
				_lod0SlotReleased = true;
			}
		}

#if !SERVER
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
		/// <param name="register">False when the owner ticks the fake manually (e.g. menu previews).</param>
		/// <param name="mountFrame">When set, the mount spawns beside the rider instead of carrying it.</param>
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
			_tier = tier ?? (useFullAgentVisuals ? FakeAgentTier.Lod0FullVisuals : FakeAgentTier.Lod1SimpleSkeleton);
			AutoTier = autoTier;

			if (character == null)
			{
				Log($"{this}: no character definition - skipped.", LogLevel.Error);
				return;
			}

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
			// Constructor bypasses SetTier, so count the Lod1 slot here.
			if (_tier == FakeAgentTier.Lod1SimpleSkeleton)
			{
				Lod1Population++;
				_lod1PopulationCounted = true;
			}
			if (_registered) _activeAgents.Add(this);
		}

		/// <summary>Ticks this fake directly; for owners created with register: false.</summary>
		public void TickOnce(float dt, Vec3? cameraOrigin = null) => Tick(dt, cameraOrigin);

		/// <summary>Switches the visual tier in place, keeping logical state; Lod0 may degrade to Lod1.</summary>
		// Tier switch cost accounting (perf diagnostics, read by the benchmark line).
		private static readonly System.Diagnostics.Stopwatch _tierSwitchWatch = new System.Diagnostics.Stopwatch();
		private static double _promoteMsAccum;
		private static double _demoteMsAccum;
		private static int _promoteCount;
		private static int _demoteCount;
		private static double _promoteDestroyMs, _promoteGenerateMs, _promoteClipsMs;
		private static double _demoteDestroyMs, _demoteGenerateMs, _demoteClipsMs;

		public static double AvgPromoteMs => _promoteCount > 0 ? _promoteMsAccum / _promoteCount : 0;
		public static double AvgDemoteMs => _demoteCount > 0 ? _demoteMsAccum / _demoteCount : 0;
		public static int PromoteCount => _promoteCount;
		public static int DemoteCount => _demoteCount;

		public static string GetTierSwitchBreakdown()
		{
			double p = _promoteCount > 0 ? _promoteCount : 1;
			double d = _demoteCount > 0 ? _demoteCount : 1;
			return $"p[{_promoteDestroyMs / p:0.00}/{_promoteGenerateMs / p:0.00}/{_promoteClipsMs / p:0.00}] d[{_demoteDestroyMs / d:0.00}/{_demoteGenerateMs / d:0.00}/{_demoteClipsMs / d:0.00}]";
		}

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
			// Arm the manager's switch cooldown on every real switch.
			_lastTierSwitchTime = TimeSeconds();
			bool promote = tier == FakeAgentTier.Lod1SimpleSkeleton;
			// Counted flag, not _tier: dead-entity cleanup may already have released the slot.
			bool wasLod1 = _lod1PopulationCounted;
			_tierSwitchWatch.Restart();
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
			// Count against the FINAL tier (a failed switch degrades to Lod1).
			if (!wasLod1 && _tier == FakeAgentTier.Lod1SimpleSkeleton)
			{
				Lod1Population++;
				_lod1PopulationCounted = true;
			}
			else if (wasLod1 && _tier != FakeAgentTier.Lod1SimpleSkeleton)
			{
				Lod1Population--;
				_lod1PopulationCounted = false;
			}
			PlayAgentIdle();
			if (_moveDestination.HasValue) PlayMoveClips(_moveSpeed);
			double clipsMs = _tierSwitchWatch.Elapsed.TotalMilliseconds;
			// Lod2 applies visibility when its texture arrives; other tiers apply it now.
			if (_tier != FakeAgentTier.Lod2Impostor)
			{
				_body?.SetVisibilityExcludeParents(_visible);
				_mountEntity?.SetVisibilityExcludeParents(_visible);
				// Pooled bodies re-shown elsewhere need a bounds refresh or stale bounds cull them.
				_body?.UpdateGlobalBounds();
				_mountEntity?.UpdateGlobalBounds();
			}
			// Force one transform re-application next tick so the engine re-evaluates render state.
			_forceTransformApply = true;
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

		private void DestroyVisuals()
		{
			_settlePending = false;
			if (_pooledVisualsKey != null)
			{
				FakeAgentVisuals.ReturnPooledLod1(this);
				_pooledVisualsKey = null;
				_body = null;
				_mountEntity = null;
				return;
			}
			// Park the impostor body in place (all meshes masked off); the next demotion re-shows it.
			if (_tier == FakeAgentTier.Lod2Impostor && _body != null && _body.WeakEntity.IsValid && ImpostorTextureKey != null)
			{
				_parkedImpostorBody = _body;
				for (int i = 0; i < _body.MultiMeshComponentCount; i++)
					_body.GetMetaMesh(i)?.SetVisibilityMask(0);
				_impostorArgsView = -1;
				_impostorArgsPose = -1;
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
			// Lod0: play the idle through the bound action set (a raw clip plays once, then asserts).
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
			// Moving fakes stay in their batch; only near-camera movers drop out.
			if (_batched)
			{
#if !SERVER
				FakeImpostorBatch.OnMemberStartMove(this);
#endif
			}
			_settlePending = false;
			if (followGround && TryGetGroundHeight(destination.origin, out float groundHeight))
				destination.origin.z = groundHeight;
			_moveDestination = destination.origin;
			_moveSpeed = speedOverride ?? (run ? _runSpeed : _walkSpeed);
			_followGround = followGround;
			_groundSampleDistance = GroundSampleInterval;
			Vec3 delta = _moveDestination.Value - _frame.origin;
			delta.z = 0f;
			_moveRemainingDistance = delta.Length;
			if (_moveRemainingDistance > 0.05f)
			{
				_moveDirection = delta / _moveRemainingDistance;
				_frame.rotation = Mat3.Identity;
				_frame.rotation.ApplyEulerAngles(new Vec3(0f, 0f, _moveDirection.AsVec2.RotationInRadians));
				_headingCacheDirty = true;
			}
			// Arm the transform throttle so the first frame after the order applies immediately.
			_farTransformAccum = FarTransformInterval;
			PlayMoveClips(_moveSpeed, moveClip, mountMoveClip);
		}

		/// <summary>Sampling can throw on scenes without terrain; failures are logged once.</summary>
		private bool TryGetGroundHeight(Vec3 position, out float height)
		{
			height = 0f;
			// Use the held _scene, not _body.Scene: GameEntity.Scene constructs a new wrapper per call.
			Scene scene = _scene;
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

		private void PlayMoveClips(float speed, string moveClip = null, string mountMoveClip = null)
		{
			bool hasMove = false;
			bool fast = speed > _walkSpeed * 1.25f;

			if (_seatedOnMount && _mountedClips.HasValue)
			{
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
			_groundZPending = false;
			Root?.SetGlobalFrame(_seatedOnMount ? frame : FakeAgentHelper.ScaleFrame(frame, FrameScale));
			if (_batched)
			{
				FakeAgentImpostor.LeaveBatch(this);
				FakeAgentImpostor.TryBatchJoin(this);
			}
		}

		/// <summary>Requires the full-visuals (Lod0) tier; other tiers only log a warning.</summary>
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
			// Lod2 quads stay hidden until textured; SetVisible only records the request.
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

		private void AdvanceMarch(float dt)
		{
			float step = _moveSpeed * dt;
			bool arrived = _moveRemainingDistance <= step || _moveRemainingDistance < 0.05f;
			if (arrived)
			{
				// X/Y snap to the destination; Z keeps gliding to the sampled height.
				_frame.origin.x = _moveDestination.Value.x;
				_frame.origin.y = _moveDestination.Value.y;
				_groundZTarget = _moveDestination.Value.z;
				_groundZPending = true;
				_moveDestination = null;
				_groundSampleDistance = 0f;
				// Keep finishing the stride until a blend-friendly pose (settle handled in Tick).
				_settlePending = true;
				_settleDeadline = TimeSeconds() + SettleTimeoutSeconds;
				if (_movingWithClip)
				{
					_movingWithClip = false;
					PlayAgentIdle();
				}
				if (_mountEntity != null) PlayMountIdle();
				return;
			}
			_frame.origin += _moveDirection * step;
			_moveRemainingDistance -= step;
			if (_followGround)
			{
				float sampleInterval = _farFromCamera ? FarGroundSampleInterval : GroundSampleInterval;
				_groundSampleDistance += step;
				if (_groundSampleDistance >= sampleInterval)
				{
					_groundSampleDistance = 0f;
					if (TryGetGroundHeight(_frame.origin, out float groundHeight))
					{
						_groundZTarget = groundHeight;
						_groundZPending = true;
					}
				}
			}
		}

		private void Tick(float dt, Vec3? cameraOrigin = null)
		{
			// Ground-Z glide: runs for every fake while a correction is pending (never snaps).
			if (_groundZPending)
			{
				float dz = _groundZTarget - _frame.origin.z;
				float maxStep = GroundZSmoothRate * dt;
				if (dz > maxStep) _frame.origin.z += maxStep;
				else if (dz < -maxStep) _frame.origin.z -= maxStep;
				else
				{
					_frame.origin.z = _groundZTarget;
					_groundZPending = false;
				}
			}
			// Batched fakes are display-only: statics skip the tick, movers advance the march and sync.
			if (_batched)
			{
#if !SERVER
				if (!_moveDestination.HasValue)
				{
					// Settle: keep Z synced until a blend-friendly pose AND the ground-Z glide landed.
					if (_settlePending)
					{
						FakeImpostorBatch.UpdateMovingMember(this);
						int displayedPose = FakeImpostorBatch.GetDisplayedWalkPose(this);
						if ((FakeImpostorCache.IsBlendFriendlyPose(displayedPose) || TimeSeconds() >= _settleDeadline)
							&& !_groundZPending)
						{
							_settlePending = false;
							FakeImpostorBatch.OnMemberStopMove(this);
						}
					}
					return;
				}
				if (cameraOrigin.HasValue
					&& (cameraOrigin.Value - _frame.origin).LengthSquared <= BatchLeaveDistance * BatchLeaveDistance)
				{
					// Near camera: leave the batch and continue as an individual mover this tick.
					FakeAgentImpostor.LeaveBatch(this);
				}
				else if (_batchMember == null)
				{
					// Defensive: without the member record a mover would freeze in the merged mesh.
					FakeAgentImpostor.LeaveBatch(this);
				}
				else
				{
					_farFromCamera = cameraOrigin.HasValue
						&& (cameraOrigin.Value - _frame.origin).LengthSquared > FarTransformDistance * FarTransformDistance;
					AdvanceMarch(dt);
					if (_batched) FakeImpostorBatch.UpdateMovingMember(this);
					return;
				}
#else
				return;
#endif
			}
			// Remove fakes whose entities have been destroyed (scene removed, or the fake was despawned).
			if (_body != null && !_body.WeakEntity.IsValid)
			{
				ReleaseLod0Count();
				ReleaseLod1Population();
				FakeAgentImpostor.UnregisterImpostor(this);
				FakeAgentImpostor.LeaveBatch(this);
				_activeAgents.Remove(this);
				return;
			}
			if (_mountEntity != null && !_mountEntity.WeakEntity.IsValid)
			{
				ReleaseLod0Count();
				ReleaseLod1Population();
				FakeAgentImpostor.UnregisterImpostor(this);
				FakeAgentImpostor.LeaveBatch(this);
				_activeAgents.Remove(this);
				return;
			}
			bool nearCamera = !cameraOrigin.HasValue || (cameraOrigin.Value - _frame.origin).LengthSquared < FarCameraDistance * FarCameraDistance;
			_tickCounter++;
			// Far fakes tick clips at a third rate, receiving the skipped dt in one lump.
			if (nearCamera || (_tickCounter % 3 == 0))
			{
				float clipDt = nearCamera ? dt : dt * 3f;
				// Cache keyed on the owning entity: rebuilt visuals re-fetch automatically.
				if (_riderLoop.NeedsTick)
				{
					if (!ReferenceEquals(_riderSkeletonSource, _body)) { _riderSkeletonSource = _body; _riderSkeletonCache = _body?.Skeleton; }
					_riderLoop.Tick(_riderSkeletonCache, clipDt);
				}
				if (_mountLoop.NeedsTick)
				{
					if (!ReferenceEquals(_mountSkeletonSource, _mountEntity)) { _mountSkeletonSource = _mountEntity; _mountSkeletonCache = _mountEntity?.Skeleton; }
					_mountLoop.Tick(_mountSkeletonCache, clipDt);
				}
			}

			bool moved = false;
			if (_moveDestination.HasValue)
			{
				// Set before AdvanceMarch: the marcher reads it for the far ground-sample spacing.
				_farFromCamera = cameraOrigin.HasValue
					&& (cameraOrigin.Value - _frame.origin).LengthSquared > FarTransformDistance * FarTransformDistance;
				AdvanceMarch(dt);
				moved = true;
			}

#if !SERVER
			// Movers walking away join their batch past the hysteresis radius, after settling.
			if (moved && _tier == FakeAgentTier.Lod2Impostor && !_batched && _impostorTextured && _allowBatching && !_settlePending
				&& cameraOrigin.HasValue
				&& (cameraOrigin.Value - _frame.origin).LengthSquared >= BatchJoinDistance * BatchJoinDistance)
			{
				FakeAgentImpostor.TryBatchJoin(this);
			}
#endif

#if !SERVER
			// Settle on the own quad: switch to idle once the pose is blend-friendly and Z landed.
			if (_settlePending && !_moveDestination.HasValue && !_batched
				&& _tier == FakeAgentTier.Lod2Impostor && _impostorTextured)
			{
				if ((FakeImpostorCache.IsBlendFriendlyPose(FakeImpostorCache.CurrentWalkFrameFor(this))
					|| TimeSeconds() >= _settleDeadline) && !_groundZPending)
				{
					_settlePending = false;
					// Settled fakes always re-join: the batch radius gate only refuses movers, not idles.
					if (_allowBatching)
					{
						FakeAgentImpostor.TryBatchJoin(this);
					}
					// Else: the next RefreshImpostorView applies the idle tile.
				}
			}
#endif

			// Far-mover transform throttle: re-apply the render transform at FarTransformInterval.
			bool applyTransformNow = true;
			if (moved)
			{
				if (_farFromCamera)
				{
					_farTransformAccum += dt;
					applyTransformNow = _farTransformAccum >= FarTransformInterval;
					if (applyTransformNow) _farTransformAccum = 0f;
				}
				else _farTransformAccum = 0f;
			}
			// Lod2 pivot mode: the quad is camera-facing, so its yaw tracks the camera.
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
					// Re-aim immediately when yaw validity is lost; otherwise throttle + threshold apply.
					if (!_impostorYawValid || (applyTransformNow && (moved || _groundZPending || _forceTransformApply || Math.Abs(yawDelta) > PivotYawThreshold)))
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
						_forceTransformApply = false;
					}
				}
			}
			else if ((moved || _groundZPending || _forceTransformApply) && applyTransformNow)
			{
				Root?.SetGlobalFrame(_seatedOnMount ? _frame : FakeAgentHelper.ScaleFrame(_frame, FrameScale), false);
				_forceTransformApply = false;
			}
#else
			if (moved && applyTransformNow) Root?.SetGlobalFrame(_seatedOnMount ? _frame : FakeAgentHelper.ScaleFrame(_frame, FrameScale), false);
#endif

#if !SERVER
			// Multi-view impostor: pick the atlas side matching the heading as seen from the camera.
			if (_tier == FakeAgentTier.Lod2Impostor && !_batched && cameraOrigin.HasValue && (nearCamera || _tickCounter % 3 == 0))
				FakeAgentImpostor.RefreshImpostorView(this, cameraOrigin.Value);
#endif
		}

		/// <summary>Ticks every registered fake; the camera origin enables far-fake throttling.</summary>
		public static void TickAll(float dt, Vec3? cameraOrigin = null, Vec3? cameraForward = null)
		{
#if !SERVER
			// Publish the camera: batched fakes early-return in Tick and never see it themselves.
			if (cameraOrigin.HasValue) FakeImpostorBatch.LastTickCameraOrigin = cameraOrigin;
#endif
			_tickWatch.Restart();
			int fakes = _activeAgents.Count;
			for (int i = _activeAgents.Count - 1; i >= 0; i--)
			{
				_activeAgents[i]?.Tick(dt, cameraOrigin);
			}
			FakeAgentTierManager.UpdateTiers(dt, cameraOrigin, null, cameraForward);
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
			// Seated: the mount root takes the rider with it; pooled visuals return to the pool.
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
			ReleaseLod0Count();
			ReleaseLod1Population();
			_body = null;
			_mountEntity = null;
			_pooledVisualsKey = null;
			_moveDestination = null;
			_settlePending = false;
			if (_registered) _activeAgents.Remove(this);
		}

		/// <summary>Despawns every fake of the given scene (all scenes when null).</summary>
		public static void DespawnAll(Scene scene = null)
		{
#if !SERVER
			FakeAgentVisuals.ClearCraftedWeaponCache();
			FakeAgentVisuals.ClearLod1Pool();
			// Batch entities must go while the scene is still alive (see FakeImpostorCache.OnMissionEnded).
			FakeImpostorCache.OnMissionEnded();
			// Reset camera-speed tracking so the next mission does not read a huge apparent speed.
			FakeAgentTierManager.ResetCameraSpeedTracking();
#endif
			for (int i = _activeAgents.Count - 1; i >= 0; i--)
			{
				FakeAgent fake = _activeAgents[i];
				if (fake == null || (scene != null && fake._scene != scene)) continue;
				fake.ReleaseLod0Count();
				fake.ReleaseLod1Population();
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

			/// <summary>True while a looping clip is armed.</summary>
			public bool NeedsTick => _clipName != null && _period > 0f;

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
