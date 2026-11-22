using Alliance.Common.Core.Utils;
using Alliance.Common.GameModes.Story.Actions;
using Alliance.Common.GameModes.Story.Conditions;
using Alliance.Common.GameModes.Story.Functions;
using Alliance.Common.GameModes.Story.Models;
using Alliance.Common.GameModes.Story.Objectives;
using Alliance.Common.Extensions.Cinematics.Models;
using Alliance.Common.Extensions.Cinematics.Models.Tracks;
using System.Collections.Generic;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using static Alliance.Common.GameModes.Story.Conditions.Condition;
using static Alliance.Common.GameModes.Story.Utilities.ScenarioData;
using static TaleWorlds.MountAndBlade.MultiplayerOptions;
using static TaleWorlds.MountAndBlade.ArrangementOrder;

namespace Alliance.Common.GameModes.Story.Scenarios
{
	/// <summary>
	/// Example scenarios for testing and demonstration purposes.	
	/// </summary>
	public class ExampleScenarios
	{
		private const string DemoMapId = "alliance_demo_map";

		// Characters used by the demo (native troops).
		private const string VlandiaTroop = "mp_heavy_infantry_vlandia_troop";
		private const string EmpireTroop = "mp_heavy_infantry_empire_troop";
		// Horde troops (act 2): the losers return as basic recruits, a tier below act 1's troops.
		private const string HordeVlandiaTroop = "mp_light_infantry_vlandia_hero";
		private const string HordeEmpireTroop = "mp_skirmisher_empire_hero";

		private const string SiegeEngineTag = "demo_siege_engine";
		private const int SiegeEngineCount = 9;
		private const string FireworksObjectId = "fireworks";

		// Names of the scenario variables shared between acts (declared in DemoScenario.Variables).
		private const string VarChampionsAreAttackers = "champions_are_attackers";
		private const string VarLivesAttacker = "lives_attacker";
		private const string VarLivesDefender = "lives_defender";
		private const string VarWinnerSideName = "winner_side_name";
		private const string VarAttackersWin = "attackers_win";
		private const string VarDefendersWin = "defenders_win";
		// Set to true by act 1's victory actions: gates the end-of-battle cleanup events and
		// stops the reinforcement waves during the result screen and the closing cinematic.
		private const string VarFightOver = "fight_over";
		// Set to true right before the act-1-end cinematic plays: the cleanup events (destroy
		// the defeated, regroup the victors) then fire during its black screen, hidden.
		private const string VarCleanupNow = "cleanup_started";
		// Act 2 role labels ("champions" / "endless horde"), used by the act 2 objectives.
		private const string VarAttackerRole = "attacker_role";
		private const string VarDefenderRole = "defender_role";

		/// <summary>
		/// Simple demonstration scenario running on the Alliance demo hub map (alliance_demo_map).
		/// Three acts showcasing the scenario and cinematic systems:
		/// - Act 1: two squads with bot waves fight in the amphitheater outer ring (the map's
		///   script-protected combat area); the act winner is recorded in scenario variables.
		/// - Act 2: asymmetric rematch driven by those variables - the winner side gets one team
		///   life and regroups at the ring center, the loser side respawns endlessly as basic
		///   troops from the ring edge; the winner side must hold out for 5 minutes.
		/// - Act 3: everyone is teleported to the amphitheater for a fireworks show driven by the
		///   map's own device, with a closing cinematic staging the players dancing.
		/// The scenario carries a deterministic Id ("Demo") so the generated file stays stable
		/// across launches and external references (votes, actions) keep resolving to the same scenario.
		/// </summary>
		public static Scenario DemoScenario()
		{
			Scenario scenario = new Scenario(
				name: new LocalizedString("Demo"),
				desc: new LocalizedString("Guided tour of the Alliance demo hub: skirmish, asymmetric rematch and fireworks."));

			// Deterministic Id: the file is regenerated from this method on every launch.
			scenario.Id = "Demo";

			scenario.Variables.Add(new ScenarioVariable(VarChampionsAreAttackers, VariableType.Bool, "false"));
			scenario.Variables.Add(new ScenarioVariable(VarLivesAttacker, VariableType.Int, "999"));
			scenario.Variables.Add(new ScenarioVariable(VarLivesDefender, VariableType.Int, "999"));
			scenario.Variables.Add(new ScenarioVariable(VarWinnerSideName, VariableType.String, ""));
			scenario.Variables.Add(new ScenarioVariable(VarAttackersWin, VariableType.Bool, "false"));
			scenario.Variables.Add(new ScenarioVariable(VarDefendersWin, VariableType.Bool, "false"));
			scenario.Variables.Add(new ScenarioVariable(VarFightOver, VariableType.Bool, "false"));
			scenario.Variables.Add(new ScenarioVariable(VarCleanupNow, VariableType.Bool, "false"));
			scenario.Variables.Add(new ScenarioVariable(VarAttackerRole, VariableType.String, ""));
			scenario.Variables.Add(new ScenarioVariable(VarDefenderRole, VariableType.String, ""));

			scenario.Cinematics.Add(BuildIntroCinematic());
			scenario.Cinematics.Add(BuildVictoryCinematic());
			scenario.Cinematics.Add(BuildOutroCinematic());

			scenario.Acts.Add(BuildRingSkirmishAct());
			scenario.Acts.Add(BuildHordeAct());
			scenario.Acts.Add(BuildFireworksAct());

			return scenario;
		}

		// ------------------------------------------------------------------------------- act 1 ---

