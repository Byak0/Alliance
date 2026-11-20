using Alliance.Common.Core.Security.Extension;
using Alliance.Common.Core.Utils;
using Alliance.Common.Extensions.PlayerSpawn.Models;
using Alliance.Common.Extensions.PlayerSpawn.NetworkMessages;
using Alliance.Common.Extensions.TroopSpawner.Models;
using Alliance.Common.Extensions.TroopSpawner.Utilities;
using Alliance.Common.GameModes.Story.Behaviors;
using Alliance.Common.GameModes.Story.Models;
using Alliance.Common.GameModes.Story.NetworkMessages.FromServer;
using Alliance.Server.Extensions.FlagsTracker.Behaviors;
using Alliance.Server.Extensions.PlayerSpawn.Behaviors;
using Alliance.Server.GameModes.Story.Models;
using NetworkMessages.FromServer;
using System;
using System.Collections.Generic;
using System.Linq;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.ObjectSystem;
using static Alliance.Common.Utilities.Logger;
using static TaleWorlds.MountAndBlade.MPPerkObject;
using static TaleWorlds.MountAndBlade.MultiplayerOptions;

namespace Alliance.Server.GameModes.Story.Behaviors.SpawningStrategy
{
	/// <summary>
	/// Base stragegy implementation for the spawning mechanic.
	/// Can be inherited to implement more specific behavior.
	/// </summary>
	public class SpawningStrategyBase : ISpawningStrategy
	{
		public float SpawningTimer => _spawningTimer;

		protected SpawnComponent SpawnComponent { get; set; }
		protected ScenarioSpawningBehavior SpawnBehavior { get; set; }
		protected SpawnFrameBehaviorBase DefaultSpawnFrameBehavior { get; set; }
		protected FlagTrackerBehavior FlagTrackerBehavior { get; set; }
		protected PlayerSpawnBehavior PlayerSpawnBehavior { get; set; }
		protected bool UsePlayerSpawnMenu { get; set; }
		protected bool SpawnEnabled { get; set; }

		protected List<NetworkCommunicator> _playersToRespawn = new List<NetworkCommunicator>();
		protected BasicCultureObject[] _cultures;
		protected float _spawningTimer;
		protected float _timeBeforeRespawn;
		protected float _timeBeforeSpawn;
		protected bool[] _haveBotsBeenSpawned;
		private float _tickDelay;

		public Act CurrentAct => ScenarioManagerServer.Instance.CurrentAct;
		public SpawnLogic SpawnLogic => ScenarioManagerServer.Instance.CurrentAct.SpawnLogic;

		public SpawningStrategyBase()
		{
		}

		public virtual void Initialize(SpawnComponent spawnComponent, ScenarioSpawningBehavior spawnBehavior, SpawnFrameBehaviorBase defaultSpawnFrameBehavior)
		{
			SpawnComponent = spawnComponent;
			SpawnBehavior = spawnBehavior;
			DefaultSpawnFrameBehavior = defaultSpawnFrameBehavior;

			FlagTrackerBehavior = Mission.Current.GetMissionBehavior<FlagTrackerBehavior>();
			PlayerSpawnBehavior = Mission.Current.GetMissionBehavior<PlayerSpawnBehavior>();

			Log(GetType().Name + " initialized", LogLevel.Debug);
		}

		public virtual void OnTick(float dt)
		{
			if (!SpawnEnabled) return;

			_spawningTimer += dt;
			_tickDelay += dt;

			if (_tickDelay < 0.25f) return;
			_tickDelay = 0f;

			CheckForPlayersRespawning();

			// Peers joining after the spawn session started are not covered by the initial
			// ApplyTeamAssignment, and the client team-select screen is suppressed in Auto mode:
			// assign them a team so they can open the spawn menu and spawn.
			if (SpawnLogic.TeamAssignment == TeamAssignmentMode.Auto) CheckForLateJoinersWithoutTeam();

			foreach (NetworkCommunicator player in GameNetwork.NetworkPeers)
			{
				if (player.ControlledAgent == null)
				{
					MissionPeer peer = player.GetComponent<MissionPeer>();
					if (peer?.Team != null && CanPlayerSpawn(player, peer))
					{
						SpawnPlayer(player, peer);
					}
				}
			}

			if (CanBotSpawn(Mission.Current.AttackerTeam)) SpawnBots(Mission.Current.AttackerTeam);
			if (CanBotSpawn(Mission.Current.DefenderTeam)) SpawnBots(Mission.Current.DefenderTeam);
		}

		public virtual void CheckForPlayersRespawning()
		{
			foreach (NetworkCommunicator networkCommunicator in GameNetwork.NetworkPeers)
			{
				if (networkCommunicator.IsSynchronized)
				{
					MissionPeer component = networkCommunicator.GetComponent<MissionPeer>();

					if (component != null && component.ControlledAgent == null && component.Team != null && component.SpawnCountThisRound > 0)
					{
						CheckForPlayerRespawning(networkCommunicator, component);
					}
				}
			}
		}

