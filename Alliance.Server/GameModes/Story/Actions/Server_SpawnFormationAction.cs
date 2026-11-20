using Alliance.Common.Core.Utils;
using Alliance.Common.Extensions.TroopSpawner.Models;
using Alliance.Common.Extensions.TroopSpawner.Utilities;
using Alliance.Common.GameModes.Story.Actions;
using Alliance.Common.GameModes.Story.Utilities;
using Alliance.Common.GameModes.Story.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.LinQuick;
using TaleWorlds.MountAndBlade;
using TaleWorlds.ObjectSystem;
using static Alliance.Common.GameModes.Story.Conditions.Condition;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Server.GameModes.Story.Actions
{
	/// <summary>
	/// Action for spawning agents.
	/// </summary>
	[OverrideAction(typeof(SpawnFormationAction))]
	public class Server_SpawnFormationAction : SpawnFormationAction
	{
		public Server_SpawnFormationAction() : base() { }

		public override ActionTask Execute(VariableStore context)
		{
			_ = SpawnAsync(context);
			return ActionTask.CompletedTask;
		}

		private async Task SpawnAsync(VariableStore context)
		{
			Team team = Side == BattleSideEnum.Defender ? Mission.Current.DefenderTeam : Mission.Current.AttackerTeam;
			string cultureId = Side == BattleSideEnum.Defender ? MultiplayerOptions.OptionType.CultureTeam2.GetStrValue() : MultiplayerOptions.OptionType.CultureTeam1.GetStrValue();
			BasicCultureObject culture = MBObjectManager.Instance.GetObject<BasicCultureObject>(cultureId);
			Formation formation = null;

			Zone spawnZoneObj = SpawnZone?.Resolve(context);
			Vec3 spawnCenter = spawnZoneObj != null ? spawnZoneObj.ResolveCenter(context) : Vec3.Zero;
			float spawnRadius = spawnZoneObj?.Radius ?? 0f;

			// Check if a player control this formation
			MissionPeer playerInCharge = FormationControlModel.Instance.GetControllerOfFormation(Formation, team);
			if (playerInCharge?.ControlledAgent == null)
			{
				int totalFormations = (int)FormationClass.NumberOfRegularFormations;

				// Get list of players in the same team
				List<NetworkCommunicator> candidates = GameNetwork.NetworkPeers.Where(peer => peer.GetComponent<MissionPeer>()?.Team == team).ToList();
				// Sort them by their index for consistent distribution
				candidates.OrderByQ(peer => peer.Index);
				// Limit the number of candidates to the number of formations
				int candidatesCount = Math.Min(candidates.Count, totalFormations);

				// Distribute the formation depending on number of players in the team
				if (candidatesCount > 1)
				{
					int baseFormationCountPerPlayer = totalFormations / candidatesCount;
					int remainingFormations = totalFormations % candidatesCount;

					int nbFormationAlreadyAssigned = 0;
					for (int i = 0; i < candidatesCount; i++)
					{
						// If there are remaining formations, assign one more to the first players
						int nbFormationForThisPlayer = baseFormationCountPerPlayer + (i < remainingFormations ? 1 : 0);

						if ((int)Formation < nbFormationAlreadyAssigned + nbFormationForThisPlayer)
						{
							playerInCharge = candidates[i].GetComponent<MissionPeer>();
							break;
						}
						nbFormationAlreadyAssigned += nbFormationForThisPlayer;
					}
				}
				else if (candidatesCount == 1)
				{
					playerInCharge = candidates[0].GetComponent<MissionPeer>();
				}

				if (playerInCharge != null)
				{
					FormationControlModel.Instance.AssignControlToPlayer(playerInCharge, team.TeamIndex, Formation, true);
				}
				else
				{
					Log("No player eligible to control formation " + Formation, LogLevel.Warning);
				}
			}

			// Spawn the various characters
			foreach (CharacterToSpawn characterToSpawn in Characters)
			{
				BasicCharacterObject character = MBObjectManager.Instance.GetObject<BasicCharacterObject>(characterToSpawn.CharacterId);
				float difficulty = SpawnHelper.DifficultyMultiplierFromLevel(characterToSpawn.Difficulty);
				int spawnCount = characterToSpawn.SpawnCount?.Resolve(context) ?? 0;
				int numberToSpawn = characterToSpawn.IsPercentage ? 
					SpawnHelper.GetTroopCountFromPercentage(spawnCount) : 
					spawnCount;

				for (int i = 0; i < numberToSpawn; i++)
				{
					try
					{
						// Calculate random position in the SpawnZone
						Vec3 randomSpawnPosition = CoreUtils.GetRandomPositionWithinRadius(spawnCenter, spawnRadius, true);
						MatrixFrame position = new MatrixFrame(Mat3.Identity, randomSpawnPosition);
						// Optional facing: orient spawned agents toward the given zone (e.g. the enemy spot).
						if (FaceTowards != null)
						{
							Zone faceZoneObj = FaceTowards.Resolve(context);
							if (faceZoneObj != null)
							{
								Vec3 faceCenter = faceZoneObj.ResolveCenter(context);
								Vec3 direction = faceCenter - randomSpawnPosition;
								direction.z = 0f;
								if (direction.LengthSquared > 0.001f)
								{
									direction.Normalize();
									Mat3 rotation = Mat3.CreateMat3WithForward(in direction);
									rotation.OrthonormalizeAccordingToForwardAndKeepUpAsZAxis();
									position = new MatrixFrame(rotation, randomSpawnPosition);
								}
							}
						}
						Agent agent = await SpawnHelper.SpawnBotAsync(team, culture, character, position,
							selectedFormation: (int)Formation, botDifficulty: difficulty, healthMultiplier: characterToSpawn.HealthMultiplier);
						if (agent != null)
						{
							formation = agent.Formation;
						}
					}
					catch (OperationCanceledException)
					{
						Log("Spawn operation was canceled.", LogLevel.Warning);
						return;
					}
					catch (Exception ex)
					{
						Log($"Failed to spawn agent: {ex.Message}", LogLevel.Error);
						return;
					}
				}
			}

			// Only update formation if spawn succeeded and formation is not null.
			if (formation != null)
			{
				switch (MoveOrder)
				{
					case MoveOrderType.Move:
						Zone dirZoneObj = Direction?.Resolve(context);
						Vec3 dirCenter = dirZoneObj != null ? dirZoneObj.ResolveCenter(context) : Vec3.Zero;
						float dirRadius = dirZoneObj?.Radius ?? 0f;
						Vec3 randomTargetPosition = CoreUtils.GetRandomPositionWithinRadius(dirCenter, dirRadius, true);
						WorldPosition target = randomTargetPosition.ToWorldPosition(Mission.Current.Scene);
						formation.SetMovementOrder(MovementOrder.MovementOrderMove(target));
						break;
					case MoveOrderType.Charge:
						formation.SetMovementOrder(MovementOrder.MovementOrderCharge);
						break;
					case MoveOrderType.Stop:
						formation.SetMovementOrder(MovementOrder.MovementOrderStop);
						break;
					case MoveOrderType.Retreat:
						formation.SetMovementOrder(MovementOrder.MovementOrderRetreat);
						break;
					case MoveOrderType.FallBack:
						formation.SetMovementOrder(MovementOrder.MovementOrderFallBack);
						break;
					case MoveOrderType.Advance:
						formation.SetMovementOrder(MovementOrder.MovementOrderAdvance);
						break;
				}

				switch (Disposition)
				{
					case ArrangementOrder.ArrangementOrderEnum.Line:
						formation.SetArrangementOrder(ArrangementOrder.ArrangementOrderLine);
						break;
					case ArrangementOrder.ArrangementOrderEnum.Loose:
						formation.SetArrangementOrder(ArrangementOrder.ArrangementOrderLoose);
						break;
					case ArrangementOrder.ArrangementOrderEnum.ShieldWall:
						formation.SetArrangementOrder(ArrangementOrder.ArrangementOrderShieldWall);
						break;
					case ArrangementOrder.ArrangementOrderEnum.Square:
						formation.SetArrangementOrder(ArrangementOrder.ArrangementOrderSquare);
						break;
					case ArrangementOrder.ArrangementOrderEnum.Scatter:
						formation.SetArrangementOrder(ArrangementOrder.ArrangementOrderScatter);
						break;
					case ArrangementOrder.ArrangementOrderEnum.Circle:
						formation.SetArrangementOrder(ArrangementOrder.ArrangementOrderCircle);
						break;
					case ArrangementOrder.ArrangementOrderEnum.Column:
						formation.SetArrangementOrder(ArrangementOrder.ArrangementOrderColumn);
						break;
					case ArrangementOrder.ArrangementOrderEnum.Skein:
						formation.SetArrangementOrder(ArrangementOrder.ArrangementOrderSkein);
						break;
				}
			}
		}
	}
}
