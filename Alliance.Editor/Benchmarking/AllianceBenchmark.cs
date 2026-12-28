using Alliance.Common.Core.FakeArmy;
using Alliance.Common.Core.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.InputSystem;
using TaleWorlds.Library;
using TaleWorlds.Localization;
using TaleWorlds.ModuleManager;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.CustomBattle;
using TaleWorlds.MountAndBlade.Missions.Handlers;
using TaleWorlds.MountAndBlade.Missions.MissionLogics;
using TaleWorlds.MountAndBlade.MissionSpawnHandlers;
using TaleWorlds.MountAndBlade.Source.Missions;
using TaleWorlds.MountAndBlade.Source.Missions.Handlers.Logic;
using TaleWorlds.MountAndBlade.View.Screens;
using TaleWorlds.ScreenSystem;
using static Alliance.Common.Utilities.Logger;
using Path = System.IO.Path;

namespace Alliance.Editor.Benchmarking
{
	/// <summary>
	/// Custom-battle clone for benchmarking: standard MBGameManager flow over the native
	/// CustomGame type; the troop-selection state is bypassed (the mission opens directly).
	/// </summary>
	public class AllianceBenchmarkGameManager : MBGameManager
	{
		protected override void DoLoadingForGameManager(GameManagerLoadingSteps gameManagerLoadingStep, out GameManagerLoadingSteps nextStep)
		{
			nextStep = GameManagerLoadingSteps.None;
			switch (gameManagerLoadingStep)
			{
				case GameManagerLoadingSteps.PreInitializeZerothStep:
					MBGameManager.LoadModuleData(isLoadGame: false);
					MBGlobals.InitializeReferences();
					Game.CreateGame(new CustomGame(), this).DoLoading();
					nextStep = GameManagerLoadingSteps.FirstInitializeFirstStep;
					break;
				case GameManagerLoadingSteps.FirstInitializeFirstStep:
				{
					bool flag = true;
					foreach (MBSubModuleBase item in TaleWorlds.MountAndBlade.Module.CurrentModule.CollectSubModules())
					{
						flag = flag && item.DoLoading(Game.Current);
					}
					nextStep = (!flag) ? GameManagerLoadingSteps.FirstInitializeFirstStep : GameManagerLoadingSteps.WaitSecondStep;
					break;
				}
				case GameManagerLoadingSteps.WaitSecondStep:
					MBGameManager.StartNewGame();
					nextStep = GameManagerLoadingSteps.SecondInitializeThirdState;
					break;
				case GameManagerLoadingSteps.SecondInitializeThirdState:
					nextStep = (Game.Current.DoLoading() ? GameManagerLoadingSteps.PostInitializeFourthState : GameManagerLoadingSteps.SecondInitializeThirdState);
					break;
				case GameManagerLoadingSteps.PostInitializeFourthState:
					nextStep = GameManagerLoadingSteps.FinishLoadingFifthStep;
					break;
				case GameManagerLoadingSteps.FinishLoadingFifthStep:
					nextStep = GameManagerLoadingSteps.None;
					break;
			}
		}

		public override void OnAfterCampaignStart(Game game)
		{
		}

		public override void OnLoadFinished()
		{
			base.OnLoadFinished();
			AllianceBenchmarkLauncher.StartBenchmarkMission();
		}
	}

	/// <summary>
	/// Opens the benchmark mission with default armies (no menu).
	/// </summary>
	public static class AllianceBenchmarkLauncher
	{
		private const string SceneId = "battle_terrain_a";
		private const int ArmySize = 100;

		/// <summary>Unattended runs for autonomous shader/LOD iteration. When the AL_AUTO_BENCH
		/// environment variable is "1", the "Alliance Benchmark" menu entry is invoked
		/// programmatically after the main menu settles, and the mission harness runs its full
		/// cycle on its own (spawn, settle, measure, rigid march with screenshots) before going
		/// idle - the external runner stops the process. Subject to the AGENTS.md Automated
		/// Testing Policy.</summary>
		public const string AutoRunEnvVar = "AL_AUTO_BENCH";
		/// <summary>Delay before invoking the menu entry: lets the initial menu finish building.</summary>
		private const float AutoRunMenuWaitSeconds = 5f;
		private static bool _autoRunStarted;
		private static float _autoRunElapsed;
		private static bool? _autoRunEnabled;

		/// <summary>Stable for the process lifetime: the harness must not switch mode mid-run.</summary>
		public static bool AutoRunEnabled => (bool)(_autoRunEnabled ??= Environment.GetEnvironmentVariable(AutoRunEnvVar) == "1");

		public static void AutoRunTick(float dt)
		{
			if (!AutoRunEnabled || _autoRunStarted) return;
			_autoRunElapsed += dt;
			if (_autoRunElapsed < AutoRunMenuWaitSeconds) return;
			try
			{
				if (!(GameStateManager.Current.ActiveState is InitialState initialState)) return;
				InitialStateOption option = TaleWorlds.MountAndBlade.Module.CurrentModule.GetInitialStateOptions()
					?.FirstOrDefault(o => o.Id == "AllianceBenchmark");
				if (option == null) return;
				_autoRunStarted = true;
				Log("[AllianceBenchmark] AUTO-RUN: invoking the 'Alliance Benchmark' menu entry.", LogLevel.Warning);
				initialState.OnExecutedInitialStateOption(option);
				option.DoAction();
			}
			catch (Exception ex)
			{
				_autoRunStarted = true;
				Log($"[AllianceBenchmark] AUTO-RUN start failed: {ex}", LogLevel.Error);
			}
		}