		public virtual void CheckForPlayerRespawning(NetworkCommunicator networkCommunicator, MissionPeer peer)
		{
			// 1) Check for players wanting to respawn as bot (ie commanders)
			if (!peer.HasSpawnTimerExpired && peer.SpawnTimer.Check(Mission.Current.CurrentTime))
			{
				peer.HasSpawnTimerExpired = true;
			}
			if (peer.HasSpawnTimerExpired && peer.WantsToSpawnAsBot)
			{
				Agent followedAgent = peer.FollowedAgent;

				// Check if the followed agent is in a formation controlled by the player
				if (followedAgent != null && followedAgent.IsActive() && followedAgent.IsAIControlled && followedAgent.Formation != null && followedAgent.Health > 0
					&& FormationControlModel.Instance.GetControlledFormations(peer).Contains(followedAgent.Formation.FormationIndex))
				{
					// Update player controlled formation to target
					peer.ControlledFormation = followedAgent.Formation;
					ReplaceBotWithPlayer(followedAgent, peer);
					peer.WantsToSpawnAsBot = false;
					peer.HasSpawnTimerExpired = false;
				}
			}

			// 2) Classic scenario respawn
			if (ScenarioAllowPlayerSpawn(networkCommunicator, peer)
				&& !_playersToRespawn.Contains(networkCommunicator))
			{
				// Add player to the respawn queue
				_playersToRespawn.Add(networkCommunicator);
				PlayerSpawnBehavior.EnableSpawnForPlayer(networkCommunicator, _timeBeforeRespawn);
			}
			else if (!ScenarioAllowPlayerSpawn(networkCommunicator, peer)
				&& _playersToRespawn.Contains(networkCommunicator))
			{
				// Remove player from the respawn queue (conditions not valid anymore)
				_playersToRespawn.Remove(networkCommunicator);
				PlayerSpawnBehavior.DisableSpawnForPlayer(networkCommunicator);
			}
		}

		public static Agent ReplaceBotWithPlayer(Agent botAgent, MissionPeer missionPeer)
		{
			if (!GameNetwork.IsClientOrReplay && botAgent != null)
			{
				if (GameNetwork.IsServer)
				{
					NetworkCommunicator networkPeer = missionPeer.GetNetworkPeer();
					if (!networkPeer.IsServerPeer)
					{
						GameNetwork.BeginModuleEventAsServer(networkPeer);
						GameNetwork.WriteMessage(new ReplaceBotWithPlayer(networkPeer, botAgent.Index, botAgent.Health, botAgent.MountAgent?.Health ?? (-1f)));
						GameNetwork.EndModuleEventAsServer();
					}
				}

				if (botAgent.Formation != null)
				{
					botAgent.Formation.PlayerOwner = botAgent;
				}

				botAgent.SetOwningAgentMissionPeer(null);
				botAgent.MissionPeer = missionPeer;
				botAgent.Formation = missionPeer.ControlledFormation;
				AgentFlag agentFlags = botAgent.GetAgentFlags();
				if (!agentFlags.HasAnyFlag(AgentFlag.CanRide))
				{
					botAgent.SetAgentFlags(agentFlags | AgentFlag.CanRide);
				}

				// Prevent BotsUnderControlAlive from going under 0 and causing crash
				missionPeer.BotsUnderControlAlive = Math.Max(0, missionPeer.BotsUnderControlAlive - 1);
				GameNetwork.BeginBroadcastModuleEvent();
				GameNetwork.WriteMessage(new BotsControlledChange(missionPeer.GetNetworkPeer(), missionPeer.BotsUnderControlAlive, missionPeer.BotsUnderControlTotal));
				GameNetwork.EndBroadcastModuleEvent(GameNetwork.EventBroadcastFlags.None);
				if (botAgent.Formation != null)
				{
					missionPeer.Team.AssignPlayerAsSergeantOfFormation(missionPeer, missionPeer.ControlledFormation.FormationIndex);
				}

				return botAgent;
			}

			return null;
		}

		//public virtual void SpawnPlayerPreview(NetworkCommunicator player, MissionPeer peer, bool ignoreVisual)
		//{
		//	if (player.IsSynchronized && peer != null && peer.Team != null)
		//	{
		//		SpawnBehavior.CreateEnforcedSpawnTimerForPeer(peer, _spawnPreparationTimeLimit);

		//		if (ignoreVisual)
		//		{
		//			peer.HasSpawnedAgentVisuals = true;
		//			return;
		//		}

		//		SpawnHelper.SpawnPlayerPreview(player, _cultures[(int)peer.Team.Side]);
		//	}
		//}

		/// <summary>
		/// If battle side was not found, return 0;
		/// </summary>
		/// <param name="battleSide"></param>
		/// <returns>Number of tickets of selected side. <b>/!\ Should only be use for ATTACKER and DEFENDER sides /!\</b></returns>
		public int GetRemainingLives(BattleSideEnum battleSide)
		{
			return ScenarioPersistentData.Instance.TeamRemainingLives.FirstOrDefault(e => e.Key == battleSide, new KeyValuePair<BattleSideEnum, int>(BattleSideEnum.Defender, 0)).Value;
		}

