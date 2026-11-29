using System;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.MountAndBlade;
using Alliance.Common.Core.Utils;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Editor.Patch.HarmonyPatch
{
	class Patch_CustomGameXmls
	{
		private static readonly Harmony Harmony = new Harmony(SubModule.ModuleId + nameof(Patch_CustomGameXmls));

		private static bool _patched;
		public static bool Patch()
		{
			try
			{
				if (_patched)
					return false;

				_patched = true;

				Harmony.Patch(
					AccessTools.Method(typeof(EditorGame), "LoadCustomGameXmls"),
					postfix: new HarmonyMethod(typeof(Patch_CustomGameXmls).GetMethod(
						nameof(Postfix_LoadCustomGameXmls), BindingFlags.Static | BindingFlags.Public)));

				Harmony.Patch(
					AccessTools.Method(typeof(TaleWorlds.MountAndBlade.CustomBattle.CustomGame), "LoadCustomGameXmls"),
					postfix: new HarmonyMethod(typeof(Patch_CustomGameXmls).GetMethod(
						nameof(Postfix_LoadCustomGameXmls), BindingFlags.Static | BindingFlags.Public)));
			}
			catch (Exception e)
			{
				Log($"ERROR in {nameof(Patch_CustomGameXmls)}", LogLevel.Error);
				Log(e.ToString(), LogLevel.Error);
				return false;
			}

			return true;
		}

		/// <summary>
		/// Workaround: pitfall 3 of managed-xml-loading (docs/native_limitations.md).
		/// Load our MP-based XMLs in the Modding Kit/Custom Battle context, so we can test them easily.
		/// </summary>
		public static void Postfix_LoadCustomGameXmls()
		{
			try
			{
				// Modding kit only loads SPCultures and NPCCharacters, but our modules usually use BasicCultures and MPCharacters.
				// So we manually load them, using the LoadMergedXmlAs helper to merge them into the SP roots that the kit expects.
				AllianceData.LoadMergedXmlAs("BasicCultures", "SPCultures");
				AllianceData.LoadMergedXmlAs("MPCharacters", "NPCCharacters");
				Factions.Instance.RefreshAvailablecultures();
			}
			catch (Exception ex)
			{
				Log($"Failed to load MP cultures/characters in the kit game (Editor/Custom Battle): {ex}", LogLevel.Error);
			}
		}
	}
}
