#if !SERVER
using System;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade.View.MissionViews;
using TaleWorlds.TwoDimension;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy.Bake
{
	/// <summary>
	/// Full-screen loading overlay of the bake mission (same movie pattern as
	/// GameModeMenuView / CinematicView). Opened explicitly by ImpostorBakeMissions - NOT
	/// [DefaultView], so regular missions are never touched.
	/// </summary>
	public class ImpostorBakeMissionView : MissionView
	{
		private GauntletLayer _layer;
		private ImpostorBakeVM _dataSource;

		public override void OnMissionScreenInitialize()
		{
			base.OnMissionScreenInitialize();
			try
			{
				_dataSource = new ImpostorBakeVM();
				_layer = new GauntletLayer("ImpostorBakeOverlay", 40);
				_layer.LoadMovie("ImpostorBakeOverlay", _dataSource);
				UIResourceManager.LoadSpriteCategory("ui_mploading");
				UIResourceManager.LoadSpriteCategory("ui_mpbackgrounds");
				MissionScreen.AddLayer(_layer);
			}
			catch (Exception ex)
			{
				Log($"[ImpostorBake] overlay layer creation failed ({ex.Message}) - progress will only be logged.", LogLevel.Warning);
				_layer = null;
				_dataSource?.OnFinalize();
				_dataSource = null;
			}
		}

		public override void OnMissionScreenTick(float dt)
		{
			base.OnMissionScreenTick(dt);
			_dataSource?.Tick();
		}

		public override void OnMissionScreenFinalize()
		{
			base.OnMissionScreenFinalize();
			if (_layer != null)
			{
				MissionScreen.RemoveLayer(_layer);
				_layer = null;
			}
			if (_dataSource != null)
			{
				_dataSource.OnFinalize();
				_dataSource = null;
			}
		}
	}
}
#endif
