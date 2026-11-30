#if !SERVER
using System.Collections.Generic;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.View.Tableaus;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Extensions.PlayerSpawn.Widgets.CharacterPreview
{
	/// <summary>
	/// Scene provider for the preview tableaus, based on CharacterTableau.FirstTimeInit and ThumbnailCacheManager:
	/// a rented scene belongs to ONE tableau at a time - never shared, which prevents render conflicts.
	///
	/// Rental order (per kind of scene):
	/// 1. Native cached scene when available - inventory only, through ThumbnailCacheManager (like native's first tableau).
	/// 2. Pooled scene from a previous renter (cleaned by the renter before return).
	/// 3. New scene, created once and pooled for the whole session (native instead leaks one copy per tableau - see docs/native_limitations.md#tableau-scene-lifetime).
	///
	/// Two scene kinds, because the layouts differ:
	/// - Inventory: the authored inventory_character_scene booth (camera entity, agent_inv/
	///   horse_inv/banner_inv slots, backdrop, lighting) - for single-character previews
	///   (AL_CharacterTableau). Marker props are removed after their frames are read.
	/// - Empty: a bare scene where the renter does its own layout and lighting - for
	///   multi-agent rows (AL_FormationTableau), which don't fit the booth.
	///
	/// Renters must clean their own entities (agents, banner) BEFORE calling ReturnScene.
	/// Scenes are never destroyed.
	/// </summary>
	public static class AL_CharacterTableauSceneCache
	{
		public class SceneRental
		{
			public Scene Scene;
			/// <summary>Borrowed from the native ThumbnailCacheManager - freed through its own flag.</summary>
			public bool IsNativeCached;
			/// <summary>Inventory only: authored camera frame (camera_instance entity).</summary>
			public MatrixFrame CameraFrame;
			/// <summary>Inventory only: authored slots (agent_inv / horse_inv / banner_inv).</summary>
			public MatrixFrame CharacterFrame;
			public MatrixFrame MountFrame;
			public MatrixFrame BannerFrame;
			internal bool InUse;
		}

		private static readonly List<SceneRental> _inventoryCopies = new List<SceneRental>();
		private static readonly List<SceneRental> _emptyScenes = new List<SceneRental>();
		private static int _emptySceneCount;

		/// <summary>Rents the authored inventory scene for a single-character preview.</summary>
		public static SceneRental AcquireInventoryScene()
		{
			// 1. Native cached scene when free (native's own single-rent flag).
			ThumbnailCacheManager cache = ThumbnailCacheManager.Current;
			if (cache != null && !cache.IsCachedInventoryTableauSceneUsed())
			{
				Scene scene = cache.GetCachedInventoryTableauScene();
				if (scene != null)
				{
					Log("[AL_CharacterTableauSceneCache] native inventory scene rented.", LogLevel.Debug);
					SceneRental native = new SceneRental
					{
						Scene = scene,
						IsNativeCached = true,
						CameraFrame = cache.InventorySceneCameraFrame,
						CharacterFrame = scene.FindEntityWithTag("agent_inv").GetGlobalFrame(),
						MountFrame = scene.FindEntityWithTag("horse_inv").GetGlobalFrame(),
						BannerFrame = scene.FindEntityWithTag("banner_inv").GetGlobalFrame()
					};
					PrepareInventoryScene(scene);
					native.InUse = true;
					return native;
				}
			}

			// 2. Pooled copy from a previous renter (cleaned by the renter before return).
			foreach (SceneRental pooled in _inventoryCopies)
			{
				if (!pooled.InUse)
				{
					pooled.InUse = true;
					Log("[AL_CharacterTableauSceneCache] pooled inventory scene reused.", LogLevel.Debug);
					return pooled;
				}
			}

			// 3. New copy, created once and pooled for the rest of the session.
			SceneInitializationData initData = new SceneInitializationData(initializeWithDefaults: true);
			initData.InitPhysicsWorld = false;
			initData.DoNotUseLoadingScreen = true;
			Scene copy = Scene.CreateNewScene(initialize_physics: true, enable_decals: false);
			copy.SetName("AL_CharacterTableau_Copy" + _inventoryCopies.Count);
			// Native parity (decompiled CharacterTableau.FirstTimeInit copy branch).
			copy.DisableStaticShadows(value: true);
			copy.Read("inventory_character_scene", ref initData);
			SceneRental rental = new SceneRental
			{
				Scene = copy,
				IsNativeCached = false,
				CameraFrame = copy.FindEntityWithTag("camera_instance").GetGlobalFrame(),
				CharacterFrame = copy.FindEntityWithTag("agent_inv").GetGlobalFrame(),
				MountFrame = copy.FindEntityWithTag("horse_inv").GetGlobalFrame(),
				BannerFrame = copy.FindEntityWithTag("banner_inv").GetGlobalFrame()
			};
			// Mirror native: a freshly read copy spawns the marker props - remove them
			// (the frames are kept in the rental).
			copy.FindEntityWithTag("agent_inv").Remove(99);
			copy.FindEntityWithTag("horse_inv").Remove(100);
			copy.FindEntityWithTag("banner_inv").Remove(101);
			_inventoryCopies.Add(rental);
			PrepareInventoryScene(copy);
			rental.InUse = true;
			Log($"[AL_CharacterTableauSceneCache] inventory scene copy created ({_inventoryCopies.Count} pooled).", LogLevel.Debug);
			return rental;
		}

		/// <summary>Rents a bare scene for previews that do their own layout and lighting
		/// (formation rows - they don't fit the inventory booth).</summary>
		public static SceneRental AcquireEmptyScene()
		{
			// 1. Pooled scene from a previous renter (cleaned by the renter before return).
			foreach (SceneRental pooled in _emptyScenes)
			{
				if (!pooled.InUse)
				{
					pooled.InUse = true;
					Log("[AL_CharacterTableauSceneCache] pooled empty scene reused.", LogLevel.Debug);
					return pooled;
				}
			}

			// 2. New scene, created once and pooled for the rest of the session.
			Scene scene = Scene.CreateNewScene(initialize_physics: false, enable_decals: false);
			scene.SetName("AL_PreviewEmptyScene_" + _emptySceneCount++);
			scene.DisableStaticShadows(value: true);
			SceneRental rental = new SceneRental { Scene = scene };
			_emptyScenes.Add(rental);
			rental.InUse = true;
			Log($"[AL_CharacterTableauSceneCache] empty scene created ({_emptyScenes.Count} pooled).", LogLevel.Debug);
			return rental;
		}

		/// <summary>Returns a rental. The renter must have cleaned its own entities first.</summary>
		public static void ReturnScene(SceneRental rental)
		{
			if (rental == null || !rental.InUse) return;
			rental.InUse = false;
			if (rental.IsNativeCached)
			{
				ThumbnailCacheManager.Current?.ReturnCachedInventoryTableauScene();
			}
			// Mirror native's borrow-return (decompiled CharacterTableau.OnFinalize): release our wrapper's native reference.
			rental.Scene.ManualInvalidate();
		}

		private static void PrepareInventoryScene(Scene scene)
		{
			scene.SetShadow(shadowEnabled: true);
			scene.SetClothSimulationState(state: true);
		}
	}
}
#endif
