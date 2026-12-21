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
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.CustomBattle;
using TaleWorlds.MountAndBlade.MissionSpawnHandlers;
using TaleWorlds.MountAndBlade.Missions.Handlers;
using TaleWorlds.MountAndBlade.Missions.MissionLogics;
using TaleWorlds.MountAndBlade.Source.Missions;
using TaleWorlds.MountAndBlade.Source.Missions.Handlers.Logic;
using TaleWorlds.MountAndBlade.View.Screens;
using TaleWorlds.ScreenSystem;
using Alliance.Common.Core.Utils;
using Alliance.Common.Core.FakeArmy;
using static Alliance.Common.Utilities.Logger;
using Path = System.IO.Path;

namespace Alliance.Editor.Benchmarking
{
	/// <summary>
	/// Custom-battle clone for benchmarking, mirroring the native NavalCustomGameManager/CustomGame
	/// pattern: standard MBGameManager loading flow over the native CustomGame game type (so the
	/// native custom battle types and our MP-content loading apply), then the troop selection
	/// state is BYPASSED - OnLoadFinished launches the mission directly.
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
			// Bypass: no troop selection state - straight to the scene.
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

		public static void StartBenchmarkMission()
		{
			try
			{
				Factions.Instance.RefreshAvailablecultures();

				// The player: the native custom-battle commander (regular CB troop with real face
				// DNA - the MP template "mp_character" has no regular troop class and its face
				// generation asserts). Armies are built from our MP characters (regular troops).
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

				// The player agent only spawns with the Player controller when the troop is
				// Game.Current.PlayerTroop (decompiled Mission troop spawn) - the naval clone sets
				// it in its StartGame the same way. Without it, deployment never sets
				// Mission.InitialPlayerAgent and SetupTeams asserts/NREs.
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

		/// <summary>Native pattern (NavalCustomBattleHelper.GetCustomBattleParties): culture banner
		/// for the combatant, the general + the rank troops (the general is the player character).</summary>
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

		/// <summary>Benchmark folder inside the deployed module (Modules/&lt;Module&gt;/Benchmarks):
		/// the assembly is deployed two levels below the module root (bin/Win64_Shipping_wEditor).
		/// CSV + screenshots live there.</summary>
		public static string GetBenchmarkDir()
		{
			string assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
			string moduleDir = Path.GetFullPath(Path.Combine(assemblyDir, "..", ".."));
			return Path.Combine(moduleDir, "Benchmarks");
		}
	}

	/// <summary>
	/// Copy of the native BannerlordMissions.OpenCustomBattleMission. The behavior list matches
	/// the native version - MissionFaceCacheView is deliberately NOT added here (the native view
	/// layer injects it; a duplicate would be rejected by "All(b => b.GetType() != ...)").
	/// The benchmark crowd behavior is added separately by
	/// SubModule.OnBeforeMissionBehaviorInitialize.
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
				// NOTE: no MissionFaceCacheView here - the native view layer already adds it to
				// missions (adding our own duplicates it: "All(b => b.GetType() != ...)").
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
		/// <summary>Spawns are spread over ticks to avoid freezing the host for the whole batch.</summary>
		private const int FakesPerTick = 500;
		private const double SettleDurationMs = 3000;
		private const double MeasureDurationMs = 5000;
		/// <summary>Cold-cache impostor generation streams one key at a time; a v15 atlas
		/// captures 4 views x 2 matte passes, so measuring before it finishes reports capture
		/// cost instead of steady-state crowd fps (the old 3 s settle was sized for cached v14
		/// textures).</summary>
		private const double TextureWaitTimeoutMs = 600000;
		private const double TextureSettleDurationMs = 1000;

		private readonly List<FakeAgent> _fakes = new List<FakeAgent>(FakeCount);
		private readonly Stopwatch _clock = Stopwatch.StartNew();
		private readonly List<float> _frameMs = new List<float>(4096);
		private readonly Stopwatch _frameWatch = Stopwatch.StartNew();
		private double _lastFrameRealMs;
		// Rolling perf line (Debug): separates fake simulation cost from render/batch cost.
		private readonly Stopwatch _tickWatch = new Stopwatch();
		private double _tickMsAccum;
		private double _tierMsAccum;
		private double _perfWindowStartMs;
		private int _perfFrames;
		private Phase _phase; // Idle
		private double _phaseEnd;
		private string _csvPath;
		// Spawn batch state (only meaningful during Spawning).
		private int _nextFakeIndex;
			private List<ClassTrio> _spawnTrios;
		private (int Row, int Col, byte Role)[] _groupLayout;

		/// <summary>One MP class division's characters, grouped in the benchmark from the
		/// shared id prefix of the native naming (…_troop / …_hero / …_banner_bearer).</summary>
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
		/// <summary>Cold-cache texture streaming gate (see <see cref="TextureWaitTimeoutMs"/>).</summary>
		private bool _waitingTexturesLogged;
		private double _textureSettleUntilMs;

		private enum Phase { Idle, Spawning, Settling, Measuring, Done }

		public override MissionBehaviorType BehaviorType => MissionBehaviorType.Other;

		public override void OnBehaviorInitialize()
		{
			base.OnBehaviorInitialize();
			Log($"[AllianceBenchmark] mission behavior ready. Benchmark dir: {AllianceBenchmarkLauncher.GetBenchmarkDir()}. Insert = spawn crowd, Delete = despawn, PageUp = move impostors, F2 = auto LOD toggle.", LogLevel.Warning);
		}

		public override void OnRemoveBehavior()
		{
			base.OnRemoveBehavior();
			// Mission ending: despawn the crowd while the scene is still alive (batch entities
			// must not outlive their scene - native assert on the next mission) and release the
			// impostor caches (runtime textures die with the scene).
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

		/// <summary>Sampled visibility census: texture-pending / hidden-individual impostor
		/// counts, tracking the PEAKS across the perf window (the per-window snapshot missed
		/// the transient invisible states).</summary>
		private void SampleVisibilityCensus()
		{
			int texPending = 0, hiddenIndividual = 0;
			for (int i = 0; i < _fakes.Count; i++)
			{
				FakeAgent fake = _fakes[i];
				if (fake == null || fake.Tier != FakeAgent.FakeAgentTier.Lod2Impostor) continue;
				if (fake.IsImpostorTexturePending) texPending++;
				if (fake.IsImpostorHiddenWhileIndividual) hiddenIndividual++;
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
			if (frameMs > 0 && frameMs < 1000 && _phase == Phase.Measuring) _frameMs.Add(frameMs);

			// Sampled visibility census: the per-window snapshot missed the TRANSIENT
			// invisible states (the mover invisibility happens between windows) - sample
			// every 5th frame and track the peaks for the perf line.
			if (++_censusFrameCounter % 5 == 0) SampleVisibilityCensus();

			// Tick the crowd each frame: Lod2 billboards must yaw toward the actual render camera,
			// especially while verifying the atlas side/rear views with the free camera. Fall
			// back to the main agent when the mission screen is not up yet.
			Vec3 cameraOrigin = GetCameraOrigin();
			// The batch ticker runs from the host's application tick, outside this behavior:
			// publish the camera so merged impostors re-aim when the player walks around them.
			FakeImpostorBatch.LastTickCameraOrigin = cameraOrigin;
			_tickWatch.Restart();
			for (int i = 0; i < _fakes.Count; i++) _fakes[i]?.TickOnce(dt, cameraOrigin);
			_tickMsAccum += _tickWatch.Elapsed.TotalMilliseconds;
			// Dynamic LOD: nearest fakes get real skeletons (Lod1), the rest stay billboards.
			// Explicit list: benchmark fakes are not registered in FakeAgent's global ticker.
			if (Input.IsKeyPressed(InputKey.F2))
			{
				_autoTierEnabled = !_autoTierEnabled;
				if (!_autoTierEnabled) FakeAgentTierManager.CancelPendingTierChanges();
				Log($"[AllianceBenchmark] automatic LOD {(_autoTierEnabled ? "ON" : "OFF")}.", LogLevel.Warning);
			}
			_tickWatch.Restart();
			if (_autoTierEnabled) FakeAgentTierManager.UpdateTiers(dt, cameraOrigin, _fakes, GetCameraForward());
			_tierMsAccum += _tickWatch.Elapsed.TotalMilliseconds;
			LogPerfWindow(nowMs);

			if (Input.IsKeyPressed(InputKey.Insert) && _phase == Phase.Idle) StartCrowd();
			if (Input.IsKeyPressed(InputKey.PageUp)) MoveSomeFakes();
			if (Input.IsKeyPressed(InputKey.Delete)) DespawnCrowd("manual");

			if (_phase == Phase.Spawning) SpawnBatch();
			else if (_phase == Phase.Settling && nowMs >= _phaseEnd)
			{
				// Wait for cold-cache impostor textures before measuring: generation streams one
				// key at a time and a v2 atlas captures 8 views x 17 poses x 2 passes (272
				// renders) per key - Measuring during it reports texture capture/streaming cost,
				// not the steady-state crowd.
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
			}
		}

		/// <summary>Origin of the camera that actually renders the frame. The free/editor camera
		/// is not the main agent, and using the agent position for the atlas view choice made
		/// side/rear verification misleading (the quads kept facing the agent, not the viewer).</summary>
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

		/// <summary>Rolling simulation/render split for the log (Debug, ~10 s at 150 fps). The
		/// average frame time includes rendering and the host-driven batch rebuilds; the two
		/// timed columns cover only the benchmark's own fake tick and tier update.</summary>
		private void LogPerfWindow(double nowMs)
		{
			_perfFrames++;
			if (_perfWindowStartMs <= 0) _perfWindowStartMs = nowMs;
			if (_perfFrames < 1800) return;
			double windowMs = nowMs - _perfWindowStartMs;
			double avgFps = windowMs > 0 ? _perfFrames * 1000.0 / windowMs : 0;
			int lod0 = 0, lod1 = 0, lod2 = 0, moving = 0, hiddenL1 = 0, hiddenL2 = 0, hiddenIndividual = 0, stalePosL1 = 0, stalePosL2 = 0, texPending = 0;
			int peakTexPending = _peakTexPending, peakHiddenIndividual = _peakHiddenIndividual;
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
			if (_fakes.Count > 0)
			{
				Log($"[AllianceBenchmark] perf: {avgFps:0.0} fps avg, {_fakes.Count} fakes (lod0 {lod0} / lod1 {lod1} / lod2 {lod2}, moving {moving}, HIDDEN l1 {hiddenL1} / l2 {hiddenL2} (indiv {hiddenIndividual}), TEX-PENDING l2 {texPending} (peak {peakTexPending}), STALE-POS l1 {stalePosL1} / l2 {stalePosL2}), fake tick {_tickMsAccum / _perfFrames:0.000} ms/frame, tier update {_tierMsAccum / _perfFrames:0.000} ms/frame (queued {FakeAgentTierManager.PendingTierChangeCount}), cache tick {FakeImpostorCache.LastTickCostMs:0.000} ms, impostor pivot {FakeAgent.PivotTotalMs:0.000} ms, switches {FakeAgent.PromoteCount}p/{FakeAgent.DemoteCount}d @ {FakeAgent.AvgPromoteMs:0.00}/{FakeAgent.AvgDemoteMs:0.00} ms {FakeAgent.GetTierSwitchBreakdown()}, {FakeAgent.GetLod1PoolDiagnostics()}, {FakeAgent.GetLod1CreateBreakdown()}, phase {_phase}; {FakeImpostorBatch.GetDiagnostics()}.", LogLevel.Debug);
			}
			_perfFrames = 0;
			_tickMsAccum = 0;
			_tierMsAccum = 0;
			_peakTexPending = 0;
			_peakHiddenIndividual = 0;
			FakeAgent.ResetTierSwitchStats();
			FakeAgent.ResetLod1PoolDiagnostics();
			FakeAgent.ResetLod1CreateBreakdown();
			FakeAgent.ResetPivotTotal();
			_perfWindowStartMs = nowMs;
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
			_spawnOrigin = Mission.MainAgent?.Position ?? Vec3.Zero;
			_spawnForward = Mission.MainAgent?.LookDirection ?? new Vec3(0f, 1f, 0f);
			_spawnForward.z = 0f;
			_spawnForward = _spawnForward.NormalizedCopy();
			_nextFakeIndex = 0;
			_waitingTexturesLogged = false;
			_textureSettleUntilMs = 0;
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

		/// <summary>Slot map of one group (1000 fakes): troops fill the 40x25 block row-major,
		/// the hero stands one rank ahead of the front row (centered), 10 banner bearers are
		/// spread through the block. Role: 0 troop, 1 hero, 2 banner bearer.</summary>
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

		/// <summary>Movement test: orders the first groups (full blocks, every tier) to walk
		/// ~20 m sideways. Moving impostors leave their batch, billboard individually and
		/// rejoin on arrival - watch for orientation pops, texture size changes, lost quads,
		/// and ground following (trolls must not end up floating).</summary>
		private const int MoveTestGroups = 10;

		private void MoveSomeFakes()
		{
			if (_fakes.Count == 0) return;
			// Diagnostics: how many fakes the previous order left still walking (stranded?),
			// and how many are invalid and thus excluded from this one.
			int stillWalking = 0;
			int invalid = 0;
			for (int i = 0; i < _fakes.Count; i++)
			{
				FakeAgent fake = _fakes[i];
				if (fake == null) continue;
				if (!fake.IsValid) invalid++;
				else if (fake.IsMoving) stillWalking++;
			}
			Vec3 forward = Mission.MainAgent?.LookDirection ?? new Vec3(0f, 1f, 0f);
			forward.z = 0f;
			forward = forward.LengthSquared > 0.0001f ? forward.NormalizedCopy() : new Vec3(0f, 1f, 0f);
			Vec3 right = new Vec3(-forward.y, forward.x, 0f);
			int limit = Math.Min(MoveTestGroups * GroupSize, _fakes.Count);
			int moved = 0;
			for (int i = 0; i < limit; i++)
			{
				FakeAgent fake = _fakes[i];
				if (fake == null || !fake.IsValid) continue;
				Vec3 start = fake.Root.GlobalPosition;
				Vec3 destination = start + right * 20f;
				fake.MoveTo(new MatrixFrame(Mat3.Identity, destination), followGround: true);
				moved++;
			}
			Log($"[AllianceBenchmark] {moved} fakes (first {MoveTestGroups} full groups) ordered to walk 20 m sideways (skipped {invalid} invalid, {stillWalking} still walking from a previous order).", LogLevel.Warning);
		}

		/// <summary>Spawns the next FakesPerTick fakes; moves to Settling when done.</summary>
		private const int PerRow = 100;
		/// <summary>Front rows spawned as Lod1 (real skeletons) for side-by-side comparison with
		/// the Lod2 billboards behind them; same character down each column.</summary>
		private const int Lod1Rows = 2;
		private void SpawnBatch()
		{
			int end = Math.Min(_nextFakeIndex + FakesPerTick, FakeCount);
			for (int i = _nextFakeIndex; i < end; i++)
			{
				int group = i / GroupSize;
				int within = i % GroupSize;
				(int row, int col, byte role) = _groupLayout[within];
				ClassTrio trio = _spawnTrios[group % _spawnTrios.Count];
				AllianceData.CharacterDefinition character = role == 1 ? trio.Hero ?? trio.Troop
					: role == 2 ? trio.Banner ?? trio.Troop
					: trio.Troop;
				MatrixFrame frame = SpawnFrame(group, row, col);
				FakeAgent fake = new FakeAgent(Mission.Scene, frame, character, character.CultureId,
					name: $"bench_{i}_{character.Id}",
					// Troops spawn as billboards (auto-tier places them); heroes/banner bearers
					// spawn as skeletons - the tier manager pins them to LOD1.
					tier: role == 0 ? FakeAgent.FakeAgentTier.Lod2Impostor : FakeAgent.FakeAgentTier.Lod1SimpleSkeleton,
					register: false,
					autoTier: true);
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

		/// <summary>Block formation in front of the anchor, each fake facing it (ground-following
		/// when the scene has a heightmap). Groups of 1000 stand in two lines of 10.</summary>
		private MatrixFrame SpawnFrame(int group, int row, int col)
		{
			// 40-wide blocks at 1.5 m: each group is a ~60 x 37 m block.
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
				// Native call can throw on scenes without usable terrain data - fall back to the anchor height.
				pos.z = _spawnOrigin.z;
			}
			Vec3 toAnchor = _spawnOrigin - pos;
			toAnchor.z = 0f;
			Mat3 rotation = Mat3.Identity;
			rotation.ApplyEulerAngles(new Vec3(0f, 0f, toAnchor.AsVec2.RotationInRadians));
			return new MatrixFrame(rotation, pos);
		}

		private void DespawnCrowd(string reason)
		{
			for (int i = 0; i < _fakes.Count; i++) _fakes[i]?.Despawn();
			_fakes.Clear();
			// Always re-arm: a completed run ends in Done and Delete must allow another Insert.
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