		public static void StartBenchmarkMission()
		{
			try
			{
				Factions.Instance.RefreshAvailablecultures();

				// Player uses the native custom-battle commander; the MP template asserts on facegen.
				BasicCharacterObject playerCharacterObject = TaleWorlds.ObjectSystem.MBObjectManager.Instance?.GetObject<BasicCharacterObject>("commander_1");
				if (playerCharacterObject == null)
				{
					AllianceData.CharacterDefinition fallback = AllianceData.Instance.GetMultiplayerCharacters()
						?.FirstOrDefault(c => c.Culture != null);
					playerCharacterObject = fallback?.CharacterObject;
				}
				if (playerCharacterObject == null)
				{
					Log("[AllianceBenchmark] no usable player character - mission skipped.", LogLevel.Error);
					return;
				}
				Log($"[AllianceBenchmark] player character '{playerCharacterObject.StringId}'.", LogLevel.Warning);

				BasicCultureObject culture = playerCharacterObject.Culture ?? Factions.Instance.AvailableCultures.Values.FirstOrDefault();
				Log($"[AllianceBenchmark] player culture '{culture?.StringId}'.", LogLevel.Warning);

				BasicCultureObject enemyCulture = Factions.Instance.AvailableCultures.Values.FirstOrDefault(c => c.StringId != culture?.StringId) ?? culture;

				// The player agent only spawns under Player control when this is set (native CB pattern).
				Game.Current.PlayerTroop = playerCharacterObject;

				CustomBattleCombatant playerParty = CreateParty("Player Party", culture, playerCharacterObject);
				playerParty.Side = BattleSideEnum.Attacker;
				CustomBattleCombatant enemyParty = CreateParty("Enemy Party", enemyCulture, playerCharacterObject);
				enemyParty.Side = BattleSideEnum.Defender;

				Log($"[AllianceBenchmark] opening mission on scene '{SceneId}' ({ArmySize} v {ArmySize} + fakes)...", LogLevel.Warning);
				Mission mission = AllianceBenchmarkMissions.OpenBenchmarkMission(
					SceneId,
					playerCharacterObject,
					playerParty,
					enemyParty,
					playerSideGeneralCharacter: playerCharacterObject);
				Log(mission != null ? "[AllianceBenchmark] mission opened." : "[AllianceBenchmark] mission open returned null.", LogLevel.Warning);
			}
			catch (Exception ex)
			{
				Log($"[AllianceBenchmark] mission launch failed: {ex}", LogLevel.Error);
			}
		}

		/// <summary>Mirrors the native custom-battle party construction (banner, general, rank troops).</summary>
		private static CustomBattleCombatant CreateParty(string name, BasicCultureObject culture, BasicCharacterObject generalCharacter)
		{
			Banner banner = Banner.IsValidBannerCode(culture?.Banner?.BannerCode ?? string.Empty)
				? new Banner(culture.Banner, culture.Color, culture.Color2)
				: Banner.CreateOneColoredEmptyBanner(92);
			CustomBattleCombatant party = new CustomBattleCombatant(new TextObject(name), culture, banner);
			party.AddCharacter(generalCharacter, 1);
			party.SetGeneral(generalCharacter);
			return party;
		}

		/// <summary>Benchmark output folder (CSV + screenshots) inside the deployed module.</summary>
		public static string GetBenchmarkDir()
		{
			return Path.Combine(ModuleHelper.GetModuleFullPath(SubModule.ModuleId), "Benchmarks");
		}
	}

	/// <summary>
	/// Copy of the native BannerlordMissions.OpenCustomBattleMission; the benchmark crowd
	/// behavior is added separately by SubModule.OnBeforeMissionBehaviorInitialize.
	/// </summary>
	public static class AllianceBenchmarkMissions
	{
		public static Mission OpenBenchmarkMission(string scene, BasicCharacterObject playerCharacter, CustomBattleCombatant playerParty, CustomBattleCombatant enemyParty, BasicCharacterObject playerSideGeneralCharacter)
		{
			BattleSideEnum playerSide = playerParty.Side;
			bool isPlayerAttacker = playerSide == BattleSideEnum.Attacker;
			bool isPlayerGeneral = true;
			bool isPlayerSergeant = !isPlayerGeneral;
			IMissionTroopSupplier[] troopSuppliers = new IMissionTroopSupplier[2];
			troopSuppliers[(int)playerParty.Side] = new CustomBattleTroopSupplier(playerParty, isPlayerSide: true, isPlayerGeneral, isSallyOut: false);
			troopSuppliers[(int)enemyParty.Side] = new CustomBattleTroopSupplier(enemyParty, isPlayerSide: false, isPlayerGeneral: false, isSallyOut: false);
			Mission mission = MissionState.OpenNew("CustomBattle", new MissionInitializerRecord(scene)
			{
				DoNotUseLoadingScreen = false,
				PlayingInCampaignMode = false,
				SceneLevels = "",
				DecalAtlasGroup = 2
			}, (Mission missionController) => new MissionBehavior[26]
			{
				new DefaultBattleMissionAgentSpawnLogic(troopSuppliers, playerSide, Mission.BattleSizeType.Battle),
				new BattlePowerCalculationLogic(),
				new CustomBattleAgentLogic(),
				new BannerBearerLogic(),
				new CustomBattleMissionSpawnHandler((!isPlayerAttacker) ? playerParty : enemyParty, isPlayerAttacker ? playerParty : enemyParty),
				new MissionOptionsComponent(),
				new BattleEndLogic(),
				new BattleReinforcementsSpawnController(),
				new MissionCombatantsLogic(null, playerParty, (!isPlayerAttacker) ? playerParty : enemyParty, isPlayerAttacker ? playerParty : enemyParty, Mission.MissionTeamAITypeEnum.FieldBattle, isPlayerSergeant),
				new BattleObserverMissionLogic(),
				new AgentHumanAILogic(),
				new AgentVictoryLogic(),
				new MissionAgentPanicHandler(),
				new BattleMissionAgentInteractionLogic(),
				new AgentMoraleInteractionLogic(),
				new AssignPlayerRoleInTeamMissionController(isPlayerGeneral, isPlayerSergeant, isPlayerInArmy: false, new List<string>()),
				new GeneralsAndCaptainsAssignmentLogic((isPlayerAttacker && isPlayerGeneral) ? playerCharacter.GetName() : ((isPlayerAttacker && isPlayerSergeant) ? playerSideGeneralCharacter.GetName() : null), (!isPlayerAttacker && isPlayerGeneral) ? playerCharacter.GetName() : ((!isPlayerAttacker && isPlayerSergeant) ? playerSideGeneralCharacter.GetName() : null)),
				new EquipmentControllerLeaveLogic(),
				new MissionHardBorderPlacer(),
				new MissionBoundaryPlacer(),
				new MissionBoundaryCrossingHandler(),
				new HighlightsController(),
				new BattleHighlightsController(),
				new BattleDeploymentMissionController(isPlayerAttacker),
				new BattleDeploymentHandler(isPlayerAttacker),
				new MissionObjectiveLogic()
				// No MissionFaceCacheView: the native view layer already adds it (duplicates rejected).
			});
			mission.SetPlayerCanTakeControlOfAnotherAgentWhenDead();
			return mission;
		}
	}

