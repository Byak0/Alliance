#if !SERVER
using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.View;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Patch.HarmonyPatch
{
	/// <summary>
	/// Skips the [DefaultView] auto-registration for the impostor bake mission: the bake
	/// mission is agent-less and opened outside a network session, and several DefaultViews
	/// (TroopSpawnMenuView, VoipView, ScoreBoardVM, AdminSystem...) NRE there
	/// (GameNetwork.MyPeer null). Patched because natively there is no per-mission opt-out -
	/// ViewCreatorManager adds every [DefaultView] type to every mission. The bake mission is
	/// identified by its scene (character_menu_new): the only mission our hosts open on it.
	/// </summary>
	class Patch_ViewCreatorManager
	{
		private const string BakeSceneName = "character_menu_new";

		private static readonly Harmony Harmony = new Harmony(SubModule.ModuleId + nameof(Patch_ViewCreatorManager));

		private static bool _patched;

		public static bool Patch()
		{
			try
			{
				if (_patched) return true;
				_patched = true;

				Harmony.Patch(
					AccessTools.Method(typeof(ViewCreatorManager), "CreateDefaultMissionBehaviors"),
					prefix: new HarmonyMethod(AccessTools.Method(typeof(Patch_ViewCreatorManager), nameof(Prefix_SkipDefaultViewsForBakeMission))));
				return true;
			}
			catch (Exception ex)
			{
				Log($"[ImpostorBake] Patch_ViewCreatorManager failed: {ex}", LogLevel.Error);
				return false;
			}
		}

		/// <summary>Prefix: no default views for the bake mission; every other mission runs the
		/// native path.</summary>
		private static bool Prefix_SkipDefaultViewsForBakeMission(Mission mission, ref IEnumerable<MissionBehavior> __result)
		{
			if (mission?.SceneName != BakeSceneName) return true;
			__result = Enumerable.Empty<MissionBehavior>();
			return false;
		}
	}
}
#endif