		public virtual void SpawnPlayer(NetworkCommunicator player, MissionPeer peer)
		{
			BasicCharacterObject basicCharacterObject = SpawnLogic.DefaultCharacterObjects[(int)peer.Team.Side];
			MultiplayerClassDivisions.MPHeroClass mPHeroClassForPeer = basicCharacterObject.GetHeroClass();
			MPOnSpawnPerkHandler onSpawnPerkHandler = null;
			MatrixFrame? spawnLocation = null;
			float healthMultiplier = 1f;
			BasicCultureObject customCulture = null;
			List<(EquipmentIndex, EquipmentElement)> altEquipment = new List<(EquipmentIndex, EquipmentElement)>();

			if (UsePlayerSpawnMenu)
			{
				PlayerAssignment playerAssignment = PlayerSpawnMenu.Instance.GetPlayerAssignment(player);

				if (playerAssignment?.Character != null)
				{
					basicCharacterObject = playerAssignment.Character.Character;
					mPHeroClassForPeer = playerAssignment.Character.Character.GetHeroClass();
					onSpawnPerkHandler = GetOnSpawnPerkHandler(SpawnHelper.GetPerks(mPHeroClassForPeer, playerAssignment.Perks));
					healthMultiplier = playerAssignment.Character.HealthMultiplier;
					customCulture = playerAssignment.Formation.MainCulture;
				}
			}
			else if (SpawnLogic.CharacterAssignment == CharacterAssignmentMode.Auto
				&& SpawnLogic.CharacterAutoRule == CharacterAutoAssignmentRule.RandomFromMenu)
			{
				// Random pick from the player's side pool in the spawn menu (officer characters excluded).
				// Falls back to the default unit when the menu has no character for that side.
				List<(PlayerFormation Formation, AvailableCharacter Character)> pool = new List<(PlayerFormation, AvailableCharacter)>();
				foreach (PlayerTeam team in PlayerSpawnMenu.Instance?.Teams ?? new List<PlayerTeam>())
				{
					if (team?.TeamSide != peer.Team.Side) continue;
					foreach (PlayerFormation formation in team.Formations ?? new List<PlayerFormation>())
					{
						foreach (AvailableCharacter available in formation?.AvailableCharacters ?? new List<AvailableCharacter>())
						{
							if (available?.Character != null && !available.Officer) pool.Add((formation, available));
						}
					}
				}
				if (pool.Count > 0)
				{
					(PlayerFormation formation, AvailableCharacter pick) = pool[MBRandom.RandomInt(pool.Count)];
					basicCharacterObject = pick.Character;
					mPHeroClassForPeer = pick.Character.GetHeroClass();
					healthMultiplier = pick.HealthMultiplier;
					customCulture = formation.MainCulture;
				}
				else
				{
					Log($"No character found in the spawn menu for side {peer.Team.Side} - falling back to the default unit for {player.UserName}.", LogLevel.Warning);
				}
			}

			spawnLocation = GetPlayerSpawnLocation(player, basicCharacterObject.HasMount());

			if (FlagTrackerBehavior != null && player.IsOfficer())
			{
				bool freeBannerSlot = basicCharacterObject.Equipment[EquipmentIndex.ExtraWeaponSlot].IsEmpty;
				bool characterHasBanner = basicCharacterObject.Equipment[EquipmentIndex.ExtraWeaponSlot].Item?.IsBannerItem ?? false;
				
				// Give banner to officer if none are present for team
				if (!FlagTrackerBehavior.FlagTrackers.Exists(flag => flag.Team == peer.Team) && freeBannerSlot)
				{
					EquipmentElement banner = GetBannerItem(_cultures[(int)peer.Team.Side]);
					altEquipment = new List<(EquipmentIndex, EquipmentElement)>
					{
						(EquipmentIndex.ExtraWeaponSlot, banner)
					};
				}
				// If banner already exist and character has a default banner, remove it
				else if (FlagTrackerBehavior.FlagTrackers.Exists(flag => flag.Team == peer.Team) && characterHasBanner)
				{
					altEquipment = new List<(EquipmentIndex, EquipmentElement)>
					{
						(EquipmentIndex.ExtraWeaponSlot, EquipmentElement.Invalid)
					};
				}
			}

			SpawnHelper.SpawnPlayer(player,
					onSpawnPerkHandler,
					basicCharacterObject,
					spawnLocation,
					healthMultiplier: healthMultiplier,
					customCulture: customCulture,
					alternativeEquipment: altEquipment);

			// Remove player from respawn queue if present
			if (_playersToRespawn.Contains(player)) _playersToRespawn.Remove(player);

			// TODO : rework the control state of formations
			if (peer.ControlledFormation != null)
			{
				UpdateBotControlState(peer, player);
			}

			//if(peer.HasSpawnedAgentVisuals)
			//{
			//	GameNetwork.BeginBroadcastModuleEvent();
			//	GameNetwork.WriteMessage(new RemoveAgentVisualsForPeer(player));
			//	GameNetwork.EndBroadcastModuleEvent(GameNetwork.EventBroadcastFlags.None);
			//	peer.HasSpawnedAgentVisuals = false;
			//}

			UpdatePlayerLives(player, peer);
		}

		public static EquipmentElement GetBannerItem(BasicCultureObject culture)
		{
			ItemObject banner = MBObjectManager.Instance.GetObjectTypeList<ItemObject>().FirstOrDefault(item => item.IsBannerItem && item.Culture == culture);
			// If no banner found for culture, get first banner found
			banner ??= MBObjectManager.Instance.GetObjectTypeList<ItemObject>().FirstOrDefault(item => item.IsBannerItem);
			return new EquipmentElement(banner, null, null, false);
		}

		public virtual void InitPlayerLives(NetworkCommunicator player, MissionPeer peer)
		{
			if (!ScenarioPersistentData.Instance.PlayerUsedLives.ContainsKey(player))
			{
				ScenarioPersistentData.Instance.PlayerUsedLives.Add(player, 0);
			}

			if (!ScenarioPersistentData.Instance.PlayerRemainingLives.ContainsKey(player))
			{
				ScenarioPersistentData.Instance.PlayerRemainingLives.Add(player, SpawnLogic.MaxLives[(int)peer.Team.Side]);
			}
		}