	/// <summary>
	/// Crowd harness inside the benchmark mission. Insert = spawn the fake crowd, Delete =
	/// despawn. After the crowd settles: one CSV row (fps/frame times) + a screenshot.
	/// </summary>
	public class AllianceBenchmarkMissionBehavior : MissionBehavior
	{
		private const int FakeCount = 20000;
		/// <summary>Spawns are spread over ticks to avoid freezing the host.</summary>
		private const int FakesPerTick = 500;
		private const double SettleDurationMs = 3000;
		private const double MeasureDurationMs = 5000;
		/// <summary>Waits for cold-cache impostor generation before measuring.</summary>
		private const double TextureWaitTimeoutMs = 600000;
		private const double TextureSettleDurationMs = 1000;

		private readonly List<FakeAgent> _fakes = new List<FakeAgent>(FakeCount);
		private readonly Stopwatch _clock = Stopwatch.StartNew();
		private readonly List<float> _frameMs = new List<float>(4096);
		private readonly Stopwatch _frameWatch = Stopwatch.StartNew();
		private double _lastFrameRealMs;
		// Fake tick vs tier-update split for the perf line (Debug).
		private readonly Stopwatch _tickWatch = new Stopwatch();
		private double _tickMsAccum;
		private double _tierMsAccum;
		private double _perfWindowStartMs;
		private int _perfFrames;
		private Phase _phase;
		private double _phaseEnd;
		private string _csvPath;
		private int _nextFakeIndex;
		private List<ClassTrio> _spawnTrios;
		private (int Row, int Col, byte Role)[] _groupLayout;

		/// <summary>One MP class division's characters, grouped by the shared id prefix (..._troop/_hero/_banner_bearer).</summary>
		private sealed class ClassTrio
		{
			public ClassTrio(string division) { Division = division; }
			public readonly string Division;
			public AllianceData.CharacterDefinition Troop;
			public AllianceData.CharacterDefinition Hero;
			public AllianceData.CharacterDefinition Banner;

			public void Set(string suffix, AllianceData.CharacterDefinition character)
			{
				if (suffix == "_troop") Troop = character;
				else if (suffix == "_hero") Hero = character;
				else if (suffix == "_banner_bearer") Banner = character;
			}
		}
		private Vec3 _spawnOrigin;
		private Vec3 _spawnForward;
		/// <summary>F2 toggles the automatic distance-based LOD for the current crowd.</summary>
		private bool _autoTierEnabled = true;
		// Cost-bisection toggles (F5/F6, see the log line).
		private bool _lod1Hidden;
		private bool _impostorsHidden;
		private bool _waitingTexturesLogged;
		private double _textureSettleUntilMs;

		private enum Phase { Idle, Spawning, Settling, Measuring, Done, Marching, AutoQuit }
		/// <summary>Auto-run phases (AL_AUTO_BENCH): the rigid march appended after the static measurement, then quit.</summary>
		private const double MarchDurationMs = 9000;
		private const double AutoQuitDelayMs = 2000;
		private static readonly double[] MarchShotOffsetsMs = { 1000, 3000, 6000 };
		private readonly bool _auto = AllianceBenchmarkLauncher.AutoRunEnabled;
		private double _autoSpawnAtMs;
		private string _diagnosticsBeforeMarch;
		private int _marchShotsFired;
		private bool _quitLogged;

		public override MissionBehaviorType BehaviorType => MissionBehaviorType.Other;

		public override void OnBehaviorInitialize()
		{
			base.OnBehaviorInitialize();
			_autoSpawnAtMs = _clock.Elapsed.TotalMilliseconds + 1500;
			// AUTO-RUN isolation: single mechanism under test - no tier promotions (membership
			// churn mid-march) and no Lod1 skeletons at all (pure impostor crowd).
			if (_auto)
			{
				_autoTierEnabled = false;
				FakeAgentTierManager.CancelPendingTierChanges();
			}
			Log($"[AllianceBenchmark] mission behavior ready. Benchmark dir: {AllianceBenchmarkLauncher.GetBenchmarkDir()}. Insert = spawn crowd, Delete = despawn, PageUp = move impostors, F2 = auto LOD toggle, F5 = hide/show Lod1 skeletons, F6 = hide/show impostor batches (cost bisection; press F2 first for a clean split).{( _auto ? " AUTO-RUN active (AL_AUTO_BENCH): tiers frozen, all-Lod2 crowd." : "")}", LogLevel.Warning);
		}

		public override void OnRemoveBehavior()
		{
			base.OnRemoveBehavior();
			// Batch entities must not outlive their scene (native assert on the next mission).
			DespawnCrowd("mission end");
			FakeImpostorCache.OnMissionEnded();
		}

		public override void OnAfterDeploymentFinished()
		{
			base.OnAfterDeploymentFinished();
			for(int i = 0; i < Mission.PlayerEnemyTeam.ActiveAgents.Count; i++)
			{
				Agent agent = Mission.PlayerEnemyTeam.ActiveAgents[i];
				agent.DealDamage(agent, 500);
			}
		}

		private int _censusFrameCounter;
		private int _peakTexPending;
		private int _peakHiddenIndividual;
		/// <summary>VANISHED dumps already emitted this perf window (throttles the census spam).</summary>
		private readonly HashSet<FakeAgent> _vanishedDumped = new HashSet<FakeAgent>();

