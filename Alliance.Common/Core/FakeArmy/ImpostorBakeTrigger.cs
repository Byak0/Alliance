#if !SERVER
using System;
using System.Reflection;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>
	/// Auto-starts the impostor bake mission from a menu state once
	/// <see cref="FakeImpostorPreflight"/> reports missing atlases. The bake only ever runs in
	/// a menu - the enforced prebake, the client never bakes during gameplay. Per host:
	/// - kit/SP client (InitialState): game-manager path (no Game exists yet); needs the
	///   CustomBattle module in the module set (the kit path builds on CustomGame).
	/// - editor: never auto-bakes (manual "Bake Impostors" entry only).
	/// - MP client (LobbyState): the mission opens inside the already-running MP game.
	/// </summary>
	public static class ImpostorBakeTrigger
	{
		private const int MaxAutoAttempts = 2;
		private const int MenuWaitWarnTicks = 3600;

		private static bool _checked;
		private static int _attempts;
		private static int _ticksWaiting;

		/// <summary>Editor hosts never auto-bake; the Editor SubModule sets this at load.</summary>
		public static bool IsEditorHost { get; private set; }
		public static void MarkEditorHost() => IsEditorHost = true;

		/// <summary>True while the bake mission owns the application (trigger stays silent).</summary>
		public static bool BakeRunning { get; private set; }

		/// <summary>Menu-arrival check. Cheap after the first evaluation.</summary>
		public static void Tick(float dt)
		{
			if (_checked || BakeRunning) return;
			try
			{
				// MP clients launch straight into LobbyState (the login screen cannot be
				// hijacked: the MP game boots behind it and pushes its lobby right after any
				// takeover, NRE-ing MPLobbyVM while the platform is not signed in - tested).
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
					// A Game already exists here: native MP missions open through plain
					// MissionState.OpenNew - MBGameManager.StartNewGame over the live MP game
					// freezes the client (tested). The mission occupies the screen, so the
					// player cannot join a server until the bake is done.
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
				// The kit path builds on CustomGame (CustomBattle module assembly): if that
				// module is not in the host's module set, its assembly was never loaded and
				// the game manager would die with a JIT type-load inside the loading flow.
				if (!IsCustomBattleAssemblyLoaded())
				{
					Log("[ImpostorBake] the CustomBattle module is not in this host's module set - the kit bake path needs it (CustomGame). Skipping the auto-bake.", LogLevel.Warning);
					return;
				}
				// Auto attempts are bounded so a failing bake cannot loop the host back into
				// the mission forever.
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
			// Re-arm the kit auto trigger: a timed-out bake can retry once at the next menu
			// (the MP lobby bake consumes no attempts and never re-arms).
			if (_attempts > 0 && _attempts < MaxAutoAttempts) _checked = false;
		}

		/// <summary>True when the CustomBattle module assembly is already loaded (the game loads
		/// module assemblies of the launcher's selected modules only). Deliberately NOT a
		/// Type.GetType probe: that could force a load that dies later in the loading flow.</summary>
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