		public virtual void UpdatePlayerLives(NetworkCommunicator player, MissionPeer peer)
		{
			RespawnStrategy respawnStrategy = SpawnLogic.RespawnStrategies[(int)peer.Team.Side];

			ScenarioPersistentData.Instance.PlayerUsedLives[player]++;

			if (ScenarioPersistentData.Instance.PlayerUsedLives[player] <= 1)
			{
				SyncLivesToPeer(player);
				return;
			}

			if (respawnStrategy == RespawnStrategy.MaxLivesPerTeam)
			{
				ScenarioPersistentData.Instance.TeamRemainingLives[peer.Team.Side]--;
				string log = $"{ScenarioPersistentData.Instance.TeamRemainingLives[peer.Team.Side]} lives remaining for {_cultures[(int)peer.Team.Side].Name}.";
				Log(log, LogLevel.Information);
				SyncLivesToAllPeers(peer.Team.Side);
			}
			else if (respawnStrategy == RespawnStrategy.MaxLivesPerPlayer)
			{
				ScenarioPersistentData.Instance.PlayerRemainingLives[player]--;
				SyncLivesToPeer(player);
			}
		}

		public virtual void UpdateBotControlState(MissionPeer player, NetworkCommunicator networkPeer)
		{
			// Check if >= 0 to prevent crash
			if (player.BotsUnderControlAlive >= 0 && player.BotsUnderControlTotal >= 0)
			{
				GameNetwork.BeginBroadcastModuleEvent();
				GameNetwork.WriteMessage(new BotsControlledChange(networkPeer, player.BotsUnderControlAlive, player.BotsUnderControlTotal));
				GameNetwork.EndBroadcastModuleEvent(GameNetwork.EventBroadcastFlags.None, null);
				Mission.Current.GetMissionBehavior<ScenarioClientBehavior>().OnBotsControlledChanged(player, player.BotsUnderControlAlive, player.BotsUnderControlTotal);
			}

			// TODO : rework assignation of spawned formations to prevent going over 10
			if (ScenarioPersistentData.Instance.PlayerUsedLives.ContainsKey(networkPeer) && ScenarioPersistentData.Instance.PlayerUsedLives[networkPeer] > 0) return;

			if (player.Team == Mission.Current.AttackerTeam && Mission.Current.NumOfFormationsSpawnedTeamOne < 10)
			{
				Mission.Current.NumOfFormationsSpawnedTeamOne++;
			}
			else if (Mission.Current.NumOfFormationsSpawnedTeamTwo < 10)
			{
				Mission.Current.NumOfFormationsSpawnedTeamTwo++;
			}
			GameNetwork.BeginBroadcastModuleEvent();
			GameNetwork.WriteMessage(new SetSpawnedFormationCount(Mission.Current.NumOfFormationsSpawnedTeamOne, Mission.Current.NumOfFormationsSpawnedTeamTwo));
			GameNetwork.EndBroadcastModuleEvent(GameNetwork.EventBroadcastFlags.None, null);
		}

		public virtual void SpawnBots(Team team)
		{
			RespawnStrategy respawnStrategy = SpawnLogic.RespawnStrategies[(int)team.Side];
			int currentBots = team.ActiveAgents.Count;
			int nbBotsToSpawn = team.Side == BattleSideEnum.Attacker ?
				OptionType.NumberOfBotsTeam1.GetIntValue(MultiplayerOptionsAccessMode.CurrentMapOptions) :
				OptionType.NumberOfBotsTeam2.GetIntValue(MultiplayerOptionsAccessMode.CurrentMapOptions);
			nbBotsToSpawn -= currentBots;
			if (respawnStrategy == RespawnStrategy.MaxLivesPerTeam && _haveBotsBeenSpawned[(int)team.Side])
			{
				nbBotsToSpawn = Math.Min(nbBotsToSpawn, ScenarioPersistentData.Instance.TeamRemainingLives[team.Side]);
			}
			if (nbBotsToSpawn > 0)
			{
				for (int i = 0; i < nbBotsToSpawn; i++)
				{
					BasicCharacterObject troopCharacter = MultiplayerClassDivisions.GetMPHeroClasses(_cultures[(int)team.Side]).ToList().GetRandomElement().TroopCharacter;
					MatrixFrame? spawnLocation = GetBotSpawnLocation(team, troopCharacter.HasMount());
					SpawnHelper.SpawnBot(team, _cultures[(int)team.Side], troopCharacter, spawnLocation);
				}
				if (respawnStrategy == RespawnStrategy.MaxLivesPerTeam && _haveBotsBeenSpawned[(int)team.Side])
				{
					ScenarioPersistentData.Instance.TeamRemainingLives[team.Side] -= nbBotsToSpawn;
					string log = $"{ScenarioPersistentData.Instance.TeamRemainingLives[team.Side]} lives remaining for {_cultures[(int)team.Side].Name}.";
					Log(log, LogLevel.Information);
					SyncLivesToAllPeers(team.Side);

				}
				Log($"Spawned {nbBotsToSpawn} bots for {team.Side} side. {ScenarioPersistentData.Instance.TeamRemainingLives[team.Side]} lives remaining for team.", LogLevel.Debug);
			}

			_haveBotsBeenSpawned[(int)team.Side] = true;
		}

		public virtual bool CanBotSpawn(Team team)
		{
			if (GameNetwork.NetworkPeers.Count > 5) return false;

			switch (SpawnLogic.RespawnStrategies[(int)team.Side])
			{
				case RespawnStrategy.NoRespawn:
					if (_haveBotsBeenSpawned[(int)team.Side]) return false;
					break;
				case RespawnStrategy.MaxLivesPerTeam:
					if (_haveBotsBeenSpawned[(int)team.Side] && ScenarioPersistentData.Instance.TeamRemainingLives[team.Side] <= 0) return false;
					break;
			}

			return _spawningTimer >= _timeBeforeSpawn;
		}

		public virtual bool CanPlayerSpawn(NetworkCommunicator player, MissionPeer peer)
		{
			return ScenarioAllowPlayerSpawn(player, peer) && MenuAllowPlayerSpawn(player);
		}

