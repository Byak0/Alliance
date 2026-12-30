using Alliance.Common.Core.KeyBinder;
using Alliance.Common.Core.Utils;
using Alliance.Common.Core.FakeArmy;
using Alliance.Common.Extensions.AdvancedCombat.Behaviors;
using Alliance.Common.GameModes.Story;
using Alliance.Common.GameModes.Story.Actions;
using Alliance.Common.GameModes.Story.Models;
using Alliance.Common.GameModes.Story.Utilities;
using Alliance.Common.Patch;
using Alliance.Common.Extensions.Cinematics;
using Alliance.Common.Utilities;
using Alliance.Editor.GameModes.Story.Utilities;
using Alliance.Editor.GameModes.Story.Views;
using Alliance.Editor.Patch;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using TaleWorlds.InputSystem;
using TaleWorlds.Library;
using TaleWorlds.Localization;
using TaleWorlds.ModuleManager;
using TaleWorlds.MountAndBlade;
using static Alliance.Common.Utilities.Logger;
using Path = System.IO.Path;

namespace Alliance.Editor
{
	public class SubModule : MBSubModuleBase
	{
		public const string ModuleId = "Alliance.Editor";
		private ScenarioEditorWindow _scenarioEditorWindow;

		protected override void OnSubModuleLoad()
		{
			Common.SubModule.CurrentModuleName = ModuleId;
			ImpostorBakeTrigger.IsEditorHost = true;

			// Register and initialize Key Binder
			List<Assembly> assemblies = new List<Assembly>
			{
				Assembly.GetAssembly(typeof(Common.SubModule)),
				Assembly.GetAssembly(typeof(Editor.SubModule))
			};
			KeyBinder.Initialize(assemblies);

			// Apply Harmony patches
			DirtyCommonPatcher.Patch();
			DirtyEditorPatcher.Patch();

			KeyBinder.RegisterContexts();

			ActionOverrideRegistry.Initialize();
			ScenarioManager.Instance = new ScenarioManager();
			SceneList.Initialize();

			// Need to force load MaterialDesign dlls for obscure reasons
			Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "MaterialDesignThemes.Wpf.dll"));
			Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "MaterialDesignColors.dll"));

			EditorToolsManager.EditorTools = new EditorTools();

			// Publish the module's shader sources into the engine folder before it compiles them.
			ShaderSourceDeployer.DeployShaderFromModule(ModuleId);

			// "Alliance Benchmark" main-menu entry: a custom-battle clone that bypasses the troop
			// selection and launches a scene directly (see AllianceBenchmarkGameManager).
			TaleWorlds.MountAndBlade.Module.CurrentModule.AddInitialStateOption(new InitialStateOption(
				"AllianceBenchmark",
				new TextObject("{=Q2zJhbde}Alliance Benchmark"),
				5001,
				delegate
				{
					MBGameManager.StartNewGame(new Benchmarking.AllianceBenchmarkGameManager());
				},
				() => (false, null),
				null,
				null));

			// "Bake Impostors" main-menu entry: manual run of the impostor bake mission (the
			// auto trigger lives in OnApplicationTick via ImpostorBakeTrigger.Tick).
			TaleWorlds.MountAndBlade.Module.CurrentModule.AddInitialStateOption(new InitialStateOption(
				"AllianceBakeImpostors",
				new TextObject("{=xR8kQvde}Bake Impostors"),
				5002,
				delegate
				{
					PromptImpostorBake();
				},
				() => (false, null),
				null,
				null));

			Log("Alliance.Editor initialized", LogLevel.Debug);
		}

		public override void OnBeforeMissionBehaviorInitialize(Mission mission)
		{
			mission.AddMissionBehavior(new CoreBehavior());
			mission.AddMissionBehavior(new AdvancedCombatBehavior());
			mission.AddMissionBehavior(new CinematicView());
			// Benchmark crowd harness - inert unless Insert is pressed.
			mission.AddMissionBehavior(new Benchmarking.AllianceBenchmarkMissionBehavior());
		}

		protected override void OnApplicationTick(float dt)
		{
			EntityUtils.Tick(dt);
			EditorToolsManager.EditorTools.Tick(dt);
			// Impostor texture generation (streamed, one impostor at a time)
			FakeImpostorCache.Tick();
			// Auto impostor bake: when the editor menu is reached with missing atlases, the
			// bake mission starts (loading-screen style) and returns to the menu when done.
			ImpostorBakeTrigger.Tick(dt);
			// Unattended benchmark runs (AL_AUTO_BENCH, see AllianceBenchmarkLauncher).
			Benchmarking.AllianceBenchmarkLauncher.AutoRunTick(dt);
			if (Input.IsKeyDown(InputKey.LeftControl) && Input.IsKeyPressed(InputKey.P))
			{
				OpenScenarioEditor();
			}
		}

		private void PromptImpostorBake()
		{
			if (ImpostorBakeTrigger.BakeRunning) return;
			InformationManager.ShowInquiry(new InquiryData(
				"Bake Impostors",
				"",
				true, true,
				"Rebake everything",
				"Bake missing textures",
				delegate { RebakeAllImpostors(); },
				delegate { ImpostorBakeTrigger.StartManual(); },
				"", 0f, null, null, null), false, false);
		}

		private void RebakeAllImpostors()
		{
			if (ImpostorBakeTrigger.BakeRunning) return;
			string impostorDir = Path.Combine(ModuleHelper.GetModuleFullPath(Common.SubModule.CurrentModuleName), "Impostors");
			try
			{
				if (Directory.Exists(impostorDir)) Directory.Delete(impostorDir, recursive: true);
				Directory.CreateDirectory(impostorDir);
				Log($"[ImpostorBake] cleared '{impostorDir}' for a full re-bake.", LogLevel.Warning);
			}
			catch (Exception ex)
			{
				Log($"[ImpostorBake] failed to clear '{impostorDir}' ({ex.Message}) - rebake cancelled.", LogLevel.Error);
				return;
			}
			FakeImpostorCache.OnMissionEnded();
			ImpostorBakeTrigger.StartManual();
		}

		private void OpenScenarioEditor()
		{
			// Create and show the editor window
			Scenario scenario = Scenario.CreateDefaultScenario();
			if (_scenarioEditorWindow == null || !_scenarioEditorWindow.IsLoaded)
			{
				_scenarioEditorWindow = new ScenarioEditorWindow(scenario);
				_scenarioEditorWindow.Show();
				_scenarioEditorWindow.Closed += (s, e) =>
				{
					_scenarioEditorWindow = null;
				};
			}
			else
			{
				_scenarioEditorWindow.Focus();
			}
		}
	}
}