		/// <summary>Peak-tracked visibility census; dumps a few VANISHED impostor states per window.</summary>
		private void SampleVisibilityCensus()
		{
			int texPending = 0, hiddenIndividual = 0;
			int dumped = 0;
			for (int i = 0; i < _fakes.Count; i++)
			{
				FakeAgent fake = _fakes[i];
				if (fake == null || fake.Tier != FakeAgent.FakeAgentTier.Lod2Impostor) continue;
				if (fake.IsImpostorTexturePending) texPending++;
				if (fake.IsImpostorHiddenWhileIndividual)
				{
					hiddenIndividual++;
					if (dumped < 5 && _vanishedDumped.Add(fake))
					{
						dumped++;
						Log($"[AllianceBenchmark] VANISHED individual '{fake.Name}': batched {fake.IsBatched}, visibleFlag {fake.IsVisibleFlag}, textured {fake.IsTexturedFlag}, settle {fake.IsSettlePending}, pos {fake.Position}.", LogLevel.Warning);
					}
				}
			}
			if (texPending > _peakTexPending) _peakTexPending = texPending;
			if (hiddenIndividual > _peakHiddenIndividual) _peakHiddenIndividual = hiddenIndividual;
		}

		public override void OnPreDisplayMissionTick(float dt)
		{
			base.OnPreDisplayMissionTick(dt);
			double nowMs = _clock.Elapsed.TotalMilliseconds;
			float frameMs = (float)(_frameWatch.Elapsed.TotalMilliseconds - _lastFrameRealMs);
			_lastFrameRealMs = _frameWatch.Elapsed.TotalMilliseconds;
			if (frameMs > 0 && frameMs < 1000 && (_phase == Phase.Measuring || _phase == Phase.Marching)) _frameMs.Add(frameMs);

			// Sampled every 5th frame, tracking peaks; skipped while Measuring (~20k native
			// visibility calls would pollute the measured frames).
			if (_phase != Phase.Measuring && ++_censusFrameCounter % 5 == 0) SampleVisibilityCensus();

			// The billboards must yaw toward the render camera (free camera, not the agent).
			Vec3 cameraOrigin = GetCameraOrigin();
			// The batch ticker runs from the application tick: publish the camera for it.
			FakeImpostorBatch.LastTickCameraOrigin = cameraOrigin;
			_tickWatch.Restart();
			for (int i = 0; i < _fakes.Count; i++) _fakes[i]?.TickOnce(dt, cameraOrigin);
			_tickMsAccum += _tickWatch.Elapsed.TotalMilliseconds;
			// Explicit list: benchmark fakes are not registered in FakeAgent's global ticker.
			if (Input.IsKeyPressed(InputKey.F2))
			{
				_autoTierEnabled = !_autoTierEnabled;
				if (!_autoTierEnabled) FakeAgentTierManager.CancelPendingTierChanges();
				Log($"[AllianceBenchmark] automatic LOD {(_autoTierEnabled ? "ON" : "OFF")}.", LogLevel.Warning);
			}
			if (Input.IsKeyPressed(InputKey.F5)) ToggleLod1Hidden();
			if (Input.IsKeyPressed(InputKey.F6)) ToggleImpostorsHidden();
			if (Input.IsKeyPressed(InputKey.F7)) ToggleRigidFormations();
			_tickWatch.Restart();
			if (_autoTierEnabled) FakeAgentTierManager.UpdateTiers(dt, cameraOrigin, _fakes, GetCameraForward());
			_tierMsAccum += _tickWatch.Elapsed.TotalMilliseconds;
			LogPerfWindow(nowMs);

			if (!_auto)
			{
				if (Input.IsKeyPressed(InputKey.Insert) && _phase == Phase.Idle) StartCrowd();
				if (Input.IsKeyPressed(InputKey.PageUp)) MoveSomeFakes();
				if (Input.IsKeyPressed(InputKey.Delete)) DespawnCrowd("manual");
			}
			else if (_phase == Phase.Idle && nowMs >= _autoSpawnAtMs) StartCrowd();

			if (_phase == Phase.Spawning) SpawnBatch();
			else if (_phase == Phase.Settling && nowMs >= _phaseEnd)
			{
				// Cold-cache texture generation streams one key at a time; wait before measuring.
				if (FakeImpostorCache.HasPendingTextures && nowMs - _phaseEnd < TextureWaitTimeoutMs)
				{
					if (!_waitingTexturesLogged)
					{
						_waitingTexturesLogged = true;
						Log($"[AllianceBenchmark] waiting for impostor textures ({FakeImpostorCache.PendingTextureCount} key(s) queued/capturing) before measuring...", LogLevel.Warning);
					}
					return;
				}
				if (FakeImpostorCache.HasPendingTextures)
					Log("[AllianceBenchmark] impostor textures still pending after the wait timeout - measuring anyway.", LogLevel.Warning);
				if (_waitingTexturesLogged && _textureSettleUntilMs <= 0)
					_textureSettleUntilMs = nowMs + TextureSettleDurationMs;
				if (nowMs < _textureSettleUntilMs) return;

				_phase = Phase.Measuring;
				_phaseEnd = nowMs + MeasureDurationMs;
				_frameMs.Clear();
				Log("[AllianceBenchmark] measuring...", LogLevel.Warning);
			}
			else if (_phase == Phase.Measuring && nowMs >= _phaseEnd)
			{
				WriteResults();
				_phase = Phase.Done;
				if (_auto) BeginAutoMarch(nowMs);
			}
			else if (_phase == Phase.Marching)
			{
				// The deployment/free camera controller re-applies its own frame every tick; keep
				// the march framing applied right up to the display tick.
				SetMarchCamera();
				double marchStartMs = _phaseEnd - MarchDurationMs;
				while (_marchShotsFired < MarchShotOffsetsMs.Length && nowMs >= marchStartMs + MarchShotOffsetsMs[_marchShotsFired])
				{
					TakeMarchScreenshot($"march_{_marchShotsFired}");
					_marchShotsFired++;
				}
				if (nowMs >= _phaseEnd) WriteMarchResults();
				else return;
			}
			else if (_phase == Phase.AutoQuit)
			{
				// No ExitProcess here: it hard-freezes the engine. The run stays idle after the
				// completion line; the launcher script watches for it and stops the process.
				if (!_quitLogged)
				{
					_quitLogged = true;
					Log("[AllianceBenchmark] AUTO-RUN complete. (Idle - the external runner stops the process.)", LogLevel.Warning);
				}
			}
		}

		/// <summary>The camera that actually renders the frame (free camera, else main agent).</summary>
		private Vec3 GetCameraOrigin()
		{
			try
			{
				if (ScreenManager.TopScreen is MissionScreen missionScreen && missionScreen.CombatCamera != null)
					return missionScreen.CombatCamera.Frame.origin;
			}
			catch { }
			return Mission.MainAgent?.Position ?? Vec3.Zero;
		}