		public virtual bool ScenarioAllowPlayerSpawn(NetworkCommunicator player, MissionPeer peer)
		{
			if (peer.Team.Side != BattleSideEnum.Defender && peer.Team.Side != BattleSideEnum.Attacker)
			{
				return false;
			}

			if (!ScenarioPersistentData.Instance.PlayerUsedLives.ContainsKey(player) || !ScenarioPersistentData.Instance.PlayerRemainingLives.ContainsKey(player))
			{
				InitPlayerLives(player, peer);
			}

			switch (SpawnLogic.RespawnStrategies[(int)peer.Team.Side])
			{
				case RespawnStrategy.NoRespawn:
					if (ScenarioPersistentData.Instance.PlayerUsedLives[player] > 0) return false;
					break;
				case RespawnStrategy.MaxLivesPerTeam:
					if (ScenarioPersistentData.Instance.TeamRemainingLives[peer.Team.Side] - _playersToRespawn.Count <= 0 
						&& ScenarioPersistentData.Instance.PlayerUsedLives[player] > 0) return false;
					break;
				case RespawnStrategy.MaxLivesPerPlayer:
					if (ScenarioPersistentData.Instance.PlayerRemainingLives[player] <= 0) return false;
					break;
			}

			switch (SpawnLogic.LocationStrategies[(int)peer.Team.Side])
			{
				case LocationStrategy.Banners:
					if (!FlagUsableForTeam(peer.Team)) return false;
					break;
				default: break;
			}

			return true;
		}

		public virtual bool MenuAllowPlayerSpawn(NetworkCommunicator player)
		{
			if (UsePlayerSpawnMenu)
			{
				PlayerAssignment playerAssignment = PlayerSpawnMenu.Instance.GetPlayerAssignment(player);
				if (playerAssignment?.Character == null || !playerAssignment.CanSpawn || playerAssignment.TimeBeforeSpawn > 0f)
				{
					return false;
				}
			}

			return true;
		}

		public bool FlagUsableForTeam(Team team)
		{
			FlagTracker flagTracker = FlagTrackerBehavior.FlagTrackers.Find(flag => flag.Team == team);
			if (flagTracker == null)
			{
				return false;
			}
			else if (team.Side != flagTracker.FlagZone.Owner)
			{
				return false;
			}
			return true;
		}

		public virtual bool CanPlayerSelectCharacter(NetworkCommunicator player, BasicCharacterObject character)
		{
			return true;
		}

		public virtual bool CanPlayerSelectLocation(NetworkCommunicator player, SpawnLocation location)
		{
			return true;
		}

		public virtual MatrixFrame? GetPlayerSpawnLocation(NetworkCommunicator player, bool hasMount = false)
		{
			MatrixFrame? position = null;
			bool firstSpawn = ScenarioPersistentData.Instance.PlayerUsedLives[player] == 0;
			MissionPeer peer = player.GetComponent<MissionPeer>();
			Team playerTeam = peer?.Team;
			int playerSide = (int)(playerTeam?.Side ?? BattleSideEnum.None);

			LocationStrategy locationStrategy = firstSpawn ? SpawnLogic.LocationStrategies[playerSide] : SpawnLogic.RespawnLocationStrategies[playerSide];

			switch (locationStrategy)
			{
				case LocationStrategy.Spawnpoint:
					position = GetTagLocation(playerTeam, hasMount, firstSpawn);
					break;
				case LocationStrategy.Banners:
					position = GetFlagLocation(playerTeam);
					break;
				case LocationStrategy.Zones:
					position = playerTeam != null ? GetZoneSpawnLocation(playerTeam, hasMount) : null;
					break;
				//case LocationStrategy.PlayerChoice:
				//	position = GetPlayerSelectedLocation(peer);
				//	break;
			}

			return position;
		}

		public virtual MatrixFrame? GetBotSpawnLocation(Team team, bool hasMount = false)
		{
			MatrixFrame? position = null;
			bool firstSpawn = !_haveBotsBeenSpawned[(int)team.Side];

			switch (SpawnLogic.LocationStrategies[(int)team.Side])
			{
				case LocationStrategy.Spawnpoint:
					position = GetTagLocation(team, hasMount, firstSpawn);
					break;
				case LocationStrategy.Banners:
					position = GetFlagLocation(team);
					break;
				case LocationStrategy.Zones:
					position = GetZoneSpawnLocation(team, hasMount);
					break;
				default:
					position = GetTagLocation(team, hasMount, firstSpawn);
					break;
			}

			return position;
		}

		public virtual MatrixFrame? GetTagLocation(Team team, bool mounted = false, bool initialSpawn = false)
		{
			return DefaultSpawnFrameBehavior.GetSpawnFrame(team, mounted, initialSpawn);
		}

