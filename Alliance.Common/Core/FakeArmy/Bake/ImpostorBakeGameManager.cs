#if !SERVER
using System;
using Alliance.Common.Core.Utils;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.CustomBattle;
using TaleWorlds.MountAndBlade.Source.Missions;
using TaleWorlds.MountAndBlade.View.MissionViews;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy.Bake
{
	/// <summary>
	/// Kit-path host for the impostor bake mission: creates a Game at the initial menu (no
	/// Game exists there yet) and opens the bake mission straight away (no troop selection,
	/// mirroring the benchmark's game manager). Only the MP lobby path skips this class - it
	/// opens the mission inside the already-running MP game.
	/// </summary>
	public class ImpostorBakeGameManager : MBGameManager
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
			ImpostorBakeMissions.OpenBakeMission();
		}
	}

	/// <summary>Opens the bake mission (kit game-manager path and MP lobby path share it).</summary>
	public static class ImpostorBakeMissions
	{
		/// <summary>Tiny native scene: instant load, no armies/deployment - the bake only needs
		/// a render pump and a screen for the overlay (MP battle maps assert on deployment).</summary>
		internal const string SceneId = "character_menu_new";

		public static void OpenBakeMission()
		{
			try
			{
				Factions.Instance.RefreshAvailablecultures();
				Log($"[ImpostorBake] opening bake mission on scene '{SceneId}'...", LogLevel.Warning);
				Mission mission = MissionState.OpenNew("ImpostorBake", new MissionInitializerRecord(SceneId)
				{
					DoNotUseLoadingScreen = false,
					PlayingInCampaignMode = false,
					SceneLevels = "",
					DecalAtlasGroup = 2
				}, (Mission missionController) => new MissionBehavior[3]
				{
					new MissionMainAgentController(), // required or the global chat log NREs on Enter
					new ImpostorBakeMissionBehavior(),
					new ImpostorBakeMissionView()
				});
				Log(mission != null ? "[ImpostorBake] bake mission opened." : "[ImpostorBake] bake mission open returned null.", LogLevel.Warning);
			}
			catch (Exception ex)
			{
				Log($"[ImpostorBake] bake mission launch failed: {ex}", LogLevel.Error);
			}
		}
	}
}
#endif
