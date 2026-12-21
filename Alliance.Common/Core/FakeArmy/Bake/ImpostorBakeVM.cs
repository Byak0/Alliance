#if !SERVER
using System;
using TaleWorlds.Core;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.GauntletUI;
using TaleWorlds.Library;
using TaleWorlds.ObjectSystem;
using TaleWorlds.TwoDimension;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy.Bake
{
	/// <summary>
	/// Data source for the bake overlay (ImpostorBakeOverlay prefab). The prefab replicates
	/// the native LoadingWindow.xml structure, so the VM provides the bindings it expects
	/// (title, game mode, MP flags...) plus the bake progress. The view polls Tick each
	/// frame - polling a static controller is simpler than a callback web.
	/// </summary>
	public class ImpostorBakeVM : ViewModel
	{
		private bool _visible;
		private bool _enabled;
		private bool _isMultiplayer;
		private string _gameModeText = "";
		private string _progressText = "";
		private float _progressWidth;
		private bool _capturePreviewVisible;
		private float _previewWidth = 120f;
		private float _previewHeight = 240f;
		private static bool _sheetPrimed;

		[DataSourceProperty]
		public bool Visible { get => _visible; set { if (value != _visible) { _visible = value; OnPropertyChangedWithValue(value); } } }

		/// <summary>Drives LoadingWindowWidget.IsActive (native visibility switch).</summary>
		[DataSourceProperty]
		public bool Enabled { get => _enabled; set { if (value != _enabled) { _enabled = value; OnPropertyChangedWithValue(value); } } }

		/// <summary>MP look (watercolour frame + text background).</summary>
		[DataSourceProperty]
		public bool IsMultiplayer { get => _isMultiplayer; set { if (value != _isMultiplayer) { _isMultiplayer = value; OnPropertyChangedWithValue(value); } } }

		[DataSourceProperty]
		public bool IsNavalDLCEnabled => false;

		[DataSourceProperty]
		public bool IsDevelopmentMode => false;

		[DataSourceProperty]
		public string GameModeText { get => _gameModeText; set { if (value != _gameModeText) { _gameModeText = value; OnPropertyChangedWithValue(value); } } }

		[DataSourceProperty]
		public string ProgressText { get => _progressText; set { if (value != _progressText) { _progressText = value; OnPropertyChangedWithValue(value); } } }

		/// <summary>Fill bar width in px of the fixed 480 px progress column (Gauntlet has no
		/// percentage width policy). FLOAT: the widget's SuggestedWidth setter receives the
		/// value through reflection and rejects ints.</summary>
		[DataSourceProperty]
		public float ProgressWidth { get => _progressWidth; set { if (!value.Equals(_progressWidth)) { _progressWidth = value; OnPropertyChangedWithValue(value); } } }

		/// <summary>Hides the agent preview (and its black placeholder) until the first capture
		/// render target exists.</summary>
		[DataSourceProperty]
		public bool CapturePreviewVisible { get => _capturePreviewVisible; set { if (value != _capturePreviewVisible) { _capturePreviewVisible = value; OnPropertyChangedWithValue(value); } } }

		/// <summary>Agent preview size, scaled by the captured agent's race scale (mounted/big
		/// races render bigger). Base 120x240.</summary>
		[DataSourceProperty]
		public float PreviewWidth { get => _previewWidth; set { if (!value.Equals(_previewWidth)) { _previewWidth = value; OnPropertyChangedWithValue(value); } } }

		[DataSourceProperty]
		public float PreviewHeight { get => _previewHeight; set { if (!value.Equals(_previewHeight)) { _previewHeight = value; OnPropertyChangedWithValue(value); } } }

		/// <summary>Sprite part of the ui_loading category, overridden by the Alliance module's
		/// own art (AssetSources/ui, same-name asset override).</summary>
		[DataSourceProperty]
		public string LoadingImageName => "loading_01";

		public void Tick()
		{
			Visible = ImpostorBakeController.Active;
			Enabled = ImpostorBakeController.Active;
			if (!Visible) return;
			PrimeLoadingSheets();
			IsMultiplayer = ImpostorBakeController.IsMultiplayer;
			string currentChar = ImpostorBakeController.CurrentKey?.Split('|')[0] ?? "";
			BasicCharacterObject currentCharObj = MBObjectManager.Instance.GetObject<BasicCharacterObject>(currentChar);
			GameModeText = currentCharObj == null
				? "Cooking character visuals"
				: $"Cooking {currentCharObj.Name}";
			int total = ImpostorBakeController.Total;
			int completed = ImpostorBakeController.Completed;
			ProgressWidth = 480f * (total > 0 ? (float)completed / total : 0f);
			ProgressText = total > 0 ? $"{completed} / {total}" : "";
			CapturePreviewVisible = FakeImpostorCaptureScene.LastCaptureRT != null;
			float bonusScale = currentCharObj != null && currentCharObj.IsMounted ? 1.6f : 1f;
			PreviewWidth = 120f * FakeImpostorCaptureScene.LastModelRaceScale * bonusScale;
			PreviewHeight = 240f * FakeImpostorCaptureScene.LastModelRaceScale * bonusScale;
		}

		/// <summary>The native loading window loads its ui_loading sheets lazily through its
		/// own VM delegate, which never runs on hosts where the native window was not enabled
		/// (the modding kit's boot): sprite loading_01 then renders nothing. Load sheet 1 the
		/// same way the native delegate does; no-op once resident.</summary>
		private static void PrimeLoadingSheets()
		{
			if (_sheetPrimed) return;
			_sheetPrimed = true;
			try
			{
				SpriteCategory category = UIResourceManager.GetSpriteCategory("ui_loading");
				if (category == null) return;
				if (!category.IsLoaded && !category.IsPartiallyLoaded) category.InitializePartialLoad();
				category.PartialLoadAtIndex(UIResourceManager.ResourceContext, UIResourceManager.ResourceDepot, 1);
			}
			catch (Exception ex)
			{
				Log($"[ImpostorBake] priming the ui_loading sheet failed ({ex.Message}) - the overlay background may be black.", LogLevel.Warning);
			}
		}
	}
}
#endif