		/// <summary>
		/// Spawns within one of the team's spawn zones (SpawnLogic Attacker/DefenderSpawnZones),
		/// facing the first zone of the opposite side so teams spawn facing each other.
		/// Returns null when no zone is defined or resolvable (caller falls back to its default).
		/// </summary>
		public virtual MatrixFrame? GetZoneSpawnLocation(Team team, bool hasMount = false)
		{
			List<ValueSource<Zone>> zones = team.Side == BattleSideEnum.Attacker ? SpawnLogic.AttackerSpawnZones : SpawnLogic.DefenderSpawnZones;
			List<ValueSource<Zone>> enemyZones = team.Side == BattleSideEnum.Attacker ? SpawnLogic.DefenderSpawnZones : SpawnLogic.AttackerSpawnZones;
			if (zones == null || zones.Count == 0) return null;

			Zone zone = zones[MBRandom.RandomInt(0, zones.Count)].Resolve();
			if (zone == null) return null;

			Vec3 center = zone.ResolveCenter(null);
			Vec3 randomPosition = CoreUtils.GetRandomPositionWithinRadius(center, zone.Radius, true);

			// Face the enemy's zone so the teams spawn facing each other.
			Vec3 facingTarget = enemyZones != null && enemyZones.Count > 0 ? enemyZones[0].Resolve()?.ResolveCenter(null) ?? center : center;
			Vec3 direction = facingTarget - randomPosition;
			direction.z = 0f;
			if (direction.LengthSquared < 0.001f) direction = new Vec3(0f, 1f, 0f);
			direction.Normalize();

			Mat3 rotation = Mat3.CreateMat3WithForward(in direction);
			rotation.OrthonormalizeAccordingToForwardAndKeepUpAsZAxis();
			return new MatrixFrame(rotation, randomPosition);
		}

		public virtual MatrixFrame? GetFlagLocation(Team team)
		{
			FlagTracker flag = FlagTrackerBehavior.FlagTrackers.Find(flag => flag.Team == team);
			if (flag == null)
			{
				return null;
			}
			return flag.GetPosition();
		}

		public virtual MatrixFrame? GetPlayerSelectedLocation(MissionPeer player)
		{
			return ScenarioPersistentData.Instance.SelectedLocations[player.GetNetworkPeer()]?.Position ?? GetFlagLocation(player.Team) ?? GetTagLocation(player.Team);
		}

		public virtual void SetPlayerSelectedLocation(MissionPeer player, SpawnLocation spawnLocation)
		{
			ScenarioPersistentData.Instance.SelectedLocations[player.GetNetworkPeer()] = spawnLocation;
		}

		public virtual bool AllowExternalSpawn()
		{
			return _spawningTimer >= _timeBeforeSpawn;
		}

		public virtual void StartSpawnSession()
		{
			_spawningTimer = 0;
			_playersToRespawn = new List<NetworkCommunicator>();
			_timeBeforeSpawn = SpawnLogic.TimeBeforeSpawn.Resolve();
			_timeBeforeRespawn = SpawnLogic.TimeBeforeRespawn.Resolve();
			// Init available cultures based on current act
			string cultureAttacker = CurrentAct.ActSettings.TWOptions[OptionType.CultureTeam1].ToString();
			string cultureDefender = CurrentAct.ActSettings.TWOptions[OptionType.CultureTeam2].ToString();
			_cultures = new BasicCultureObject[2]
			{
				MBObjectManager.Instance.GetObject<BasicCultureObject>(cultureDefender),
				MBObjectManager.Instance.GetObject<BasicCultureObject>(cultureAttacker)
			};

			// Reset bot spawn state
			_haveBotsBeenSpawned = new bool[2] { false, false };

			// Reset selected locations
			ScenarioPersistentData.Instance.SelectedLocations = new Dictionary<NetworkCommunicator, SpawnLocation>();

			// Reset player used lives
			ScenarioPersistentData.Instance.PlayerUsedLives = new Dictionary<NetworkCommunicator, int>();

			// Reset or add lives to Players/Teams
			if (SpawnLogic.KeepLivesFromPreviousAct.Resolve())
			{
				List<NetworkCommunicator> players = ScenarioPersistentData.Instance.PlayerRemainingLives.Keys.ToList();
				foreach (NetworkCommunicator player in players)
				{
					BattleSideEnum side = player.GetComponent<MissionPeer>()?.Team?.Side ?? BattleSideEnum.None;
					int livesToAdd = side == BattleSideEnum.None ? 0 : SpawnLogic.MaxLives[(int)side];
					ScenarioPersistentData.Instance.PlayerRemainingLives[player] += livesToAdd;
				}
				if (ScenarioPersistentData.Instance.TeamRemainingLives.ContainsKey(Mission.Current.DefenderTeam.Side))
				{
					ScenarioPersistentData.Instance.TeamRemainingLives[Mission.Current.DefenderTeam.Side] += SpawnLogic.MaxLives[(int)BattleSideEnum.Defender];
				}
				else
				{
					ScenarioPersistentData.Instance.TeamRemainingLives.Add(Mission.Current.DefenderTeam.Side, SpawnLogic.MaxLives[(int)BattleSideEnum.Defender]);
				}
				if (ScenarioPersistentData.Instance.TeamRemainingLives.ContainsKey(Mission.Current.AttackerTeam.Side))
				{
					ScenarioPersistentData.Instance.TeamRemainingLives[Mission.Current.AttackerTeam.Side] += SpawnLogic.MaxLives[(int)BattleSideEnum.Attacker];
				}
				else
				{
					ScenarioPersistentData.Instance.TeamRemainingLives.Add(Mission.Current.AttackerTeam.Side, SpawnLogic.MaxLives[(int)BattleSideEnum.Attacker]);
				}
			}
			else
			{
				ScenarioPersistentData.Instance.PlayerRemainingLives = new Dictionary<NetworkCommunicator, int>();
				ScenarioPersistentData.Instance.TeamRemainingLives = new Dictionary<BattleSideEnum, int> {
					{ BattleSideEnum.Defender, SpawnLogic.MaxLives[(int)BattleSideEnum.Defender] },
					{ BattleSideEnum.Attacker, SpawnLogic.MaxLives[(int)BattleSideEnum.Attacker] }
				};
			}

			// Clone menu from SpawnLogic, so we avoid unintended changes to original object.
			if (!SpawnLogic.PlayerSpawnMenu.Teams.IsEmpty()) PlayerSpawnMenu.Instance = SpawnLogic.PlayerSpawnMenu.Clone();

			// Use the player spawn menu only in PlayerSelection mode AND when it is defined.
			// Auto mode skips menus entirely: characters are assigned by the configured auto rule.
			UsePlayerSpawnMenu = PlayerSpawnBehavior != null
				&& SpawnLogic.CharacterAssignment == CharacterAssignmentMode.PlayerSelection
				&& !SpawnLogic.PlayerSpawnMenu.Teams.IsEmpty();

			if (UsePlayerSpawnMenu)
			{
				// Broadcast the updated player spawn menu to all players
				PlayerSpawnMenuMsg.SendPlayerSpawnMenuToAll();

				// After an act change, re-map every player to the new menu's team of their side, otherwise their menu is empty and respawn
				// has no valid assignment. Formation and character stay unassigned - players pick
				// their troop in the menu. Must run after the menu sync (the client resolves the
				// team by index in the fresh menu) and before any other team notification.
				ReassignPlayersToMenuTeams();

				// Team auto-assignment runs after the menu sync: it notifies PlayerSpawnMenu through
				// MissionPeer.OnTeamChanged -> SetPlayerTeam, which makes the client open the menu -
				// clients must have the new menu before those team notifications arrive.
				if (SpawnLogic.TeamAssignment == TeamAssignmentMode.Auto) ApplyTeamAssignment();

				if(SpawnLogic.OfficerSelection == OfficerSelectionStrategy.PlayerVote)
				{
					PlayerSpawnBehavior.StartElectionCountdown(_timeBeforeSpawn, false);
				}
				else if (SpawnLogic.OfficerSelection == OfficerSelectionStrategy.RandomOfficer)
				{
					PlayerSpawnBehavior.StartElectionCountdown(_timeBeforeSpawn, true);
				}

				PlayerSpawnBehavior.StartSpawnSession(_timeBeforeSpawn, -1);
			}
			else
			{
				if (SpawnLogic.TeamAssignment == TeamAssignmentMode.Auto) ApplyTeamAssignment();
				SpawnComponent.ToggleUpdatingSpawnEquipment(true);
			}

			SpawnEnabled = true;
			Log(GetType().Name + " - StartSpawnSession", LogLevel.Debug);
		}