		private Vec3 GetCameraForward()
		{
			try
			{
				if (ScreenManager.TopScreen is MissionScreen missionScreen && missionScreen.CombatCamera != null)
					return missionScreen.CombatCamera.Frame.rotation.f;
			}
			catch { }
			return Vec3.Zero;
		}

		/// <summary>Rolling perf line (Debug, ~10 s window); the timed columns cover only the
		/// fake tick and the tier update.</summary>
		private void LogPerfWindow(double nowMs)
		{
			_perfFrames++;
			if (_perfWindowStartMs <= 0) _perfWindowStartMs = nowMs;
			if (_perfFrames < 1800) return;
			double windowMs = nowMs - _perfWindowStartMs;
			double avgFps = windowMs > 0 ? _perfFrames * 1000.0 / windowMs : 0;
			int lod0 = 0, lod1 = 0, lod2 = 0, moving = 0, hiddenL1 = 0, hiddenL2 = 0, hiddenIndividual = 0, stalePosL1 = 0, stalePosL2 = 0, texPending = 0;
			int peakTexPending = _peakTexPending, peakHiddenIndividual = _peakHiddenIndividual;
			// The full-census walk costs multiple ms in one frame; skipped while Measuring.
			bool censusSkipped = _phase == Phase.Measuring;
			if (!censusSkipped)
			{
				for (int i = 0; i < _fakes.Count; i++)
				{
					FakeAgent fake = _fakes[i];
					if (fake == null) continue;
					if (fake.Tier == FakeAgent.FakeAgentTier.Lod0FullVisuals) lod0++;
					else if (fake.Tier == FakeAgent.FakeAgentTier.Lod1SimpleSkeleton) { lod1++; if (fake.IsVisuallyHidden) hiddenL1++; if (fake.IsVisualPositionStale) stalePosL1++; }
					else
					{
						lod2++;
						if (fake.IsVisuallyHidden) hiddenL2++;
						if (fake.IsImpostorHiddenWhileIndividual) hiddenIndividual++;
						if (fake.IsVisualPositionStale) stalePosL2++;
						if (fake.IsImpostorTexturePending) texPending++;
					}
					if (fake.IsMoving) moving++;
				}
			}
			if (_fakes.Count > 0)
			{
				Log($"[AllianceBenchmark] perf: {avgFps:0.0} fps avg, {_fakes.Count} fakes{(censusSkipped ? " (census skipped during measuring)" : $" (lod0 {lod0} / lod1 {lod1} / lod2 {lod2}, moving {moving}, HIDDEN l1 {hiddenL1} / l2 {hiddenL2} (indiv {hiddenIndividual}, peak {peakHiddenIndividual}), TEX-PENDING l2 {texPending} (peak {peakTexPending}), STALE-POS l1 {stalePosL1} / l2 {stalePosL2})")}, fake tick {_tickMsAccum / _perfFrames:0.000} ms/frame, tier update {_tierMsAccum / _perfFrames:0.000} ms/frame (queued {FakeAgentTierManager.PendingTierChangeCount}), cache tick {FakeImpostorCache.LastTickCostMs:0.000} ms, impostor pivot {FakeAgent.PivotTotalMs:0.000} ms, switches {FakeAgent.PromoteCount}p/{FakeAgent.DemoteCount}d @ {FakeAgent.AvgPromoteMs:0.00}/{FakeAgent.AvgDemoteMs:0.00} ms {FakeAgent.GetTierSwitchBreakdown()}, {FakeAgent.GetLod1PoolDiagnostics()}, {FakeAgent.GetLod1CreateBreakdown()}, phase {_phase}; {FakeImpostorBatch.GetDiagnostics()}.", LogLevel.Debug);
			}
			_perfFrames = 0;
			_tickMsAccum = 0;
			_tierMsAccum = 0;
			_peakTexPending = 0;
			_peakHiddenIndividual = 0;
			_vanishedDumped.Clear();
			FakeAgent.ResetTierSwitchStats();
			FakeAgent.ResetLod1PoolDiagnostics();
			FakeAgent.ResetLod1CreateBreakdown();
			FakeAgent.ResetPivotTotal();
			_perfWindowStartMs = nowMs;
		}

		/// <summary>F5 cost-bisection: hide/show every current Lod1 skeleton.</summary>
		private void ToggleLod1Hidden()
		{
			_lod1Hidden = !_lod1Hidden;
			int count = 0;
			for (int i = 0; i < _fakes.Count; i++)
			{
				FakeAgent fake = _fakes[i];
				if (fake == null || fake.Tier != FakeAgent.FakeAgentTier.Lod1SimpleSkeleton) continue;
				fake.SetVisible(!_lod1Hidden);
				count++;
			}
			Log($"[AllianceBenchmark] Lod1 skeletons {(_lod1Hidden ? "HIDDEN" : "shown")} ({count}) - compare the frame rate with F6 for the impostor share.", LogLevel.Warning);
		}

		/// <summary>F6 cost-bisection: hide/show every impostor batch mesh.</summary>
		private void ToggleImpostorsHidden()
		{
			_impostorsHidden = !_impostorsHidden;
			FakeImpostorBatch.SetHiddenForDiagnostics(_impostorsHidden);
			Log($"[AllianceBenchmark] impostor batches {(_impostorsHidden ? "HIDDEN" : "shown")} - compare the frame rate with F5 for the skeleton share.", LogLevel.Warning);
		}

		/// <summary>F7: rigid-formation mover offsets (custom al_impostor_batch shader family;
		/// definition package in AssetPackages + sources in the game root Shaders/Sources, JIT-compiled
		/// on first use). Watch the mover rebuild counter in the perf line: with the mode on, a
		/// synchronized march should produce (almost) no re-bakes.</summary>
		private void ToggleRigidFormations()
		{
			if (!FakeImpostorBatch.RigidFormationMode && !FakeImpostorBatch.RigidShaderAvailable)
			{
				Log("[AllianceBenchmark] rigid-formation offsets unavailable: the al_impostor_batch shader family did not resolve (needs the definition package in AssetPackages + the sources in the game root Shaders/Sources).", LogLevel.Warning);
				return;
			}
			FakeImpostorBatch.RigidFormationMode = !FakeImpostorBatch.RigidFormationMode;
			FakeImpostorBatch.NotifyRigidModeChanged();
			Log($"[AllianceBenchmark] rigid-formation offsets {(!FakeImpostorBatch.RigidFormationMode ? "OFF" : "ON")} - press PageUp and watch the mover rebuild counter.", LogLevel.Warning);
		}

