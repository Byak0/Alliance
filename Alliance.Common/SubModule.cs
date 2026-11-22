using Alliance.Common.Core.Utils;
using Alliance.Common.Extensions.AdvancedCombat.Behaviors;
using Alliance.Common.Extensions.BuildSystem.Configuration;
using Alliance.Common.GameModels;
using Alliance.Common.GameModes.Story;
using Alliance.Common.GameModes.Story.Scenarios;
using Alliance.Common.GameModes.Story.Utilities;
using BehaviorTreeWrapper;
using System.IO;
using TaleWorlds.Core;
using TaleWorlds.ModuleManager;
using TaleWorlds.MountAndBlade;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common
{
	public class SubModule : MBSubModuleBase
	{
		public const string ModuleId = "Alliance.Common";
		public static string CurrentModuleName = "Alliance";

		protected override void OnSubModuleLoad()
		{
			BuildPrefabCatalogManager.Initialize();
			Log("Alliance.Common initialized", LogLevel.Debug);
		}

		protected override void OnBeforeInitialModuleScreenSetAsRoot()
		{
			ScenarioSerializer.SerializeScenarioToXML(
				ExampleScenarios.DemoScenario(), 
				Path.Combine(ModuleHelper.GetModuleFullPath(CurrentModuleName), ScenarioManager.SCENARIO_FOLDER_NAME, "Demo.xml"));
		}

		public override void OnGameInitializationFinished(Game game)
		{
		}

		public override void OnBeforeMissionBehaviorInitialize(Mission mission)
		{
			mission.AddMissionBehavior(new BehaviorTreeMissionLogic());
			mission.AddMissionBehavior(new AL_MissionAgentHandler());
		}

		protected override void OnGameStart(Game game, IGameStarter gameStarter)
		{
			// Add our custom GameModels 
			//gameStarter.AddModel(new ExtendedAgentStatCalculateModel());
			gameStarter.AddModel(new ExtendedAgentApplyDamageModel());
			base.OnGameStart(game, gameStarter);

			var ExtendedAgentStatCalculateModel = CoreUtils.GetGameModel<AgentStatCalculateModel>(gameStarter);
			gameStarter.AddModel(new ExtendedAgentStatCalculateModel(ExtendedAgentStatCalculateModel));
		}
	}
}