		public virtual void SyncLivesToPeer(NetworkCommunicator player)
		{
			MissionPeer peer = player?.GetComponent<MissionPeer>();
			BattleSideEnum side = peer?.Team?.Side ?? BattleSideEnum.None;
			RespawnStrategy respawnStrategy = side == BattleSideEnum.Attacker || side == BattleSideEnum.Defender
				? SpawnLogic.RespawnStrategies[(int)side]
				: RespawnStrategy.NoRespawn;

			int teamRemainingLives = 0;
			int playerRemainingLives = 0;

			switch (respawnStrategy)
			{
				case RespawnStrategy.MaxLivesPerTeam:
					teamRemainingLives = GetRemainingLives(side);
					break;
				case RespawnStrategy.MaxLivesPerPlayer:
					ScenarioPersistentData.Instance.PlayerRemainingLives.TryGetValue(player, out playerRemainingLives);
					break;
			}

			GameNetwork.BeginModuleEventAsServer(player);
			GameNetwork.WriteMessage(new SyncScenarioLivesMessage(respawnStrategy, teamRemainingLives, playerRemainingLives));
			GameNetwork.EndModuleEventAsServer();
		}

		public virtual void SyncLivesToAllPeers(BattleSideEnum side)
		{
			foreach (NetworkCommunicator peer in GameNetwork.NetworkPeers)
			{
				if (!peer.IsSynchronized)
				{
					continue;
				}

				MissionPeer missionPeer = peer.GetComponent<MissionPeer>();
				if (missionPeer?.Team?.Side != side)
				{
					continue;
				}

				SyncLivesToPeer(peer);
			}
		}

		/// <summary>Server-side team assignment (TeamAssignment = Auto), applied at spawn session start
		/// before any player spawns. MissionPeer.Team's setter propagates the change (agents, gold, UI).</summary>
		private void ApplyTeamAssignment()
		{
			switch (SpawnLogic.TeamAutoRule)
			{
				case TeamAutoAssignmentRule.AllAttackers:
					foreach (NetworkCommunicator peer in GameNetwork.NetworkPeers)
					{
						MissionPeer mp = peer?.GetComponent<MissionPeer>();
						if (mp != null) mp.Team = Mission.Current.AttackerTeam;
					}
					break;

				case TeamAutoAssignmentRule.AllDefenders:
					foreach (NetworkCommunicator peer in GameNetwork.NetworkPeers)
					{
						MissionPeer mp = peer?.GetComponent<MissionPeer>();
						if (mp != null) mp.Team = Mission.Current.DefenderTeam;
					}
					break;

				case TeamAutoAssignmentRule.Balanced:
					{
						// Team select is suppressed in Auto mode, so peers have no team yet unless an
						// admin moved them: assign every teamless peer first, always to the side with
						// the fewest players, so both sides fill up evenly.
						foreach (NetworkCommunicator peer in GameNetwork.NetworkPeers)
						{
							MissionPeer mp = peer?.GetComponent<MissionPeer>();
							if (mp != null && mp.Team == null) mp.Team = GetAutoAssignTargetTeam();
						}

						// Move players from the bigger side to the smaller one until both differ by at most one.
						List<MissionPeer> attackers = new List<MissionPeer>();
						List<MissionPeer> defenders = new List<MissionPeer>();
						foreach (NetworkCommunicator peer in GameNetwork.NetworkPeers)
						{
							MissionPeer mp = peer?.GetComponent<MissionPeer>();
							if (mp?.Team == null) continue;
							if (mp.Team == Mission.Current.AttackerTeam) attackers.Add(mp);
							else if (mp.Team == Mission.Current.DefenderTeam) defenders.Add(mp);
						}
						while (attackers.Count - defenders.Count > 1)
						{
							MissionPeer mover = attackers[attackers.Count - 1];
							attackers.RemoveAt(attackers.Count - 1);
							mover.Team = Mission.Current.DefenderTeam;
							defenders.Add(mover);
						}
						while (defenders.Count - attackers.Count > 1)
						{
							MissionPeer mover = defenders[defenders.Count - 1];
							defenders.RemoveAt(defenders.Count - 1);
							mover.Team = Mission.Current.AttackerTeam;
							attackers.Add(mover);
						}
					}
					break;
			}
		}

