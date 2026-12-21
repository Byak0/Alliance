#if !SERVER
using System;
using System.Collections.Generic;
using TaleWorlds.Core;
using TaleWorlds.InputSystem;
using TaleWorlds.MountAndBlade;
using Alliance.Common.Core.Utils;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy.Bake
{
	/// <summary>
	/// Kit-path bake: reloads the character catalog, re-enumerates the missing atlases, queues
	/// them into FakeImpostorCache (the pipeline itself is pumped by the host's
	/// OnApplicationTick) and ends the mission once the queue drains. Skippable with the End
	/// key (kit only); progress statics live in ImpostorBakeController.
	/// </summary>
	public class ImpostorBakeMissionBehavior : MissionBehavior
	{
		/// <summary>First mission ticks are still scene/streaming setup.</summary>
		private const int MinFramesBeforeStart = 30;

		private enum Phase { Pending, Baking, Done }
		private Phase _phase;
		private int _frames;
		private int _total;
		private int _failed;
		private bool _ended;

		public override MissionBehaviorType BehaviorType => MissionBehaviorType.Other;

		public override void AfterStart()
		{
			base.AfterStart();
			try
			{
				// EndMissionInternal asserts until the initial-spawn bookkeeping completed, and
				// OnInitialSpawnCompleted dereferences the teams: create neutral, agent-less
				// teams so an agent-less mission can end cleanly.
				Mission.Teams.Add(BattleSideEnum.Attacker, uint.MaxValue, uint.MaxValue);
				Mission.Teams.Add(BattleSideEnum.Defender, uint.MaxValue, uint.MaxValue);
				Mission.PlayerTeam = Mission.AttackerTeam;
			}
			catch (Exception ex)
			{
				Log($"[ImpostorBake] team creation failed ({ex.Message}) - the end-mission assert may show up.", LogLevel.Warning);
			}
		}

		public override void OnBehaviorInitialize()
		{
			base.OnBehaviorInitialize();
			// Cover the scene before the enumeration: the mission is a loading screen.
			ImpostorBakeController.Start(0);
		}

		public override void OnRemoveBehavior()
		{
			base.OnRemoveBehavior();
			ImpostorBakeController.End("mission removed");
			ImpostorBakeTrigger.NotifyBakeEnded();
			// Idempotent teardown on the normal path too (EndMission already did it): releases
			// the bake session's tableaus/textures while the scene is still alive.
			try
			{
				FakeImpostorCache.OnMissionEnded();
			}
			catch (Exception ex)
			{
				Log($"[ImpostorBake] cache teardown failed ({ex.Message}).", LogLevel.Warning);
			}
		}

		public override void OnPreDisplayMissionTick(float dt)
		{
			base.OnPreDisplayMissionTick(dt);
			_frames++;
			switch (_phase)
			{
				case Phase.Pending:
					if (_frames < MinFramesBeforeStart) return;
					StartBake();
					break;
				case Phase.Baking:
					// Kit sessions only: skipping an MP bake would leave the lobby un-baked.
					if (!ImpostorBakeController.IsMpSession && Input.IsKeyPressed(InputKey.End))
					{
						Log("[ImpostorBake] bake skipped by the user (End key).", LogLevel.Warning);
						EndMission("skipped");
						break;
					}
					ImpostorBakeController.Tick(dt);
					if (ImpostorBakeController.Finished)
					{
						Log($"[ImpostorBake] impostor bake ended ({ImpostorBakeController.FinishReason}): {ImpostorBakeController.Completed}/{_total} atlas(es) persisted to disk.", LogLevel.Warning);
						EndMission(ImpostorBakeController.FinishReason);
					}
					break;
			}
		}

		private void StartBake()
		{
			_phase = Phase.Done;
			ImpostorBakeController.Start(0);
			// The menu-time merged character XML is module-dependent and can miss content
			// characters: reload the catalog now that the game is up, then re-enumerate.
			AllianceData.Instance.ReloadCharacters();
			FakeImpostorPreflight.Refresh();
			List<FakeImpostorPreflight.BakeRequest> missing = FakeImpostorPreflight.GetMissingKeys();
			if (missing.Count == 0)
			{
				Log("[ImpostorBake] nothing to bake - ending the mission immediately.", LogLevel.Warning);
				ImpostorBakeController.Start(0);
				ImpostorBakeController.End("nothing to bake");
				EndMission("nothing to bake");
				return;
			}
			_total = 0;
			_failed = 0;
			foreach (FakeImpostorPreflight.BakeRequest request in missing)
			{
				if (FakeImpostorCache.TryEnqueueGeneration(request.Character, request.CultureId, request.SwapColors, request.EquipmentSeed)) _total++;
				else _failed++;
			}
			if (_total == 0)
			{
				Log("[ImpostorBake] every key was already cached/queued - nothing to bake.", LogLevel.Warning);
				ImpostorBakeController.Start(0);
				ImpostorBakeController.End("nothing to bake");
				EndMission("nothing to bake");
				return;
			}
			Log($"[ImpostorBake] baking {_total} impostor atlas(es) ({_failed} skipped: duplicate keys or already cached/queued).", LogLevel.Warning);
			ImpostorBakeController.Start(_total);
			_phase = Phase.Baking;
		}

		/// <summary>EndMission is a plain state flip - safe at any point. Our agent-less mission
		/// never runs a spawn logic, so complete the native initial-spawn bookkeeping per side
		/// first (only when the team exists - the native implementation dereferences it).</summary>
		private void EndMission(string reason)
		{
			if (_ended) return;
			_ended = true;
			_phase = Phase.Done;
			ImpostorBakeController.End(reason);
			try
			{
				// Release the bake session's engine resources BEFORE the scene dies.
				FakeImpostorCache.OnMissionEnded();
			}
			catch (Exception ex)
			{
				Log($"[ImpostorBake] cache teardown failed ({ex.Message}).", LogLevel.Warning);
			}
			if (Mission != null)
			{
				TryCompleteInitialSpawn(BattleSideEnum.Attacker);
				TryCompleteInitialSpawn(BattleSideEnum.Defender);
			}
			Mission?.EndMission();
			Log($"[ImpostorBake] bake mission ended ({reason}).", LogLevel.Warning);
		}

		private void TryCompleteInitialSpawn(BattleSideEnum side)
		{
			Team team = side == BattleSideEnum.Attacker ? Mission.AttackerTeam : Mission.DefenderTeam;
			if (team == null) return;
			try
			{
				Mission.OnInitialSpawnCompleted(side);
			}
			catch (Exception ex)
			{
				Log($"[ImpostorBake] OnInitialSpawnCompleted({side}) failed ({ex.Message}).", LogLevel.Debug);
			}
		}
	}
}
#endif