		/// <summary>Act 1: the two player teams fight in the amphitheater outer ring, each fed by
		/// continuous bot waves (kept under a per-side population cap by expression conditions).
		/// Objectives are kill-count based, so the act cannot be won instantly when a side has no
		/// players (e.g. playing alone - the waves guarantee enemies exist). Teams spawn in their
		/// own spot of the ring, facing each other; bots hold their line while the intro cinematic
		/// plays, then charge when it ends. On completion, the winner side is recorded in scenario
		/// variables to drive the asymmetric rematch.</summary>
		private static Act BuildRingSkirmishAct()
		{
			ScenarioGameModeSettings settings = new ScenarioGameModeSettings();
			settings.TWOptions[OptionType.Map] = DemoMapId;
			settings.TWOptions[OptionType.CultureTeam1] = "empire"; // Attacker
			settings.TWOptions[OptionType.CultureTeam2] = "vlandia"; // Defender
			settings.TWOptions[OptionType.RoundPreparationTimeLimit] = 20;
			settings.TWOptions[OptionType.RoundTimeLimit] = 600;
			// Team-kill (friendly fire) on: Teammates take 50% melee and ranged damage.
			settings.TWOptions[OptionType.FriendlyFireDamageMeleeFriendPercent] = 50;
			settings.TWOptions[OptionType.FriendlyFireDamageRangedFriendPercent] = 50;
			// No native bots: the choreography (hold formations, waves) is the only bot source.
			// The native spawner would flood the arena with unchoreographed bots that charge
			// during the intro cinematic instead of holding the staged formations.
			settings.TWOptions[OptionType.NumberOfBotsTeam1] = 0;
			settings.TWOptions[OptionType.NumberOfBotsTeam2] = 0;

			SpawnLogic spawnLogic = BuildSpawnLogic(maxLives: 3, introCinematic: "demo_intro");
			// Players spawn (and respawn) at their team's hold spot, among the staged formation,
			// not on the regular ring spots which sit between the two hold lines.
			ConfigureZoneSpawning(spawnLogic, "hold_center", "hold_edge");

			Act act = new Act(
				name: new LocalizedString("The ring skirmish"),
				desc: new LocalizedString("Empire and Vlandia squads clash around the amphitheater. Waves keep the fight going."),
				loadMap: true,
				mapId: DemoMapId,
				actSettings: settings,
				spawnLogic: spawnLogic,
				victoryLogic: ChainToRematch());

			// The ring: the hub map's script-protected combat area (agents are mortal there).
			act.Zones.Add(NamedZone("combat_ring", 698.80f, 1282.34f, 78.06f, 34.4f));
			// Facing sub-spots on opposite sides of the ring, one per team.
			act.Zones.Add(NamedZone("ring_center", 698.80f, 1282.34f, 78.06f, 8f));
			act.Zones.Add(NamedZone("ring_edge", 723.80f, 1282.34f, 78.06f, 8f));
			// Intro-only hold spots on opposite sides of the ring, far enough apart that the
			// Stop-order lines can't reach each other during the cinematic.
			act.Zones.Add(NamedZone("hold_center", 680.80f, 1282.34f, 78.06f, 5f));
			act.Zones.Add(NamedZone("hold_edge", 716.80f, 1282.34f, 78.06f, 5f));

			ValueSource<int> defendersAlive = new FunctionCall<int>(new CountOfFunction
			{
				List = new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Anywhere = true, Side = SideType.Defender })
			});
			ValueSource<int> attackersAlive = new FunctionCall<int>(new CountOfFunction
			{
				List = new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Anywhere = true, Side = SideType.Attacker })
			});

			act.Objectives.Add(new Objective(
				BattleSideEnum.Attacker,
				new LocalizedString("Slay 20 Vlandians"),
				new LocalizedString(""),
				true, false,
				new KillCountCondition(SideType.Defender, 20),
				new List<ProgressElement> { new TextElement(new LocalizedString("Vlandians standing: {0}"), new IntValue(defendersAlive)) }));
			act.Objectives.Add(new Objective(
				BattleSideEnum.Defender,
				new LocalizedString("Slay 20 Imperials"),
				new LocalizedString(""),
				true, false,
				new KillCountCondition(SideType.Attacker, 20),
				new List<ProgressElement> { new TextElement(new LocalizedString("Imperials standing: {0}"), new IntValue(attackersAlive)) }));

			// Initial formations: both lines spawn during the intro cinematic in a shield wall,
			// holding their ground on the pushed-apart intro spots and facing each other; the
			// release event gives the charge order when it ends.
			act.ConditionalActions.Add(BuildHoldFormationEvent(BattleSideEnum.Attacker, EmpireTroop, 6, "hold_center", "hold_edge", 2f));
			act.ConditionalActions.Add(BuildHoldFormationEvent(BattleSideEnum.Defender, VlandiaTroop, 6, "hold_edge", "hold_center", 2f));
			// Remove the map's siege engines (mangonels + ballistas on the wall): the bots pathfind to them instead of fighting
			var disableSiegeEngines = new ScriptedEvent
			{
				Name = "Disable siege engines",
				Conditions = { new TimerCondition { WaitTime = 1f, TypeOfTimer = TimerCondition.TimerType.TriggerOnce } }
			};
			// One delete per siege engine (2 mangonels + 7 ballistas): each delete re-resolves the
			// first remaining tagged entity, so the full set is removed in order.
			for (int i = 0; i < SiegeEngineCount; i++)
			{
				disableSiegeEngines.Actions.Add(new DeleteEntityAction
				{
					Entity = new FunctionCall<WeakGameEntity>(new FirstEntityOfFunction
					{
						Entities = new FunctionCall<List<WeakGameEntity>>(new GetEntitiesByTagFunction { Tag = new LiteralValue<string>(SiegeEngineTag) })
					})
				});
			}
			act.ConditionalActions.Add(disableSiegeEngines);
			act.ConditionalActions.Add(new ScriptedEvent
			{
				Name = "Release the formations",
				Conditions = { new TimerCondition { WaitTime = 15f, TypeOfTimer = TimerCondition.TimerType.TriggerOnce } },
				Actions =
				{
					new SetFormationOrderAction { Side = BattleSideEnum.Attacker, Formation = FormationClass.Infantry, MoveOrder = Condition.MoveOrderType.Charge },
					new SetFormationOrderAction { Side = BattleSideEnum.Defender, Formation = FormationClass.Infantry, MoveOrder = Condition.MoveOrderType.Charge }
				}
			});
			// Continuous bot waves, spawned right at their team's hold spot (reinforcements join
			// the line). Waves only top the side up when it dropped BELOW its initial size (no
			// reinforcement spawns while everyone is still standing), and stop once the act is won.
			act.ConditionalActions.Add(BuildWaveEvent("Imperial waves", BattleSideEnum.Attacker, EmpireTroop, 6, "hold_center"));
			act.ConditionalActions.Add(BuildWaveEvent("Vlandian waves", BattleSideEnum.Defender, VlandiaTroop, 6, "hold_edge"));

			// End-of-battle cleanup, gated on cleanup_started: fires during the act-1-end
			// cinematic's black screen - destroy the defeated side, then regroup the victors
			// at the arena center in a healed circle formation, ready for act 2.
			act.ConditionalActions.Add(new ScriptedEvent
			{
				Name = "Act end - destroy the defeated",
				OneTimeOnly = true,
				RefreshDelay = 0.5f,
				Conditions =
				{
					new TimerCondition { WaitTime = 1f, TypeOfTimer = TimerCondition.TimerType.TriggerAlways },
					new ExpressionCondition { Value = new VariableValue<bool> { VariableName = VarCleanupNow } }
				},
				Actions =
				{
					new IfElseAction
					{
						Condition = { new ExpressionCondition { Value = new VariableValue<bool> { VariableName = VarChampionsAreAttackers } } },
						ActionIfTrue = { new DamageAgentAction { Who = new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Anywhere = true, Side = SideType.Defender }), Damage = new LiteralValue<int>(500) } },
						ActionIfFalse = { new DamageAgentAction { Who = new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Anywhere = true, Side = SideType.Attacker }), Damage = new LiteralValue<int>(500) } }
					}
				}
			});
			act.ConditionalActions.Add(new ScriptedEvent
			{
				Name = "Act end - regroup the victors",
				OneTimeOnly = true,
				RefreshDelay = 0.5f,
				Conditions =
				{
					new TimerCondition { WaitTime = 2f, TypeOfTimer = TimerCondition.TimerType.TriggerAlways },
					new ExpressionCondition { Value = new VariableValue<bool> { VariableName = VarCleanupNow } }
				},
				Actions =
				{
					new IfElseAction
					{
						Condition = { new ExpressionCondition { Value = new VariableValue<bool> { VariableName = VarChampionsAreAttackers } } },
						ActionIfTrue = { new TeleportAgentAction { Who = new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Anywhere = true, Side = SideType.Attacker }), Destination = ZoneRef("ring_center") } },
						ActionIfFalse = { new TeleportAgentAction { Who = new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Anywhere = true, Side = SideType.Defender }), Destination = ZoneRef("ring_center") } }
					},
					new IfElseAction
					{
						Condition = { new ExpressionCondition { Value = new VariableValue<bool> { VariableName = VarChampionsAreAttackers } } },
						ActionIfTrue = { new HealAgentAction { Who = new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Anywhere = true, Side = SideType.Attacker }) } },
						ActionIfFalse = { new HealAgentAction { Who = new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Anywhere = true, Side = SideType.Defender }) } }
					},
					new IfElseAction
					{
						Condition = { new ExpressionCondition { Value = new VariableValue<bool> { VariableName = VarChampionsAreAttackers } } },
						ActionIfTrue = { new SetFormationOrderAction { Side = BattleSideEnum.Attacker, Formation = FormationClass.Infantry, MoveOrder = Condition.MoveOrderType.Move, Direction = ZoneRef("ring_center"), Disposition = ArrangementOrderEnum.Circle } },
						ActionIfFalse = { new SetFormationOrderAction { Side = BattleSideEnum.Defender, Formation = FormationClass.Infantry, MoveOrder = Condition.MoveOrderType.Move, Direction = ZoneRef("ring_center"), Disposition = ArrangementOrderEnum.Circle } }
					}
				}
			});

			return act;
		}

		// ------------------------------------------------------------------------------- act 2 ---

		/// <summary>Act 2: asymmetric rematch driven by the scenario variables set in act 1.
		/// The winner side keeps its character, regroups at the ring center and gets a single team
		/// life; the loser side respawns endlessly as basic troops from the ring edge. The winner
		/// side must hold out for 5 minutes to win the act - if the champions get wiped, the other
		/// team claims victory.</summary>
		private static Act BuildHordeAct()
		{
			ScenarioGameModeSettings settings = new ScenarioGameModeSettings();
			settings.TWOptions[OptionType.Map] = DemoMapId;
			settings.TWOptions[OptionType.CultureTeam1] = "empire";
			settings.TWOptions[OptionType.CultureTeam2] = "vlandia";
			settings.TWOptions[OptionType.RoundPreparationTimeLimit] = 20;
			settings.TWOptions[OptionType.RoundTimeLimit] = 900;
			// Team-kill (friendly fire) on: Teammates take 50% melee and ranged damage.
			settings.TWOptions[OptionType.FriendlyFireDamageMeleeFriendPercent] = 50;
			settings.TWOptions[OptionType.FriendlyFireDamageRangedFriendPercent] = 50;
			// No native bots here either: the horde is driven by the scripted wave events.
			settings.TWOptions[OptionType.NumberOfBotsTeam1] = 0;
			settings.TWOptions[OptionType.NumberOfBotsTeam2] = 0;

			// Per-side lives come from the scenario variables set by act 1's victory actions.
			SpawnLogic spawnLogic = BuildSpawnLogic(maxLives: 0);
			spawnLogic.MaxLivesAttacker = new VariableValue<int> { VariableName = VarLivesAttacker };
			spawnLogic.MaxLivesDefender = new VariableValue<int> { VariableName = VarLivesDefender };
			// Role-aware spawn zones, resolved at spawn time: the champion side (whichever team
			// it is) gathers at the arena center with the act 1 winners, the horde pours from
			// the arena edge. Applies to initial spawns AND respawns.
			spawnLogic.LocationStrategyAttacker = LocationStrategy.Zones;
			spawnLogic.LocationStrategyDefender = LocationStrategy.Zones;
			spawnLogic.RespawnLocationStrategyAttacker = LocationStrategy.Zones;
			spawnLogic.RespawnLocationStrategyDefender = LocationStrategy.Zones;
			spawnLogic.AttackerSpawnZones.Add(new FunctionCall<Zone>(new ConditionalZoneFunction
			{
				Condition = new VariableValue<bool> { VariableName = VarChampionsAreAttackers },
				TrueZone = ZoneRef("ring_center"),
				FalseZone = ZoneRef("ring_edge")
			}));
			spawnLogic.DefenderSpawnZones.Add(new FunctionCall<Zone>(new ConditionalZoneFunction
			{
				Condition = new VariableValue<bool> { VariableName = VarChampionsAreAttackers },
				TrueZone = ZoneRef("ring_edge"),
				FalseZone = ZoneRef("ring_center")
			}));

			Act act = new Act(
				name: new LocalizedString("The horde"),
				desc: new LocalizedString("The winners hold the arena center with a single life; the losers return as an endless horde of recruits."),
				loadMap: false,
				mapId: DemoMapId,
				actSettings: settings,
				spawnLogic: spawnLogic,
				victoryLogic: ChainToAct(3));

			act.Zones.Add(NamedZone("combat_ring", 698.80f, 1282.34f, 78.06f, 34.4f));
			act.Zones.Add(NamedZone("ring_center", 698.80f, 1282.34f, 78.06f, 8f));
			act.Zones.Add(NamedZone("ring_edge", 723.80f, 1282.34f, 78.06f, 8f));

			// The horde keeps pouring on the loser side's spot, but only on that side (the side
			// that lost act 1 - resolved through the scenario variables). One event per possible
			// champion side, mirroring BuildWipeEvent.
			act.ConditionalActions.Add(BuildHordeWaveEvent(BattleSideEnum.Attacker));
			act.ConditionalActions.Add(BuildHordeWaveEvent(BattleSideEnum.Defender));

			// Keep the AI champions holding the circle at the arena center instead of chasing
			// the horde across the arena: a move order back to the center in circle arrangement
			// re-forms the ring whenever the horde pushes the champions out of it (players keep
			// their agency, the order guides them).
			act.ConditionalActions.Add(new ScriptedEvent
			{
				Name = "Champions hold the circle",
				RefreshDelay = 10f,
				Conditions = { new TimerCondition { WaitTime = 8f, TypeOfTimer = TimerCondition.TimerType.TriggerAlways } },
				Actions =
				{
					new IfElseAction
					{
						Condition = { new ExpressionCondition { Value = new VariableValue<bool> { VariableName = VarChampionsAreAttackers } } },
						ActionIfTrue = { new SetFormationOrderAction { Side = BattleSideEnum.Attacker, Formation = FormationClass.Infantry, MoveOrder = Condition.MoveOrderType.Move, Direction = ZoneRef("ring_center"), Disposition = ArrangementOrderEnum.Circle } },
						ActionIfFalse = { new SetFormationOrderAction { Side = BattleSideEnum.Defender, Formation = FormationClass.Infantry, MoveOrder = Condition.MoveOrderType.Move, Direction = ZoneRef("ring_center"), Disposition = ArrangementOrderEnum.Circle } }
					}
				}
			});

			// The champions get wiped: the other team wins (one event per possible champion side).
			// Each sets the winning side's variable AND clears the champions' one, so exactly one
			// victory variable can be true at a time.
			act.ConditionalActions.Add(BuildWipeEvent(BattleSideEnum.Attacker));
			act.ConditionalActions.Add(BuildWipeEvent(BattleSideEnum.Defender));

			ValueSource<int> hordeAlive = new FunctionCall<int>(new CountOfFunction
			{
				// Side left to All: the horde can be either team depending on who won act 1.
				List = new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Anywhere = true, Target = TargetType.Bots })
			});

			// The 5-minute clock: whichever side is recorded as the act 1 winner wins act 2.
			// Gated on "no side decided yet" so a wipe decision can't be overridden afterwards.
			act.ConditionalActions.Add(new ScriptedEvent
			{
				Name = "Assault clock",
				RefreshDelay = 3f,
				Conditions =
				{
					new TimerCondition { WaitTime = 300f, TypeOfTimer = TimerCondition.TimerType.TriggerAlways },
					new ExpressionCondition
					{
						Value = new FunctionCall<bool>(new NotFunction
						{
							Value = new FunctionCall<bool>(new OrFunction
							{
								Left = new VariableValue<bool> { VariableName = VarAttackersWin },
								Right = new VariableValue<bool> { VariableName = VarDefendersWin }
							})
						})
					}
				},
				Actions =
				{
					new IfElseAction
					{
						Condition = { new ExpressionCondition { Value = new VariableValue<bool> { VariableName = VarChampionsAreAttackers } } },
						ActionIfTrue =
						{
							new SetGlobalVariableAction { VariableName = VarAttackersWin, Value = new LiteralValue<bool>(true) },
							new SetGlobalVariableAction { VariableName = VarDefendersWin, Value = new LiteralValue<bool>(false) }
						},
						ActionIfFalse =
						{
							new SetGlobalVariableAction { VariableName = VarDefendersWin, Value = new LiteralValue<bool>(true) },
							new SetGlobalVariableAction { VariableName = VarAttackersWin, Value = new LiteralValue<bool>(false) }
						}
					}
				}
			});

			act.Objectives.Add(new Objective(
				BattleSideEnum.Attacker,
				new LocalizedString("Attackers (Empire)"),
				// No static description: the variable-driven sentence below adapts to the
				// player's own situation (champion or horde).
				new LocalizedString(""),
				true, false,
				new ExpressionCondition { Value = new VariableValue<bool> { VariableName = VarAttackersWin } },
				new List<ProgressElement>
				{
					new TextElement(new LocalizedString("{0}"), new TextValue(new VariableValue<string> { VariableName = VarAttackerRole })),
					new TextElement(new LocalizedString("Horde members standing: {0}"), new IntValue(hordeAlive)),
					new TimerElement(new LocalizedString("Hold out"), new LiteralValue<float>(300f))
				}));
			act.Objectives.Add(new Objective(
				BattleSideEnum.Defender,
				new LocalizedString("Defenders (Vlandia)"),
				new LocalizedString(""),
				true, false,
				new ExpressionCondition { Value = new VariableValue<bool> { VariableName = VarDefendersWin } },
				new List<ProgressElement>
				{
					new TextElement(new LocalizedString("{0}"), new TextValue(new VariableValue<string> { VariableName = VarDefenderRole })),
					new TimerElement(new LocalizedString("Hold out"), new LiteralValue<float>(300f))
				}));

			return act;
		}

		// ------------------------------------------------------------------------------- act 3 ---

		/// <summary>Act 3: everyone is teleported to the amphitheater, where the map's fireworks
		/// device is triggered in volleys while a closing cinematic shows the sky view, the dance
		/// floor and the players dancing along the tavern dancers.</summary>
		private static Act BuildFireworksAct()
		{
			ScenarioGameModeSettings settings = new ScenarioGameModeSettings();
			settings.TWOptions[OptionType.Map] = DemoMapId;
			settings.TWOptions[OptionType.CultureTeam1] = "empire";
			settings.TWOptions[OptionType.CultureTeam2] = "vlandia";
			settings.TWOptions[OptionType.RoundPreparationTimeLimit] = 20;
			// Team-kill (friendly fire) on for consistency, even if act 3 has no combat.
			settings.TWOptions[OptionType.FriendlyFireDamageMeleeFriendPercent] = 50;
			settings.TWOptions[OptionType.FriendlyFireDamageRangedFriendPercent] = 50;
			// No native bots: act 3 is only players and the tavern dancers.
			settings.TWOptions[OptionType.NumberOfBotsTeam1] = 0;
			settings.TWOptions[OptionType.NumberOfBotsTeam2] = 0;

			SpawnLogic spawnLogic = BuildSpawnLogic(maxLives: 999);
			// Spawn AND respawn at the amphitheater: without this, respawns use the default
			// Spawnpoint strategy and land at the map's spawnpoints (the infirmary) instead of
			// the dance floor everyone was teleported to.
			ConfigureZoneSpawning(spawnLogic, "amphi_floor", "amphi_floor");

			Act act = new Act(
				name: new LocalizedString("Fireworks show"),
				desc: new LocalizedString("Celebrate with a fireworks show over the amphitheater. You are invulnerable, relax !"),
				loadMap: false,
				mapId: DemoMapId,
				actSettings: settings,
				spawnLogic: spawnLogic,
				victoryLogic: EndDemo());

			// The amphitheater inner field: the map's protected social area, where the dance floor
			// and the fireworks device stand.
			act.Zones.Add(NamedZone("amphi_floor", 818.43f, 1112.31f, 83.00f, 12f));
			// The combat arena, to gather the players still fighting there when act 3 starts
			// (players spawning directly at the amphitheater must not be teleported around).
			act.Zones.Add(NamedZone("combat_ring", 698.80f, 1282.34f, 78.06f, 34.4f));

			act.Objectives.Add(new Objective(
				BattleSideEnum.Attacker,
				new LocalizedString("Enjoy the fireworks"),
				new LocalizedString("The show ends in a minute."),
				false, false,
				new TimerCondition { WaitTime = 50f, TypeOfTimer = TimerCondition.TimerType.TriggerOnce },
				new List<ProgressElement>
				{
					new TimerElement(new LocalizedString("Fireworks end in"), new LiteralValue<float>(50f)),
					new TextElement(
						new LocalizedString("The {0} side won the previous battle"),
						new TextValue(new VariableValue<string> { VariableName = VarWinnerSideName }))
				}));

			act.ConditionalActions.Add(new ScriptedEvent
			{
				Name = "Gather at the amphitheater",
				OneTimeOnly = true,
				Conditions = { new TimerCondition { WaitTime = 2f, TypeOfTimer = TimerCondition.TimerType.TriggerOnce } },
				Actions =
				{
					// Only the players still in the combat arena get gathered: anyone who already
					// spawned at the amphitheater (respawn zone) stays where they are.
					new TeleportAgentAction
					{
						Who = new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Zone = ZoneRef("combat_ring"), Target = TargetType.Players }),
						Destination = ZoneRef("amphi_floor")
					}
				}
			});
			act.ConditionalActions.Add(new ScriptedEvent
			{
				Name = "Show start",
				Conditions = { new TimerCondition { WaitTime = 3f, TypeOfTimer = TimerCondition.TimerType.TriggerOnce } },
				Actions =
				{
					// Safety: nobody dies during the show. No message here - the act title already
					// covers it and both would overlap on screen.
					new SetAgentMortalityAction
					{
						Who = new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Anywhere = true, Target = TargetType.Players }),
						State = new LiteralValue<Agent.MortalityState>(Agent.MortalityState.Invulnerable)
					}
				}
			});
			// A volley every ~4 seconds from the map's own fireworks device.
			act.ConditionalActions.Add(new ScriptedEvent
			{
				Name = "Fireworks volleys",
				RefreshDelay = 4f,
				Conditions = { new TimerCondition { WaitTime = 3f, TypeOfTimer = TimerCondition.TimerType.TriggerAlways } },
				Actions = { new TriggerObjectAction { ObjectId = FireworksObjectId } }
			});
			act.ConditionalActions.Add(new ScriptedEvent
			{
				Name = "Ending cinematic",
				Conditions = { new TimerCondition { WaitTime = 18f, TypeOfTimer = TimerCondition.TimerType.TriggerOnce } },
				Actions = { new PlayCinematicAction { CinematicName = "demo_outro" } }
			});
			act.ConditionalActions.Add(new ScriptedEvent
			{
				Name = "Show end",
				Conditions = { new TimerCondition { WaitTime = 46f, TypeOfTimer = TimerCondition.TimerType.TriggerOnce } },
				Actions = { new ShowMessageAction { Message = new LocalizedString("This is the end of the demo, thanks for testing Alliance !") } }
			});

			return act;
		}

		// ------------------------------------------------------------------------ cinematics ---

		/// <summary>Intro cinematic for act 1: sky view over the fight zone, smooth descent
		/// presenting each team on its own spot, then a pull back before the transition to the
		/// player camera. Players cheer while the camera flies.</summary>
		private static Cinematic BuildIntroCinematic()
		{
			var overlay = new OverlayTrack
			{
				Keyframes =
				{
					// Fade in at the start; no fade out at the end - the cinematic hands over
					// directly to the player camera.
					new OverlayKeyframe(0f) { Letterbox = 0.25f, FadeAlpha = 1f },
					new OverlayKeyframe(2f) { Letterbox = 0.25f },
					new OverlayKeyframe(12.5f) { Letterbox = 0.25f }
				}
			};

			var subtitles = new SubtitleTrack
			{
				Keyframes =
				{
					new SubtitleKeyframe(2f) { Text = new LocalizedString("Welcome to the Alliance demo hub !"), Duration = 3.5f },
					new SubtitleKeyframe(6f) { Text = new LocalizedString("Two squads are about to clash around the amphitheater."), Duration = 3.5f },
					new SubtitleKeyframe(11.5f) { Text = new LocalizedString("Prepare for battle !"), Duration = 2f }
				}
			};

			// Absolute camera frames; a LookAt track keeps the framing right without guessing at
			// euler conventions.
			var camera = new CameraTrack
			{
				Keyframes =
				{
					// Sky view over the fight zone.
					// Catmull-Rom for a smooth flight. The low keyframes carry Tension = 1 (zero
					// tangents): the camera eases to a stop on each team's spot instead of
					// overshooting past them, so the close passes stay above the ground.
					new CameraKeyframe(0f) { Frame = new FrameValue { Px = 698.8f, Py = 1282.3f, Pz = 300f }, Fov = 55f },
					// Wide two-team shot: both shield walls in frame from the south.
					new CameraKeyframe(4f) { Frame = new FrameValue { Px = 698.8f, Py = 1246f, Pz = 82f }, Fov = 55f, Tension = 1f },
					// Close pass by the defender line, ease to a stop.
					new CameraKeyframe(8f) { Frame = new FrameValue { Px = 716.8f, Py = 1260f, Pz = 80f }, Fov = 55f, Tension = 1f },
					// Close pass by the attacker line, ease to a stop.
					new CameraKeyframe(11f) { Frame = new FrameValue { Px = 680.8f, Py = 1260f, Pz = 80f }, Fov = 55f, Tension = 1f },
					// End at eye level in the middle of the arena, facing the vlandian line:
					// the handover to the player camera reads as a natural cut.
					new CameraKeyframe(14f) { Frame = new FrameValue { Px = 694f, Py = 1282.3f, Pz = 80f }, Fov = 55f, Tension = 1f }
				}
			};

			var lookAt = new LookAtTrack
			{
				Keyframes =
				{
					new LookAtKeyframe(0f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 698.8f, Py = 1282.3f, Pz = 79f } }, Interpolation = Interpolation.Linear },
					// Wide shot: frame the middle of the arena, both lines visible.
					new LookAtKeyframe(4f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 698.8f, Py = 1282.3f, Pz = 79f } }, Interpolation = Interpolation.Linear },
					// Defender pass: look at the defender line.
					new LookAtKeyframe(8f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 716.8f, Py = 1282.3f, Pz = 79f } }, Interpolation = Interpolation.Linear },
					// Attacker pass: look at the attacker line.
					new LookAtKeyframe(11f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 680.8f, Py = 1282.3f, Pz = 79f } }, Interpolation = Interpolation.Linear },
					// Final frame: face the defender line (the direction players charge in).
					new LookAtKeyframe(14f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 716.8f, Py = 1282.3f, Pz = 79f } }, Interpolation = Interpolation.Linear }
				}
			};

			// Every player strikes a cheering pose while the camera presents the teams.
			var agents = new AgentActionTrack
			{
				Target = new CinematicAgentGroup
				{
					Mode = CinematicAgentMode.AgentsFromScene,
					Agents = { new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Anywhere = true, Target = TargetType.Players }) }
				},
				Keyframes =
				{
					new AgentActionKeyframe(3f) { Kind = AgentActionKind.PlayAnimation, ActionName = "act_cheer", Loop = true, Channel = 1 }
				}
			};

			// The two troop lines answer with a battle taunt as the camera flies over them:
			// fired once after the hold formations spawn (2s), before the release (15s).
			var botTaunt = new AgentActionTrack
			{
				Target = new CinematicAgentGroup
				{
					Mode = CinematicAgentMode.AgentsFromScene,
					Agents = { new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Anywhere = true, Target = TargetType.Bots }) }
				},
				Keyframes =
				{
					new AgentActionKeyframe(5f) { Kind = AgentActionKind.PlayAnimation, ActionName = "act_taunt_cheer_1", Loop = false, Channel = 1 }
				}
			};

			return new Cinematic
			{
				Name = "demo_intro",
				DurationSec = 14f,
				IsSkippable = false,
				AgentBehavior = AgentBehaviorMode.Lock,
				Invulnerability = InvulnerabilityMode.All,
				FadeInSec = 1f,
				FadeOutSec = 1f,
				Tracks = { overlay, subtitles, camera, lookAt, agents, botTaunt }
			};
		}

		/// <summary>Victory cinematic for act 1: fades to black almost immediately while the
		/// cleanup events (destroy the defeated, regroup the victors in a circle at the arena
		/// center) fire hidden, then fades back in on the celebrating circle.</summary>
		private static Cinematic BuildVictoryCinematic()
		{
			var overlay = new OverlayTrack
			{
				Keyframes =
				{
					new OverlayKeyframe(0f) { Letterbox = 0.25f },
					new OverlayKeyframe(1.5f) { Letterbox = 0.25f, FadeAlpha = 1f },
					new OverlayKeyframe(5.5f) { Letterbox = 0.25f, FadeAlpha = 1f },
					new OverlayKeyframe(7f) { Letterbox = 0.25f },
					new OverlayKeyframe(11f) { Letterbox = 0.25f },
					new OverlayKeyframe(12f) { Letterbox = 0.25f, FadeAlpha = 1f }
				}
			};

			var subtitles = new SubtitleTrack
			{
				Keyframes =
				{
					new SubtitleKeyframe(7f)
					{
						Text = new LocalizedString("The {0} emerge victorious !"),
						Duration = 4f,
						TextArgs = { new VariableValue<string> { VariableName = VarWinnerSideName } }
					}
				}
			};

			// The circle stands at the arena center (ring_center); the camera descends into
			// position during the black screen, then orbits the revealed circle.
			var camera = new CameraTrack
			{
				Keyframes =
				{
					new CameraKeyframe(0f) { Frame = new FrameValue { Px = 698.8f, Py = 1320f, Pz = 120f }, Fov = 55f },
					// Descend south of the circle while the screen is black, arrive at the reveal.
					new CameraKeyframe(5.5f) { Frame = new FrameValue { Px = 698.8f, Py = 1250f, Pz = 83f }, Fov = 55f },
					// Orbit to the east side of the circle.
					new CameraKeyframe(9f) { Frame = new FrameValue { Px = 732f, Py = 1282.3f, Pz = 85f }, Fov = 55f },
					// Pull back before act 2.
					new CameraKeyframe(12f) { Frame = new FrameValue { Px = 698.8f, Py = 1240f, Pz = 130f }, Fov = 55f }
				}
			};

			var lookAt = new LookAtTrack
			{
				Keyframes =
				{
					new LookAtKeyframe(0f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 698.8f, Py = 1282.3f, Pz = 79f } }, Interpolation = Interpolation.Linear },
					new LookAtKeyframe(4f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 698.8f, Py = 1282.3f, Pz = 79f } }, Interpolation = Interpolation.Linear },
					new LookAtKeyframe(8f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 698.8f, Py = 1282.3f, Pz = 79f } }, Interpolation = Interpolation.Linear },
					new LookAtKeyframe(12f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 698.8f, Py = 1282.3f, Pz = 79f } }, Interpolation = Interpolation.Linear }
				}
			};

			// The whole victorious circle celebrates (players and bots alike).
			var agents = new AgentActionTrack
			{
				Target = new CinematicAgentGroup
				{
					Mode = CinematicAgentMode.AgentsFromScene,
					Agents = { new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Zone = ZoneRef("ring_center"), Target = TargetType.All }) }
				},
				Keyframes =
				{
					new AgentActionKeyframe(6.5f) { Kind = AgentActionKind.PlayAnimation, ActionName = "act_cheer", Loop = true, Channel = 1 }
				}
			};

			return new Cinematic
			{
				Name = "demo_act1_end",
				DurationSec = 12f,
				IsSkippable = false,
				AgentBehavior = AgentBehaviorMode.Lock,
				Invulnerability = InvulnerabilityMode.All,
				FadeInSec = 1f,
				FadeOutSec = 1f,
				Tracks = { overlay, subtitles, camera, lookAt, agents }
			};
		}

		/// <summary>Outro cinematic for act 3: descend from the sky toward the amphitheater dance
		/// floor, orbit it while the players dance along the tavern dancers, then tilt up toward
		/// the fireworks. The winning side is announced through a scenario variable.</summary>
		private static Cinematic BuildOutroCinematic()
		{
			var overlay = new OverlayTrack
			{
				Keyframes =
				{
					new OverlayKeyframe(0f) { Letterbox = 0.25f, FadeAlpha = 1f },
					new OverlayKeyframe(2f) { Letterbox = 0.25f },
					new OverlayKeyframe(18f) { Letterbox = 0.25f },
					new OverlayKeyframe(20f) { Letterbox = 0.25f, FadeAlpha = 1f }
				}
			};

			var subtitles = new SubtitleTrack
			{
				Keyframes =
				{
					// Dynamic text: the winning side comes from the scenario variables.
					new SubtitleKeyframe(2.5f)
					{
						Text = new LocalizedString("The {0} side emerged victorious from the battle !"),
						Duration = 4f,
						TextArgs = { new VariableValue<string> { VariableName = VarWinnerSideName } }
					},
					new SubtitleKeyframe(9f) { Text = new LocalizedString("Thanks for testing Alliance !"), Duration = 4f }
				}
			};

			var camera = new CameraTrack
			{
				Keyframes =
				{
					// High view south of the amphitheater floor.
					new CameraKeyframe(0f) { Frame = new FrameValue { Px = 818.4f, Py = 1030f, Pz = 150f }, Fov = 55f },
					// Continuous half-orbit around the dance floor (east side): no easing stops,
					// the camera flows through the whole orbit in one motion. Height kept above
					// the surrounding hills (terrain peaks ~100m).
					new CameraKeyframe(5f) { Frame = new FrameValue { Px = 858f, Py = 1080f, Pz = 105f }, Fov = 55f },
					new CameraKeyframe(9f) { Frame = new FrameValue { Px = 868f, Py = 1112.3f, Pz = 105f }, Fov = 55f },
					new CameraKeyframe(13f) { Frame = new FrameValue { Px = 856f, Py = 1145f, Pz = 105f }, Fov = 55f },
					new CameraKeyframe(17f) { Frame = new FrameValue { Px = 818.4f, Py = 1162f, Pz = 105f }, Fov = 55f },
					// Drift north-west and tilt up toward the fireworks (they launch south-west).
					new CameraKeyframe(20f) { Frame = new FrameValue { Px = 800f, Py = 1170f, Pz = 120f }, Fov = 55f }
				}
			};

			var lookAt = new LookAtTrack
			{
				Keyframes =
				{
					new LookAtKeyframe(0f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 818.4f, Py = 1112.3f, Pz = 88f } }, Interpolation = Interpolation.Linear },
					new LookAtKeyframe(5f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 818.4f, Py = 1112.3f, Pz = 85f } }, Interpolation = Interpolation.Linear },
					new LookAtKeyframe(9f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 818.4f, Py = 1112.3f, Pz = 85f } }, Interpolation = Interpolation.Linear },
					new LookAtKeyframe(13f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 818.4f, Py = 1112.3f, Pz = 85f } }, Interpolation = Interpolation.Linear },
					new LookAtKeyframe(17f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 818.4f, Py = 1112.3f, Pz = 85f } }, Interpolation = Interpolation.Linear },
					// Tilt up toward the sky above the fireworks device (south-west of the floor).
					new LookAtKeyframe(20f) { Target = new CinematicTarget { Type = CinematicTargetType.Position, Position = new FrameValue { Px = 770f, Py = 990f, Pz = 280f } }, Interpolation = Interpolation.Linear }
				}
			};

			// Players on the dance floor dance along the tavern dancers.
			var agents = new AgentActionTrack
			{
				Target = new CinematicAgentGroup
				{
					Mode = CinematicAgentMode.AgentsFromScene,
					Agents = { new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Zone = ZoneRef("amphi_floor"), Target = TargetType.Players }) }
				},
				Keyframes =
				{
					new AgentActionKeyframe(2f) { Kind = AgentActionKind.PlayAnimation, ActionName = "act_dance_norse", Loop = true, Channel = 0 }
				}
			};

			return new Cinematic
			{
				Name = "demo_outro",
				DurationSec = 20f,
				IsSkippable = false,
				AgentBehavior = AgentBehaviorMode.Lock,
				Invulnerability = InvulnerabilityMode.All,
				FadeInSec = 1f,
				FadeOutSec = 1f,
				Tracks = { overlay, subtitles, camera, lookAt, agents }
			};
		}

		// ---------------------------------------------------------------------------- helpers ---

		/// <summary>Spawns a bot formation that holds its ground (Stop order) and faces the given
		/// zone - used to line the teams up during the intro cinematic.</summary>
		private static ScriptedEvent BuildHoldFormationEvent(BattleSideEnum side, string characterId, int waveSize, string spawnZone, string faceZone, float waitTime)
		{
			return new ScriptedEvent
			{
				Name = $"Hold formation ({(side == BattleSideEnum.Attacker ? "attackers" : "defenders")})",
				Conditions = { new TimerCondition { WaitTime = waitTime, TypeOfTimer = TimerCondition.TimerType.TriggerOnce } },
				// Shield wall: shields up, tight line - reads well on camera and keeps the idle
				// troops from trickling toward the enemy line before the release order.
				Actions = { SpawnWave(characterId, waveSize, side, ZoneRef(spawnZone), ZoneRef(faceZone), Condition.MoveOrderType.Stop, ArrangementOrderEnum.ShieldWall) }
			};
		}

		/// <summary>Continuous bot wave event for the given side at the given zone: a wave spawns
		/// whenever the zone holds fewer than <paramref name="waveSize"/> * 2 bots of that side.
		/// Spawned bots face the zone given in <paramref name="faceZone"/> when provided.</summary>
		private static ScriptedEvent BuildWaveEvent(string name, BattleSideEnum side, string characterId, int waveSize, string spawnZone, string faceZone = null)
		{
			SideType sideType = side == BattleSideEnum.Attacker ? SideType.Attacker : SideType.Defender;
			ValueSource<int> botsOnZone = new FunctionCall<int>(new CountOfFunction
			{
				List = new FunctionCall<List<Agent>>(new AgentsInZoneFunction
				{
					Zone = ZoneRef(spawnZone),
					Side = sideType,
					Target = TargetType.Bots
				})
			});

			return new ScriptedEvent
			{
				Name = name,
				// Checked every 5s: bots maintain their population around the team.
				RefreshDelay = 5f,
				Conditions =
				{
					// Gate on the clock so the check doesn't fire before the first spawns (and
					// well after the intro cinematic), and stop once the act is won.
					new TimerCondition { WaitTime = 17f, TypeOfTimer = TimerCondition.TimerType.TriggerAlways },
					// Top up only when the side dropped below its INITIAL size: no reinforcements
					// while everyone is still standing.
					new ExpressionCondition
					{
						Value = new FunctionCall<bool>(new AndFunction
						{
							Left = new FunctionCall<bool>(new LessThanIntFunction { Left = botsOnZone, Right = new LiteralValue<int>(waveSize) }),
							Right = new FunctionCall<bool>(new NotFunction { Value = new VariableValue<bool> { VariableName = VarFightOver } })
						})
					}
				},
				Actions =
				{
					SpawnWave(characterId, waveSize, side, ZoneRef(spawnZone),
						faceZone != null ? ZoneRef(faceZone) : null, Condition.MoveOrderType.Charge)
				}
			};
		}

		/// <summary>Horde wave event for act 2: the horde spawns endlessly on the side that LOST
		/// act 1 (the side opposite to the champion side, resolved through the scenario variables),
		/// from that side's spot, facing the champions' spot.</summary>
		private static ScriptedEvent BuildHordeWaveEvent(BattleSideEnum championSide)
		{
			BattleSideEnum hordeSide = championSide == BattleSideEnum.Attacker ? BattleSideEnum.Defender : BattleSideEnum.Attacker;
			SideType hordeType = hordeSide == BattleSideEnum.Attacker ? SideType.Attacker : SideType.Defender;
			// The horde is made of basic recruits, a tier below the act 1 troops.
			string hordeCharacterId = hordeSide == BattleSideEnum.Attacker ? HordeEmpireTroop : HordeVlandiaTroop;
			// The champions (both possible sides) are gathered at the arena center: the horde
			// always pours from the arena edge, facing the champions' circle.
			string hordeZone = "ring_edge";
			string championsZone = "ring_center";
			ValueSource<int> hordeBotsOnSpot = new FunctionCall<int>(new CountOfFunction
			{
				List = new FunctionCall<List<Agent>>(new AgentsInZoneFunction
				{
					Zone = ZoneRef(hordeZone),
					Side = hordeType,
					Target = TargetType.Bots
				})
			});
			// Champions are attackers when the variable is true: the horde (the other side) may
			// pour only in that case. Each event therefore gates on the side it actually spawns.
			ValueSource<bool> hordeMaySpawn = hordeSide == BattleSideEnum.Defender
				? new VariableValue<bool> { VariableName = VarChampionsAreAttackers }
				: new FunctionCall<bool>(new NotFunction { Value = new VariableValue<bool> { VariableName = VarChampionsAreAttackers } });

			return new ScriptedEvent
			{
				Name = $"Horde waves ({hordeType})",
				RefreshDelay = 15f,
				Conditions =
				{
					// Gate on the clock so the check doesn't fire before the first spawns.
					new TimerCondition { WaitTime = 10f, TypeOfTimer = TimerCondition.TimerType.TriggerAlways },
					new ExpressionCondition
					{
						Value = new FunctionCall<bool>(new AndFunction
						{
							Left = new FunctionCall<bool>(new LessThanIntFunction { Left = hordeBotsOnSpot, Right = new LiteralValue<int>(25) }),
							Right = hordeMaySpawn
						})
					}
				},
				Actions = { SpawnWave(hordeCharacterId, 10, hordeSide, ZoneRef(hordeZone), ZoneRef(championsZone), Condition.MoveOrderType.Charge) }
			};
		}

		/// <summary>Wipe detection for act 2: when the given side (a possible champion side) has no
		/// agent left anywhere after the clock gate, the other team wins act 2. Sets the winner
		/// side's variable and clears the champions' one so exactly one variable stays true.</summary>
		private static ScriptedEvent BuildWipeEvent(BattleSideEnum championSide)
		{
			SideType championType = championSide == BattleSideEnum.Attacker ? SideType.Attacker : SideType.Defender;
			bool championsAreThisSide = championSide == BattleSideEnum.Attacker;
			string otherVariable = championsAreThisSide ? VarDefendersWin : VarAttackersWin;
			ValueSource<int> championsAlive = new FunctionCall<int>(new CountOfFunction
			{
				List = new FunctionCall<List<Agent>>(new AgentsInZoneFunction { Anywhere = true, Side = championType })
			});
			// Only the side that actually holds the champion role can trigger its own wipe event.
			ValueSource<bool> thisSideChampions = championsAreThisSide
				? new VariableValue<bool> { VariableName = VarChampionsAreAttackers }
				: new FunctionCall<bool>(new NotFunction { Value = new VariableValue<bool> { VariableName = VarChampionsAreAttackers } });

			return new ScriptedEvent
			{
				Name = $"Champions wiped ({championType})",
				RefreshDelay = 3f,
				Conditions =
				{
					// Gate on the clock so the check doesn't fire before the first spawns.
					new TimerCondition { WaitTime = 30f, TypeOfTimer = TimerCondition.TimerType.TriggerAlways },
					new ExpressionCondition
					{
						Value = new FunctionCall<bool>(new AndFunction
						{
							Left = new FunctionCall<bool>(new EqualsIntFunction { Left = championsAlive, Right = new LiteralValue<int>(0) }),
							Right = thisSideChampions
						})
					}
				},
				Actions =
				{
					// Tell the players why the act ended before the result screen kicks in.
					new ShowMessageAction { Message = new LocalizedString("The horde has broken the champions !") },
					new SetGlobalVariableAction { VariableName = otherVariable, Value = new LiteralValue<bool>(true) }
				}
			};
		}

		/// <summary>Standard spawn configuration for the demo: players spawn at the map's own
		/// spawnpoints (Spawnpoint strategy), quick spawns, limited lives, auto-assigned characters.</summary>
		private static SpawnLogic BuildSpawnLogic(int maxLives, string introCinematic = null)
		{
			return new SpawnLogic
			{
				DefaultCharacterAttacker = new LiteralValue<string>(EmpireTroop),
				DefaultCharacterDefender = new LiteralValue<string>(VlandiaTroop),
				OfficerSelection = OfficerSelectionStrategy.NoOfficer,
				CharacterAssignment = CharacterAssignmentMode.Auto,
				TimeBeforeSpawn = new LiteralValue<int>(5),
				TimeBeforeRespawn = new LiteralValue<int>(5),
				MaxLivesAttacker = maxLives > 0 ? new LiteralValue<int>(maxLives) : new VariableValue<int> { VariableName = VarLivesAttacker },
				MaxLivesDefender = maxLives > 0 ? new LiteralValue<int>(maxLives) : new VariableValue<int> { VariableName = VarLivesDefender },
				RespawnStrategyAttacker = RespawnStrategy.MaxLivesPerTeam,
				RespawnStrategyDefender = RespawnStrategy.MaxLivesPerTeam,
				IntroCinematicName = introCinematic ?? ""
			};
		}

		/// <summary>Sets the act's spawn strategy to the spawn zones: players and bots spawn inside
		/// their team's zone (facing the enemy's zone), initial spawns and respawns alike.</summary>
		private static void ConfigureZoneSpawning(SpawnLogic spawnLogic, string attackerZone, string defenderZone)
		{
			spawnLogic.LocationStrategyAttacker = LocationStrategy.Zones;
			spawnLogic.LocationStrategyDefender = LocationStrategy.Zones;
			spawnLogic.RespawnLocationStrategyAttacker = LocationStrategy.Zones;
			spawnLogic.RespawnLocationStrategyDefender = LocationStrategy.Zones;
			spawnLogic.AttackerSpawnZones.Add(ZoneRef(attackerZone));
			spawnLogic.DefenderSpawnZones.Add(ZoneRef(defenderZone));
		}

		/// <summary>Victory actions that display the results then chain to the given act (1-based),
		/// of the currently running scenario.</summary>
		private static VictoryLogic ChainToAct(int actIndex)
		{
			return new VictoryLogic(new List<ActionBase>
			{
				new ShowResultScreenAction(),
				new WaitAction { Duration = new LiteralValue<float>(10f) },
				new StartScenarioAction { ActIndex = actIndex }
			});
		}

		/// <summary>Act 1 victory actions: record the winning side in the scenario variables
		/// (driving act 2's asymmetric lives and act 3's texts), then chain to the rematch.</summary>
		private static VictoryLogic ChainToRematch()
		{
			return new VictoryLogic(new List<ActionBase>
			{
				// Decide the winner FIRST: the end-of-battle cleanup events and the closing
				// cinematic all read these variables (champion side, roles, winner name).
				new IfElseAction
				{
					Condition = { new VictoryCondition(BattleSideEnum.Attacker) },
					ActionIfTrue =
					{
						new SetGlobalVariableAction { VariableName = VarChampionsAreAttackers, Value = new LiteralValue<bool>(true) },
						new SetGlobalVariableAction { VariableName = VarWinnerSideName, Value = new LiteralValue<string>("Empire") },
						// Player-perspective objectives: each side's objective shows what ITS players
						// should do, depending on whether they won or lost act 1.
						new SetGlobalVariableAction { VariableName = VarAttackerRole, Value = new LiteralValue<string>("You gained the upper ground in act 1. Hold the center and survive the 5 minutes!") },
						new SetGlobalVariableAction { VariableName = VarDefenderRole, Value = new LiteralValue<string>("The Empire gained the upper ground in act 1. Break their circle before the 5 minutes end!") },
						// Champions get a single life: 0 team respawns (everyone still spawns once
						// at act 2 start). The horde respawns endlessly.
						new SetGlobalVariableAction { VariableName = VarLivesAttacker, Value = new LiteralValue<int>(0) },
						new SetGlobalVariableAction { VariableName = VarLivesDefender, Value = new LiteralValue<int>(999) }
					},
					ActionIfFalse =
					{
						new SetGlobalVariableAction { VariableName = VarChampionsAreAttackers, Value = new LiteralValue<bool>(false) },
						new SetGlobalVariableAction { VariableName = VarWinnerSideName, Value = new LiteralValue<string>("Vlandia") },
						new SetGlobalVariableAction { VariableName = VarAttackerRole, Value = new LiteralValue<string>("The Vlandia gained the upper ground in act 1. Break their circle before the 5 minutes end!") },
						new SetGlobalVariableAction { VariableName = VarDefenderRole, Value = new LiteralValue<string>("You gained the upper ground in act 1. Hold the center and survive the 5 minutes!") },
						new SetGlobalVariableAction { VariableName = VarLivesAttacker, Value = new LiteralValue<int>(999) },
						new SetGlobalVariableAction { VariableName = VarLivesDefender, Value = new LiteralValue<int>(0) }
					}
				},
				// Re-arm the act 2 decision flags: a same-scenario replay keeps the previous run's
				// globals (no reset on act chaining), so stale wins must be cleared.
				new SetGlobalVariableAction { VariableName = VarAttackersWin, Value = new LiteralValue<bool>(false) },
				new SetGlobalVariableAction { VariableName = VarDefendersWin, Value = new LiteralValue<bool>(false) },
				// Freeze the act 1 reinforcement waves and fire the end-of-battle cleanup events
				// (destroy the defeated, regroup the victors in a circle at the arena center).
				new SetGlobalVariableAction { VariableName = VarFightOver, Value = new LiteralValue<bool>(true) },
				new ShowResultScreenAction(),
				new WaitAction { Duration = new LiteralValue<float>(6f) },
				// The cleanup events are gated on cleanup_started so the defeated side is
				// destroyed and the victors regrouped while the cinematic's black screen hides it.
				new PlayCinematicAction { CinematicName = "demo_act1_end" },
				new WaitAction { Duration = new LiteralValue<float>(1.5f) },
				new SetGlobalVariableAction { VariableName = VarCleanupNow, Value = new LiteralValue<bool>(true) },
				new WaitAction { Duration = new LiteralValue<float>(12f) },
				new StartScenarioAction { ActIndex = 2 }
			});
		}

		/// <summary>Victory actions ending the demo through the configured post-match flow.</summary>
		private static VictoryLogic EndDemo()
		{
			return new VictoryLogic(new List<ActionBase>
			{
				new ShowResultScreenAction(),
				new WaitAction { Duration = new LiteralValue<float>(5f) },
				new EndScenarioAction()
			});
		}

		/// <summary>A formation spawn at the given zone, optionally facing another zone, with the
		/// given movement order (used for bot waves and held formations).</summary>
		private static SpawnFormationAction SpawnWave(string characterId, int count, BattleSideEnum side, ValueSource<Zone> spawnZone, ValueSource<Zone> faceZone = null, Condition.MoveOrderType moveOrder = Condition.MoveOrderType.Charge, ArrangementOrderEnum disposition = ArrangementOrderEnum.Line)
		{
			return new SpawnFormationAction
			{
				Characters = new List<CharacterToSpawn>
				{
					new CharacterToSpawn
					{
						CharacterId = characterId,
						SpawnCount = new LiteralValue<int>(count),
						Difficulty = AllianceData.Difficulty.Normal
					}
				},
				Side = side,
				Formation = FormationClass.Infantry,
				SpawnZone = spawnZone,
				FaceTowards = faceZone,
				MoveOrder = moveOrder,
				Disposition = disposition
			};
		}

		/// <summary>World-anchored circular zone (demo map coordinates come from its own
		/// script-protected combat areas, so positions are guaranteed walkable).</summary>
		private static NamedZone NamedZone(string name, float x, float y, float z, float radius)
		{
			return new NamedZone(name)
			{
				Zone = new Zone
				{
					Position = new Vec3(x, y, z),
					Anchor = new WorldAnchor(),
					Shape = new CircleShape { Radius = radius }
				}
			};
		}

		/// <summary>Reference to a named zone of the current act, resolved at runtime.</summary>
		private static ValueSource<Zone> ZoneRef(string zoneName)
		{
			return new FunctionCall<Zone>(new NamedZoneFunction { ZoneName = zoneName });
		}
	}
}