		private void StartCrowd()
		{
			Log($"[AllianceBenchmark] spawning {FakeCount} fakes ({FakeCount / GroupSize} groups of {GroupSize})...", LogLevel.Warning);
			_spawnTrios = BuildClassTrios();
			if (_spawnTrios.Count == 0)
			{
				Log("[AllianceBenchmark] no class trios to dress fakes from.", LogLevel.Error);
				return;
			}
			BuildGroupLayout();
			// Auto-run anchor: in front of the LIVE camera (the player agent may not exist during
			// deployment, and the deployment camera looks wherever it wants) - the crowd stays
			// framed in the screenshots whatever the camera controller does.
			Vec3 anchorOrigin = _auto ? GetCameraOrigin() : (Mission.MainAgent?.Position ?? Vec3.Zero);
			Vec3 anchorForward = _auto ? GetCameraForward() : (Mission.MainAgent?.LookDirection ?? new Vec3(0f, 1f, 0f));
			Vec3 anchorRight = new Vec3(-anchorForward.y, anchorForward.x, 0f);
			// AUTO-RUN: the crowd stands aside at 70 m and marches FURTHER sideways - it stays in
			// frame at constant distance, clear of the player's formation, with relief along the path.
			_spawnOrigin = _auto
				? anchorOrigin + anchorForward * 70f + anchorRight * 45f
				: anchorOrigin + anchorForward * 10f;
			_spawnForward = _auto ? anchorRight : anchorForward;
			_spawnForward.z = 0f;
			_spawnForward = _spawnForward.LengthSquared > 0.0001f ? _spawnForward.NormalizedCopy() : new Vec3(0f, 1f, 0f);
			Log($"[AllianceBenchmark] spawn anchor {anchorOrigin}, camera forward {anchorForward}, crowd origin {_spawnOrigin}.", LogLevel.Warning);
			_nextFakeIndex = 0;
			_waitingTexturesLogged = false;
			_textureSettleUntilMs = 0;
			// Clear cost-bisection state from a previous run.
			_lod1Hidden = false;
			_impostorsHidden = false;
			FakeImpostorBatch.SetHiddenForDiagnostics(false);
			_phase = Phase.Spawning;
		}

		private List<ClassTrio> BuildClassTrios()
		{
			Dictionary<string, ClassTrio> byDivision = new Dictionary<string, ClassTrio>(StringComparer.Ordinal);
			foreach (AllianceData.CharacterDefinition character in AllianceData.Instance.GetMultiplayerCharacters() ?? new List<AllianceData.CharacterDefinition>())
			{
				if (character?.EquipmentRosters == null || character.EquipmentRosters.Count == 0) continue;
				string id = character.Id ?? "";
				string suffix = id.EndsWith("_hero") ? "_hero"
					: id.EndsWith("_banner_bearer") ? "_banner_bearer"
					: id.EndsWith("_troop") ? "_troop"
					: null;
				if (suffix == null) continue;
				string division = id.Substring(0, id.Length - suffix.Length);
				if (!byDivision.TryGetValue(division, out ClassTrio trio))
				{
					trio = new ClassTrio(division);
					byDivision[division] = trio;
				}
				trio.Set(suffix, character);
			}
			List<ClassTrio> trios = byDivision.Values.Where(t => t.Troop != null).ToList();
			Log($"[AllianceBenchmark] {trios.Count} class trio(s) available.", LogLevel.Warning);
			return trios;
		}

		private const int GroupSize = 1000;
		private const int GroupColumns = 50;
		private const int GroupsPerLine = 5;
		private const float GroupSpacing = 80f;
		private const float LineSpacing = 32f;

		/// <summary>Slot map of one 1000-fake group: troops fill the block row-major, the hero
		/// stands one rank ahead, banner bearers are spread through it.</summary>
		private void BuildGroupLayout()
		{
			(int, int)[] bannerCells = { (3, 8), (3, 31), (8, 8), (8, 31), (11, 8), (11, 31), (14, 8), (14, 31), (17, 8), (17, 31) };
			HashSet<(int, int)> bannerSet = new HashSet<(int, int)>(bannerCells);
			_groupLayout = new (int Row, int Col, byte Role)[GroupSize];
			_groupLayout[0] = (-1, GroupColumns / 2, 1);
			int bannersPlaced = 0;
			for (int slot = 1; slot < GroupSize; slot++)
			{
				int row = slot / GroupColumns;
				int col = slot % GroupColumns;
				if (bannersPlaced < bannerCells.Length && bannerSet.Contains((row, col)))
				{
					_groupLayout[slot] = (row, col, 2);
					bannersPlaced++;
				}
				else _groupLayout[slot] = (row, col, (byte)0);
			}
		}

		/// <summary>Movement test: the first groups walk ~20 m sideways (impostors leave/rejoin their batch).</summary>
		private const int MoveTestGroups = 10;

		private void MoveSomeFakes()
		{
			if (_fakes.Count == 0) return;
			int stillWalking = 0;
			int invalid = 0;
			for (int i = 0; i < _fakes.Count; i++)
			{
				FakeAgent fake = _fakes[i];
				if (fake == null) continue;
				if (!fake.IsValid) invalid++;
				else if (fake.IsMoving) stillWalking++;
			}
			// Auto-run marches TOWARD the live camera (the crowd stays framed all along); the
			// manual PageUp test keeps the agent-relative sideways walk.
			Vec3 forward = _auto ? _spawnForward : (Mission.MainAgent?.LookDirection ?? new Vec3(0f, 1f, 0f));
			forward.z = 0f;
			forward = forward.LengthSquared > 0.0001f ? forward.NormalizedCopy() : new Vec3(0f, 1f, 0f);
			Vec3 direction = _auto ? forward : new Vec3(-forward.y, forward.x, 0f);
			int limit = Math.Min(MoveTestGroups * GroupSize, _fakes.Count);
			int moved = 0;
			for (int i = 0; i < limit; i++)
			{
				FakeAgent fake = _fakes[i];
				if (fake == null || !fake.IsValid) continue;
				// Logical position: a batched mover's Root entity is parked at its join position.
				Vec3 start = fake.Position;
				Vec3 destination = start + direction * 20f;
				fake.MoveTo(new MatrixFrame(Mat3.Identity, destination), followGround: true);
				moved++;
			}
			Log($"[AllianceBenchmark] {moved} fakes (first {MoveTestGroups} full groups) ordered to walk 20 m {(_auto ? "toward the camera" : "sideways")} (skipped {invalid} invalid, {stillWalking} still walking from a previous order).", LogLevel.Warning);
		}

