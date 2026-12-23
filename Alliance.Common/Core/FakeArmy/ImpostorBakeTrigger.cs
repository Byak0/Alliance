#if !SERVER
using System;
using System.Reflection;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>Auto-starts the impostor bake mission from a menu state once FakeImpostorPreflight reports missing atlases; 
	/// the bake only ever runs in a menu state (kit/SP InitialState, MP LobbyState; the editor never auto-bakes).</summary>
	public static class ImpostorBakeTrigger
	{
		private const int MaxAutoAttempts = 2;
		private const int MenuWaitWarnTicks = 3600;

		private static bool _checked;
		private static int _attempts;
		private static int _ticksWaiting;

		/// <summary>Editor hosts never auto-bake; the Editor SubModule sets this at load.</summary>
		public static bool IsEditorHost;

		public static bool BakeRunning { get; private set; }

		public static void Tick(float dt)
		{
			if (_checked || BakeRunning) return;
			try
			{
				// MP clients launch straight into LobbyState - hijacking the login screen NREs MPLobbyVM.
				bool isLobby = GameStateManager.Current?.ActiveState is LobbyState;
				if (!isLobby && GameStateManager.Current?.ActiveState is not InitialState)
				{
					if (++_ticksWaiting == MenuWaitWarnTicks)
						Log("[ImpostorBake] no menu state (InitialState/LobbyState) seen after a minute - the bake auto-trigger will not fire on this host (use the manual entry).", LogLevel.Warning);
					return;
				}
				_checked = true;
				if (!FakeImpostorPreflight.HasMissingTextures)
				{
					Log("[ImpostorBake] all impostor atlases present - no bake needed.", LogLevel.Debug);
					return;
				}
				Log($"[ImpostorBake] {FakeImpostorPreflight.MissingCount} impostor atlas(es) missing - launching the bake mission.", LogLevel.Warning);
				if (isLobby)
				{
					// A Game already exists here - open via MissionState.OpenNew (StartNewGame over the live MP game freezes the client).
					Bake.ImpostorBakeController.MarkMultiplayerSession();
					FakeImpostorCache.SwapRedBlueCaptures = true;
					BakeRunning = true;
					try
					{
						Bake.ImpostorBakeMissions.OpenBakeMission();
					}
					catch (Exception ex)
					{
						BakeRunning = false;
						Log($"[ImpostorBake] opening the bake mission in the MP game failed: {ex}", LogLevel.Error);
					}
					return;
				}
				// InitialState.
				if (IsEditorHost) return;
				// The kit path builds on CustomGame - without the loaded CustomBattle assembly the game manager dies with a JIT type-load.
				if (!IsCustomBattleAssemblyLoaded())
				{
					Log("[ImpostorBake] the CustomBattle module is not in this host's module set - the kit bake path needs it (CustomGame). Skipping the auto-bake.", LogLevel.Warning);
					return;
				}
				// Auto attempts are bounded so a failing bake cannot loop the host back into the mission forever.
				if (_attempts >= MaxAutoAttempts) return;
				_attempts++;
				Launch();
			}
			catch (Exception ex)
			{
				_checked = true;
				Log($"[ImpostorBake] trigger check failed ({ex.Message}).", LogLevel.Warning);
			}
		}

		/// <summary>Manual start (editor menu entry): always allowed.</summary>
		public static void StartManual()
		{
			if (BakeRunning) return;
			Launch();
		}

		private static void Launch()
		{
			BakeRunning = true;
			MBGameManager.StartNewGame(new Bake.ImpostorBakeGameManager());
		}

		/// <summary>Called by the bake mission behavior when the mission is torn down.</summary>
		public static void NotifyBakeEnded()
		{
			BakeRunning = false;
			// Re-arm the kit auto trigger: a timed-out bake can retry once at the next menu (MP bakes consume no attempts).
			if (_attempts > 0 && _attempts < MaxAutoAttempts) _checked = false;
		}

		/// <summary>True when the CustomBattle module assembly is already loaded; 
		/// deliberately not a Type.GetType probe, which could force a load.</summary>
		private static bool IsCustomBattleAssemblyLoaded()
		{
			try
			{
				foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
				{
					if (assembly != null && assembly.GetName().Name == "TaleWorlds.MountAndBlade.CustomBattle") return true;
				}
			}
			catch (Exception ex)
			{
				Log($"[ImpostorBake] CustomBattle module check failed ({ex.Message}).", LogLevel.Warning);
			}
			return false;
		}
	}
}
#endif
