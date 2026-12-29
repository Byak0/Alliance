using Alliance.Editor.Benchmarking;
using HarmonyLib;
using System;
using System.Linq;
using System.Reflection;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Editor.Patch.HarmonyPatch
{
	/// <summary>
	/// Remove randomness from the benchmark deployment spawn frame so every run has the same spawn/camera setup.
	/// </summary>
	class Patch_FixedSpawnFrame
	{
		private static readonly Harmony Harmony = new Harmony(SubModule.ModuleId + nameof(Patch_FixedSpawnFrame));

		private static bool _patched;
		public static bool Patch()
		{
			try
			{
				if (_patched)
					return false;

				_patched = true;

				Harmony.Patch(
					typeof(Mission).GetMethod(nameof(Mission.GetFormationSpawnFrame), BindingFlags.Instance | BindingFlags.Public),
					postfix: new HarmonyMethod(typeof(Patch_FixedSpawnFrame).GetMethod(
						nameof(Postfix_Mission_GetFormationSpawnFrame), BindingFlags.Static | BindingFlags.Public)));

				return true;
			}
			catch (Exception e)
			{
				Log($"ERROR in {nameof(Patch_FixedSpawnFrame)}: {e}", LogLevel.Error);
				return false;
			}
		}

		/// <summary>Constant spawn yaw (radians, world +Y) - every run frames the scene identically.</summary>
		private const float FixedSpawnYaw = 0f;

		// ReSharper disable once RedundantAssignment
		public static void Postfix_Mission_GetFormationSpawnFrame(Mission __instance, Team team, ref WorldPosition spawnPosition, ref Vec2 spawnDirection)
		{
			// Only override for the player's side, and only in missions that actually run the
			// benchmark (the editor also runs other mission-less contexts).
			if (__instance == null || team != __instance.PlayerTeam) return;
			if (__instance.GetMissionBehavior<AllianceBenchmarkMissionBehavior>() == null) return;

			GameEntity spawnSet = __instance.Scene.FindEntitiesWithTag("spawnpoint_set").FirstOrDefault();
			if (spawnSet == null) return;

			// Keep the ground z the engine can ground on, override the horizontal position + yaw.
			Vec3 origin = spawnSet.GlobalPosition;
			float sinYaw = (float)Math.Sin(FixedSpawnYaw);
			float cosYaw = (float)Math.Cos(FixedSpawnYaw);
			spawnPosition = new WorldPosition(__instance.Scene, UIntPtr.Zero, new Vec3(origin.x, origin.y, origin.z), false);
			spawnDirection = new Vec2(sinYaw, cosYaw);
		}
	}
}