		private const int PerRow = 100;
		/// <summary>Front rows spawn as Lod1 (real skeletons) for side-by-side comparison.</summary>
		private const int Lod1Rows = 2;
		private void SpawnBatch()
		{
			int end = Math.Min(_nextFakeIndex + FakesPerTick, FakeCount);
			for (int i = _nextFakeIndex; i < end; i++)
			{
				int group = i / GroupSize;
				int within = i % GroupSize;
				(int row, int col, byte role) = _groupLayout[within];
				// AUTO-RUN: heroes/banner bearers are skipped entirely - the army is 100% impostor
				// quads, nothing else can march or stand in front of the camera.
				if (_auto && role != 0) continue;
				ClassTrio trio = _spawnTrios[group % _spawnTrios.Count];
				AllianceData.CharacterDefinition character = role == 1 ? trio.Hero ?? trio.Troop
					: role == 2 ? trio.Banner ?? trio.Troop
					: trio.Troop;
				MatrixFrame frame = SpawnFrame(group, row, col);
				FakeAgent fake = new FakeAgent(Mission.Scene, frame, character, character.CultureId,
					name: $"bench_{i}_{character.Id}",
					// Heroes/banner bearers (and mounted units) have no impostor atlases - they stay
					// pinned skeletons in every mode; troops are pure impostors under AUTO-RUN.
					tier: role == 0 ? FakeAgent.FakeAgentTier.Lod2Impostor : FakeAgent.FakeAgentTier.Lod1SimpleSkeleton,
					register: false,
					autoTier: !_auto);
				if (!fake.IsValid)
				{
					fake.Despawn();
					continue;
				}
				fake.SetVisible(true);
				_fakes.Add(fake);
			}
			_nextFakeIndex = end;
			if (_nextFakeIndex < FakeCount) return;

			Log($"[AllianceBenchmark] {_fakes.Count}/{FakeCount} fakes spawned - settling {SettleDurationMs / 1000.0:0.#} s.", LogLevel.Warning);
			_phase = Phase.Settling;
			_phaseEnd = _clock.Elapsed.TotalMilliseconds + SettleDurationMs;
		}

		/// <summary>Block formation in front of the anchor, each fake facing it.</summary>
		private MatrixFrame SpawnFrame(int group, int row, int col)
		{
			const float Spacing = 1.5f;
			const float StartDistance = 5f;
			Vec3 right = new Vec3(-_spawnForward.y, _spawnForward.x, 0f);
			int line = group / GroupsPerLine;
			int groupInLine = group % GroupsPerLine;
			Vec3 pos = _spawnOrigin
				+ _spawnForward * (StartDistance + line * LineSpacing + row * Spacing)
				+ right * ((groupInLine - (GroupsPerLine - 1) * 0.5f) * GroupSpacing
					+ (col - (GroupColumns - 1) * 0.5f) * Spacing);
			try
			{
				if (Mission.Scene.HasTerrainHeightmap)
				{
					Mission.Scene.GetTerrainHeightAndNormal(pos.AsVec2, out float height, out _);
					pos.z = height;
				}
				else pos.z = _spawnOrigin.z;
			}
			catch
			{
				// Throws on scenes without usable terrain data.
				pos.z = _spawnOrigin.z;
			}
			Vec3 toAnchor = _spawnOrigin - pos;
			toAnchor.z = 0f;
			Mat3 rotation = Mat3.Identity;
			rotation.ApplyEulerAngles(new Vec3(0f, 0f, toAnchor.AsVec2.RotationInRadians));
			return new MatrixFrame(rotation, pos);
		}

		/// <summary>Auto-run: after the static measurement, arm the rigid mode, frame the camera on
		/// the moving groups and order the march. Screenshots at fixed offsets + diagnostics
		/// snapshots before/after make the run self-documenting for offline analysis.</summary>
		private void BeginAutoMarch(double nowMs)
		{
			_diagnosticsBeforeMarch = FakeImpostorBatch.GetDiagnostics();
			ForceRigidModeOn();
			SetMarchCamera();
			MoveSomeFakes();
			_frameMs.Clear();
			_marchShotsFired = 0;
			_phase = Phase.Marching;
			_phaseEnd = nowMs + MarchDurationMs;
			Log($"[AllianceBenchmark] AUTO-RUN: rigid march started (rigid mode {FakeImpostorBatch.RigidFormationMode}, {MarchDurationMs / 1000.0:0.#} s).", LogLevel.Warning);
		}

		private void ForceRigidModeOn()
		{
			if (FakeImpostorBatch.RigidFormationMode) return;
			if (!FakeImpostorBatch.RigidShaderAvailable)
			{
				Log("[AllianceBenchmark] AUTO-RUN: rigid mode unavailable (shader family did not resolve) - marching as the baseline instead.", LogLevel.Warning);
				return;
			}
			FakeImpostorBatch.RigidFormationMode = true;
			FakeImpostorBatch.NotifyRigidModeChanged();
		}

		private void SetMarchCamera()
		{
			try
			{
				if (ScreenManager.TopScreen is MissionScreen missionScreen && missionScreen.CombatCamera != null)
				{
					// Bird's-eye: 70 m above the crowd, looking straight down - trees cannot occlude,
					// the sideways march and the ground contact are measurable on every screenshot.
					Vec3 right = new Vec3(-_spawnForward.y, _spawnForward.x, 0f);
					Vec3 target = _spawnOrigin + right * 10f;
					Vec3 position = target + new Vec3(0f, 0f, 70f);
					missionScreen.CombatCamera.LookAt(position, target, _spawnForward);
				}
			}
			catch (Exception ex)
			{
				Log($"[AllianceBenchmark] AUTO-RUN camera framing failed ({ex.Message}) - screenshots keep the free camera.", LogLevel.Warning);
			}
		}