		/// <summary>Re-maps every synchronized player to the new menu's team matching their native
		/// team's side. Runs when the spawn menu is replaced (act change in PlayerSelection mode).</summary>
		private void ReassignPlayersToMenuTeams()
		{
			foreach (NetworkCommunicator peer in GameNetwork.NetworkPeers)
			{
				if (!peer.IsSynchronized) continue;
				BattleSideEnum side = peer.GetComponent<MissionPeer>()?.Team?.Side ?? BattleSideEnum.None;
				if (side == BattleSideEnum.None) continue;
				PlayerTeam team = PlayerSpawnMenu.Instance.Teams.FirstOrDefault(t => t.TeamSide == side);
				if (team == null) continue;
				PlayerSpawnMenu.Instance.SetPlayerTeam(peer, team);
			}
		}

		/// <summary>Returns the team a peer should be auto-assigned to: the side with the fewest
		/// human players. Ties go to attackers so a batch assignment alternates sides.</summary>
		private Team GetAutoAssignTargetTeam()
		{
			int attackers = 0;
			int defenders = 0;
			foreach (NetworkCommunicator peer in GameNetwork.NetworkPeers)
			{
				MissionPeer mp = peer?.GetComponent<MissionPeer>();
				if (mp?.Team == null) continue;
				if (mp.Team == Mission.Current.AttackerTeam) attackers++;
				else if (mp.Team == Mission.Current.DefenderTeam) defenders++;
			}
			return defenders < attackers ? Mission.Current.DefenderTeam : Mission.Current.AttackerTeam;
		}

		/// <summary>Assigns a team to peers joining while the spawn session is already running
		/// (TeamAssignment = Auto), following TeamAutoRule like the initial ApplyTeamAssignment.</summary>
		private void CheckForLateJoinersWithoutTeam()
		{
			foreach (NetworkCommunicator peer in GameNetwork.NetworkPeers)
			{
				// Only synchronized peers: they already received the spawn menu from
				// PlayerSpawnBehavior.HandleLateNewClientAfterSynchronized, which must arrive before
				// the team notifications below (they make the client open the spawn menu).
				if (!peer.IsSynchronized) continue;

				MissionPeer mp = peer?.GetComponent<MissionPeer>();
				if (mp == null || mp.Team != null) continue;

				switch (SpawnLogic.TeamAutoRule)
				{
					case TeamAutoAssignmentRule.AllAttackers:
						mp.Team = Mission.Current.AttackerTeam;
						break;
					case TeamAutoAssignmentRule.AllDefenders:
						mp.Team = Mission.Current.DefenderTeam;
						break;
					default:
						mp.Team = GetAutoAssignTargetTeam();
						break;
				}

				// The team change creates the peer's assignment with spawn disabled: mirror
				// StartSpawnSession so the late joiner can actually spawn once it picks a character.
				if (UsePlayerSpawnMenu && PlayerSpawnBehavior.SpawnInProgress)
				{
					PlayerSpawnMenu.Instance.UpdateSpawnStatus(peer, true, PlayerSpawnBehavior.SpawnWaitTimeAfterSelection);
				}

				Log($"{peer.UserName} joined mid-session - auto-assigned to team {mp.Team.Side}", LogLevel.Debug);
			}
		}

		public virtual void EndSpawnSession()
		{
			if (!UsePlayerSpawnMenu)
			{
				SpawnComponent.ToggleUpdatingSpawnEquipment(false);
			}
			SpawnEnabled = false;
			Log(GetType().Name + " - EndSpawnSession", LogLevel.Debug);
		}

		public virtual void PauseSpawnSession()
		{
			if(!UsePlayerSpawnMenu)
			{
				SpawnComponent.ToggleUpdatingSpawnEquipment(false);
			}
			SpawnEnabled = false;
			Log(GetType().Name + " - PauseSpawnSession", LogLevel.Debug);
		}

		public virtual void ResumeSpawnSession()
		{
			if(!UsePlayerSpawnMenu)
			{
				SpawnComponent.ToggleUpdatingSpawnEquipment(true);
			}
			SpawnEnabled = true;
			Log(GetType().Name + " - ResumeSpawnSession", LogLevel.Debug);
		}

		public virtual void OnClearScene()
		{
			Log(GetType().Name + " - OnClearScene", LogLevel.Debug);
		}

		public virtual void OnLoadScene()
		{
			Log(GetType().Name + " - OnLoadScene", LogLevel.Debug);
		}

		public virtual void OnSpawn(Agent agent)
		{
			Log(GetType().Name + " - OnSpawn - " + agent.Name, LogLevel.Debug);
		}

		public virtual void OnDespawn(Agent agent)
		{
			Log(GetType().Name + " - OnDespawn - " + agent.Name, LogLevel.Debug);
		}
	}
}