		private void TakeMarchScreenshot(string label)
		{
			try
			{
				string shotsDir = Path.Combine(AllianceBenchmarkLauncher.GetBenchmarkDir(), "shots");
				Directory.CreateDirectory(shotsDir);
				string file = Path.Combine(shotsDir, $"{label}_{DateTime.Now:HHmmssfff}.png");
				Utilities.TakeScreenshot(file);
				Log($"[AllianceBenchmark] AUTO-RUN screenshot: {file}", LogLevel.Warning);
			}
			catch (Exception ex)
			{
				Log($"[AllianceBenchmark] AUTO-RUN screenshot failed ({ex.Message}).", LogLevel.Warning);
			}
		}

		private void WriteMarchResults()
		{
			string diagnosticsAfter = FakeImpostorBatch.GetDiagnostics();
			Log($"[AllianceBenchmark] AUTO-RUN diagnostics before march: {_diagnosticsBeforeMarch}", LogLevel.Warning);
			Log($"[AllianceBenchmark] AUTO-RUN diagnostics after march: {diagnosticsAfter}", LogLevel.Warning);
			try
			{
				string benchmarkDir = AllianceBenchmarkLauncher.GetBenchmarkDir();
				Directory.CreateDirectory(benchmarkDir);
				if (_csvPath == null)
					_csvPath = Path.Combine(benchmarkDir, $"crowd_benchmark_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
				var sorted = _frameMs.OrderBy(f => f).ToList();
				int frames = sorted.Count;
				float fpsAvg = frames > 0 ? (float)(1000.0 / sorted.Average()) : 0;
				float p95 = frames > 0 ? sorted[(int)(0.95f * (frames - 1))] : 0;
				string row = string.Join(",",
					DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
					"march_rigid",
					_fakes.Count,
					0, 0, 0,
					0,
					fpsAvg.ToString("F2"),
					(frames > 0 ? sorted.Average() : 0).ToString("F2"),
					p95.ToString("F2"),
					(frames > 0 ? sorted[frames - 1] : 0).ToString("F2"));
				File.AppendAllText(_csvPath, row + "\n");
				Log($"[AllianceBenchmark] AUTO-RUN march results: {fpsAvg:F1} fps avg, p95 frame {p95:F1} ms. CSV: {_csvPath}", LogLevel.Warning);
				TakeMarchScreenshot("march_end");
			}
			catch (Exception ex)
			{
				Log($"[AllianceBenchmark] AUTO-RUN march results failed: {ex.Message}", LogLevel.Error);
			}
			_phase = Phase.AutoQuit;
			_phaseEnd = _clock.Elapsed.TotalMilliseconds + AutoQuitDelayMs;
		}

		private void DespawnCrowd(string reason)
		{
			for (int i = 0; i < _fakes.Count; i++) _fakes[i]?.Despawn();
			_fakes.Clear();
			// Re-arm: Delete must allow another Insert after a completed run.
			_nextFakeIndex = 0;
			_spawnTrios = null;
			_groupLayout = null;
			_phase = Phase.Idle;
			Log($"[AllianceBenchmark] crowd despawned ({reason}).", LogLevel.Warning);
		}

		private void WriteResults()
		{
			try
			{
				string benchmarkDir = AllianceBenchmarkLauncher.GetBenchmarkDir();
				Directory.CreateDirectory(benchmarkDir);
				if (_csvPath == null)
					_csvPath = Path.Combine(benchmarkDir, $"crowd_benchmark_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
				if (!File.Exists(_csvPath))
					File.AppendAllText(_csvPath, "time,label,fakes,lod0,lod1,lod2,failed,fps_avg,frame_ms_avg,frame_ms_p95,frame_ms_max\n");

				int lod0 = 0, lod1 = 0, lod2 = 0;
				for (int i = 0; i < _fakes.Count; i++)
				{
					switch (_fakes[i]?.Tier)
					{
						case FakeAgent.FakeAgentTier.Lod0FullVisuals: lod0++; break;
						case FakeAgent.FakeAgentTier.Lod1SimpleSkeleton: lod1++; break;
						case FakeAgent.FakeAgentTier.Lod2Impostor: lod2++; break;
					}
				}
				var sorted = _frameMs.OrderBy(f => f).ToList();
				int frames = sorted.Count;
				float fpsAvg = frames > 0 ? (float)(1000.0 / sorted.Average()) : 0;
				float p95 = frames > 0 ? sorted[(int)(0.95f * (frames - 1))] : 0;
				string row = string.Join(",",
					DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
					$"fakes{_fakes.Count}",
					_fakes.Count,
					lod0, lod1, lod2,
					0, // failed count is not tracked in v1
					fpsAvg.ToString("F2"),
					(frames > 0 ? sorted.Average() : 0).ToString("F2"),
					p95.ToString("F2"),
					(frames > 0 ? sorted[frames - 1] : 0).ToString("F2"));
				File.AppendAllText(_csvPath, row + "\n");
				Log($"[AllianceBenchmark] results: {_fakes.Count} fakes (lod0 {lod0} / lod1 {lod1} / lod2 {lod2}), {fpsAvg:F1} fps avg, p95 frame {p95:F1} ms. CSV: {_csvPath}", LogLevel.Warning);
				try
				{
					string shotsDir = Path.Combine(benchmarkDir, "shots");
					Directory.CreateDirectory(shotsDir);
					string file = Path.Combine(shotsDir, $"fakes{_fakes.Count}_{DateTime.Now:HHmmssfff}.png");
					Utilities.TakeScreenshot(file);
					Log($"[AllianceBenchmark] screenshot: {file}", LogLevel.Warning);
				}
				catch (Exception ex)
				{
					Log($"[AllianceBenchmark] screenshot failed ({ex.Message}).", LogLevel.Warning);
				}
			}
			catch (Exception ex)
			{
				Log($"[AllianceBenchmark] writing results failed: {ex.Message}", LogLevel.Error);
			}
		}
	}
}