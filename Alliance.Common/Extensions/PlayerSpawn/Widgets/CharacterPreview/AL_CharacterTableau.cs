#if !SERVER
using Alliance.Common.Core.Utils;
using System;
using System.Collections.Generic;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Engine.Options;
using TaleWorlds.InputSystem;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.View;
using TaleWorlds.MountAndBlade.View.Tableaus;
using TaleWorlds.MountAndBlade.View.Tableaus.Thumbnails;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Extensions.PlayerSpawn.Widgets.CharacterPreview
{
	/// <summary>
	/// Renders a live 3D character preview into a tableau texture. The dressed body is a
	/// <see cref="FakeAgent"/> (native AgentVisuals when available, cheap raw skeleton otherwise),
	/// spawned into this instance's own scene (one scene per preview, like the native previews and AL_FormationTableau).
	///
	/// Every tableau renders its own scene every frame (native CharacterTableau behavior);
	/// animations are driven manually through <see cref="FakeAgent.TickOnce"/> with real
	/// elapsed time, independent of the render rate.
	/// </summary>
	public class AL_CharacterTableau
	{
		private static int _lastTableauIndex;

		// Scene rental from AL_CharacterTableauSceneCache - one scene per tableau.
		private AL_CharacterTableauSceneCache.SceneRental _sceneRental;
		private MatrixFrame _characterSpawnPoint;
		private MatrixFrame _mountSpawnPoint;
		private MatrixFrame _bannerSpawnPoint;
		private MatrixFrame _initialCamPos;

		// Fake dressing
		private FakeAgent _fake;
		private int _equipmentSeed;
		private string _charStringId;
		private string _equipmentCode = "";
		private string _bodyPropertiesCode;
		private bool _isFemale;
		private int _raceIndex = -1;
		private uint _clothColor1 = new Color(1f, 1f, 1f).ToUnsignedInteger();
		private uint _clothColor2 = new Color(1f, 1f, 1f).ToUnsignedInteger();
		private bool _isVisualsDirty;
		private bool _isCharacterMountPlacesSwapped;
		private float _mainCharacterRotation;

		// Camera
		private MatrixFrame _camPos;
		private float _verticalFov = (float)Math.PI / 4f;
		private CharacterViewModelStance _stanceIndex;

		// Animations
		private string _idleActionName;
		private string _idleFaceAnim;
		private float _idleAnimationTimer;
		private string _customAnimationName;
		private string _customAnimation;
		private float _customAnimationTimer;
		private bool _customAnimationStartScheduled;

		// Banner
		private Banner _banner;
		private bool _isBannerShownInBackground;
		private ItemObject _bannerItem;
		private GameEntity _bannerEntity;

		// Wielded weapons
		private int _leftHandEquipmentIndex = -1;
		private int _rightHandEquipmentIndex = -1;
		private bool _isEquipmentIndicesDirty;

		// Scene & texture resources
		private Scene _tableauScene;
		private Camera _continuousRenderCamera;
		private TableauView View => Texture?.TableauView;

		// Target size
		private float _renderScale = 1f;
		private float _customRenderScale = 1f;
		private int _latestWidth = -1;
		private int _latestHeight = -1;
		private int _tableauSizeX;
		private int _tableauSizeY;
		private float _cameraRatio;

		// State flags
		private bool _isEnabled;
		private bool _isFinalized;
		private bool _isRotatingCharacter;

		public Texture Texture { get; private set; }

		public bool IsRunningCustomAnimation => _customAnimation != null || _customAnimationStartScheduled;

		public bool ShouldLoopCustomAnimation { get; set; }

		public float CustomAnimationWaitDuration { get; set; }

		public AL_CharacterTableau()
		{
			SetEnabled(enabled: true);
			FirstTimeInit();
		}

		public void OnTick(float dt)
		{
			if (_isFinalized) return;

			// The fake advances with real elapsed time.
			float elapsed = dt;

			if (_isVisualsDirty || _fake == null)
			{
				RebuildFake();
				_isVisualsDirty = false;
			}

			if (_fake == null) return;

			_fake.TickOnce(elapsed);

			if (_customAnimationStartScheduled)
			{
				StartCustomAnimation();
			}

			if (_customAnimation != null)
			{
				float duration = AllianceData.Instance.GetClipDuration(_customAnimation);
				if (duration > 0f)
				{
					_customAnimationTimer += elapsed;
					if (_customAnimationTimer > duration)
					{
						if (_customAnimationTimer > duration + CustomAnimationWaitDuration)
						{
							if (ShouldLoopCustomAnimation) StartCustomAnimation();
							else StopCustomAnimation();
						}
					}
				}
			}
			// Idle animation looping (restart non-cyclic idle clips)
			else if (_idleActionName != null)
			{
				float idleDuration = AllianceData.Instance.GetClipDuration(_idleActionName);
				if (idleDuration > 0f)
				{
					_idleAnimationTimer += elapsed;
					if (_idleAnimationTimer > idleDuration)
					{
						PlayIdleAction();
						_idleAnimationTimer = 0f;
					}
				}
			}

			// Rotate character
			if (_isEnabled && _isRotatingCharacter)
			{
				UpdateCharacterRotation((int)Input.MouseMoveX);
			}

			// Update wielded weapon indices
			if (_isEquipmentIndicesDirty && _fake.UsesAgentVisuals)
			{
				_fake.AgentVisuals?.GetVisuals().SetWieldedWeaponIndices(_rightHandEquipmentIndex, _leftHandEquipmentIndex);
				_isEquipmentIndicesDirty = false;
			}

			// Render texture view
			if (View != null && _isEnabled)
			{
				View.SetDoNotRenderThisFrame(false);
				View.SetContinuousRendering(true);
			}
		}

		public float GetCustomAnimationProgressRatio()
		{
			if (_customAnimation == null) return -1f;
			float duration = AllianceData.Instance.GetClipDuration(_customAnimation);
			if (duration <= 0f) return -1f;
			return _customAnimationTimer / duration;
		}

		public void SetEnabled(bool enabled)
		{
			if (enabled == _isEnabled) return;

			_isEnabled = enabled;
			View?.SetEnable(_isEnabled);
		}

		public void SetLeftHandWieldedEquipmentIndex(int index)
		{
			_leftHandEquipmentIndex = index;
			_isEquipmentIndicesDirty = true;
		}

		public void SetRightHandWieldedEquipmentIndex(int index)
		{
			_rightHandEquipmentIndex = index;
			_isEquipmentIndicesDirty = true;
		}

		public void SetTargetSize(int width, int height)
		{
			_isRotatingCharacter = false;
			_latestWidth = width;
			_latestHeight = height;
			if (width <= 0 || height <= 0)
			{
				_tableauSizeX = 10;
				_tableauSizeY = 10;
			}
			else
			{
				_renderScale = NativeOptions.GetConfig(NativeOptions.NativeOptionsType.ResolutionScale) / 100f;
				_tableauSizeX = (int)(width * _customRenderScale * _renderScale);
				_tableauSizeY = (int)(height * _customRenderScale * _renderScale);
			}

			_cameraRatio = _tableauSizeX / (float)_tableauSizeY;
			View?.SetEnable(value: false);
			View?.AddClearTask(clearOnlySceneview: true);
			Texture?.Release();
			Texture = TableauView.AddTableau("AL_CharacterTableau_" + _lastTableauIndex++, new RenderTargetComponent.TextureUpdateEventHandler(CharacterTableauContinuousRenderFunction), _tableauScene, _tableauSizeX, _tableauSizeY);
			Texture.TableauView.SetSceneUsesContour(value: false);

			View.SetCamera(_continuousRenderCamera);
			View.SetScene(_tableauScene);
		}

		public void SetCharStringID(string charStringId)
		{
			if (_charStringId != charStringId)
			{
				_charStringId = charStringId;
				_equipmentSeed = string.IsNullOrEmpty(charStringId) ? 0 : (int)(TaleWorlds.Library.Common.GetDJB2(charStringId) % 1000);
				_isVisualsDirty = true;
			}
		}

		public void OnFinalize()
		{
			_isFinalized = true;

			_fake?.Despawn();
			_fake = null;

			Camera continuousRenderCamera = _continuousRenderCamera;
			if (continuousRenderCamera != null)
			{
				continuousRenderCamera.ReleaseCameraEntity();
				_continuousRenderCamera = null;
			}
			TableauView view = View;
			view?.SetEnable(value: false);
			if (_tableauScene != null)
			{
				if (_bannerEntity != null)
				{
					_tableauScene.RemoveEntity(_bannerEntity, 0);
					_bannerEntity = null;
				}

				// We don't need the scene anymore, return it to pool for reuse.
				view?.AddClearTask(clearOnlySceneview: true);
				AL_CharacterTableauSceneCache.ReturnScene(_sceneRental);
				_sceneRental = null;
				_tableauScene = null;
			}

			SetEnabled(false);

			Texture?.Release();
			Texture = null;
		}

		public void SetBodyProperties(string bodyPropertiesCode)
		{
			if (_bodyPropertiesCode != bodyPropertiesCode)
			{
				_bodyPropertiesCode = bodyPropertiesCode;
				_isVisualsDirty = true;
			}
		}

		public void SetStanceIndex(int index)
		{
			if (_stanceIndex != (CharacterViewModelStance)index)
			{
				_stanceIndex = (CharacterViewModelStance)index;
				AdjustCharacterForStanceIndex();
			}
		}

		public void SetCustomRenderScale(float value)
		{
			if (!_customRenderScale.ApproximatelyEqualsTo(value))
			{
				_customRenderScale = value;
				if (_latestWidth != -1 && _latestHeight != -1)
				{
					SetTargetSize(_latestWidth, _latestHeight);
				}
			}
		}

		private void AdjustCharacterForStanceIndex()
		{
			// Stances adjust the camera framing only - the body itself is a FakeAgent whose pose
			// is driven by its idle clip (and mounts are part of its hierarchy). Derived from the
			// base slot frame every time so switching stances doesn't accumulate offsets.
			MatrixFrame frame = _initialCamPos;
			switch (_stanceIndex)
			{
				case CharacterViewModelStance.EmphasizeFace:
					frame.Elevate(-2f);
					frame.Advance(0.5f);
					break;
				case CharacterViewModelStance.SideView:
				case CharacterViewModelStance.OnMount:
					frame.Advance(0.5f);
					break;
			}
			_camPos = frame;
		}

		private enum CharacterViewModelStance
		{
			None,
			EmphasizeFace,
			SideView,
			CelebrateVictory,
			OnMount
		}

		public void SetIsFemale(bool isFemale)
		{
			if (_isFemale != isFemale)
			{
				_isFemale = isFemale;
				_isVisualsDirty = true;
			}
		}

		public void SetIsBannerShownInBackground(bool isBannerShownInBackground)
		{
			_isBannerShownInBackground = isBannerShownInBackground;
			UpdateBannerItem();
		}

		public void SetRace(int race)
		{
			if (_raceIndex == race) return;
			_raceIndex = race;
			_isVisualsDirty = true;
		}

		public void SetIdleAction(string idleAction)
		{
			if (_idleActionName != idleAction)
			{
				_idleActionName = idleAction;
				PlayIdleAction();
			}
		}

		private void PlayIdleAction()
		{
			_idleAnimationTimer = 0f;
			if (_fake == null || string.IsNullOrEmpty(_idleActionName)) return;
			// Resolve the VM's name against the character's own action set, then any action set
			// compatible with its skeleton (action types are spread across compatible sets). A raw
			// clip name passes through.
			string clip = AllianceData.Instance.GetAnimationOfActionCompatible(_fake.BodyActionSetId, _idleActionName) ?? _idleActionName;
			_fake.PlayClip(clip, loop: true);
		}

		public void SetCustomAnimation(string animation)
		{
			_customAnimationName = animation;
		}

		public void StartCustomAnimation()
		{
			if (_fake == null || string.IsNullOrEmpty(_customAnimationName))
			{
				_customAnimationStartScheduled = true;
				return;
			}

			_customAnimation = AllianceData.Instance.GetAnimationOfActionCompatible(_fake.BodyActionSetId, _customAnimationName) ?? _customAnimationName;
			_fake.PlayClip(_customAnimation, loop: false);
			_customAnimationStartScheduled = false;
			_customAnimationTimer = 0f;
		}

		public void StopCustomAnimation()
		{
			_customAnimation = null;
			_customAnimationStartScheduled = false;
			PlayIdleAction();
		}

		public void SetIdleFaceAnim(string idleFaceAnim)
		{
			if (!string.IsNullOrEmpty(idleFaceAnim))
			{
				_idleFaceAnim = idleFaceAnim;
				try
				{
					_fake?.RiderSkeleton?.SetFacialAnimation(Agent.FacialAnimChannel.Mid, _idleFaceAnim, playSound: false, loop: true);
				}
				catch { }
			}
		}

		public void SetEquipmentCode(string equipmentCode)
		{
			if (string.IsNullOrEmpty(equipmentCode)) equipmentCode = null;
			if (_equipmentCode == equipmentCode) return;
			_equipmentCode = equipmentCode;
			_bannerItem = null;
			_isVisualsDirty = true;
			UpdateBannerItem();
		}

		public void SetIsEquipmentAnimActive(bool value)
		{
			// Equipment-change animations are not replayed on the FakeAgent pipeline.
		}

		public void SetMountCreationKey(string value)
		{
			// Mount pelt keys are derived deterministically by the FakeAgent itself.
		}

		public void SetBannerCode(string value)
		{
			_banner = string.IsNullOrEmpty(value) ? null : new Banner(value);
			UpdateBannerItem();
		}

		public void SetArmorColor1(uint clothColor1)
		{
			if (_clothColor1 != clothColor1)
			{
				_clothColor1 = clothColor1;
				_isVisualsDirty = true;
			}
		}

		public void SetArmorColor2(uint clothColor2)
		{
			if (_clothColor2 != clothColor2)
			{
				_clothColor2 = clothColor2;
				_isVisualsDirty = true;
			}
		}

		/// <summary>(Re)spawns the FakeAgent dressed for display</summary>
		private void RebuildFake()
		{
			DestroyFake();

			if (_tableauScene == null || string.IsNullOrEmpty(_charStringId)) return;

			AllianceData.CharacterDefinition definition = BuildDefinition();
			if (definition == null || definition.EquipmentRosters.Count == 0) return;

			// The code's banner item (when any) is known only after BuildDefinition parsed it - (re)create the background banner now.
			UpdateBannerItem();

			MatrixFrame frame = _isCharacterMountPlacesSwapped ? _mountSpawnPoint : _characterSpawnPoint;
			frame.rotation.RotateAboutUp(_mainCharacterRotation);

			// Native inventory-preview convention: the mount stands at its dedicated slot BESIDE
			// the character, and the rider stays on foot.
			MatrixFrame mountFrame = _isCharacterMountPlacesSwapped ? _characterSpawnPoint : _mountSpawnPoint;

			_fake = new FakeAgent(_tableauScene, frame, definition, definition.CultureId,
				name: "Tableau_" + _charStringId,
				useFullAgentVisuals: false,
				weaponsDrawn: false,
				equipmentSeed: _equipmentSeed,
				register: false,
				mountFrame: mountFrame,
				maxSheathedItems: 5);
			if (!_fake.IsValid)
			{
				_fake.Despawn();
				_fake = null;
				return;
			}
			_fake.Teleport(frame);
			_fake.SetVisible(true);
			PlayIdleAction();
			_customAnimationStartScheduled = IsRunningCustomAnimation;
			if (!string.IsNullOrEmpty(_idleFaceAnim)) SetIdleFaceAnim(_idleFaceAnim);
		}

		private void DestroyFake()
		{
			_fake?.Despawn();
			_fake = null;
		}

		/// <summary>Builds the FakeAgent input: the display definition (catalog or equipment-code
		/// outfit, overridden by the VM's race when it differs, see
		/// <see cref="AllianceData.GetDisplayCharacter"/>), plus the background banner item
		/// carried by the code.</summary>
		private AllianceData.CharacterDefinition BuildDefinition()
		{
			string raceId = _raceIndex != -1 ? AllianceData.Instance.GetRaceName(_raceIndex) : null;
			if (raceId == null)
			{
				BasicCharacterObject characterObject = AllianceData.Instance.GetCharacterObject(_charStringId);
				if (characterObject != null) raceId = AllianceData.Instance.GetRaceName(characterObject.Race);
			}
			AllianceData.ParsedEquipmentCode parsedCode = AllianceData.ParseEquipmentCode(_equipmentCode);
			_bannerItem = parsedCode?.BannerItem;
			return AllianceData.Instance.GetDisplayCharacter(_charStringId, parsedCode, _isFemale, raceId);
		}

		public void RotateCharacter(bool value)
		{
			_isRotatingCharacter = value;
		}

		public void TriggerCharacterMountPlacesSwap()
		{
			_mainCharacterRotation = 0f;
			_isCharacterMountPlacesSwapped = !_isCharacterMountPlacesSwapped;
			_isVisualsDirty = true;
		}

		public void OnCharacterTableauMouseMove(int mouseMoveX)
		{
			UpdateCharacterRotation(mouseMoveX);
		}

		private void UpdateCharacterRotation(int mouseMoveX)
		{
			GameEntity entity = _fake?.Root;
			if (entity == null) return;
			float num = mouseMoveX * 0.005f;
			_mainCharacterRotation += num;
			MatrixFrame frame = entity.GetGlobalFrame();
			frame.rotation.RotateAboutUp(num);
			entity.SetGlobalFrame(frame);
		}

		private void FirstTimeInit()
		{
			if (_continuousRenderCamera == null)
			{
				_continuousRenderCamera = Camera.CreateCamera();
			}

			if (_tableauScene == null)
			{
				// Rent a scene from the pool - one scene per tableau
				_sceneRental = AL_CharacterTableauSceneCache.AcquireInventoryScene();
				_tableauScene = _sceneRental.Scene;
				_camPos = (_initialCamPos = _sceneRental.CameraFrame);
				_mountSpawnPoint = _sceneRental.MountFrame;
				_bannerSpawnPoint = _sceneRental.BannerFrame;
				_characterSpawnPoint = _sceneRental.CharacterFrame;
			}

			_isVisualsDirty = true;
		}

		private void UpdateBannerItem()
		{
			if (_bannerEntity != null)
			{
				_tableauScene?.RemoveEntity(_bannerEntity, 0);
				_bannerEntity = null;
			}

			if (!_isBannerShownInBackground || _bannerItem == null || _tableauScene == null)
			{
				return;
			}

			_bannerEntity = GameEntity.CreateEmpty(_tableauScene);
			_bannerEntity.SetFrame(ref _bannerSpawnPoint);
			_bannerEntity.AddMultiMesh(_bannerItem.GetMultiMeshCopy());
			_bannerEntity.SetClothComponentKeepStateOfAllMeshes(true);
			if (_banner != null)
			{
				BannerDebugInfo bannerDebugInfo = new BannerDebugInfo();
				_banner.GetTableauTextureLarge(bannerDebugInfo, delegate (Texture t)
				{
					OnBannerTableauRenderDone(t);
				});
			}
		}

		private void OnBannerTableauRenderDone(Texture newTexture)
		{
			if (_isFinalized || _bannerEntity == null)
			{
				return;
			}

			foreach (Mesh item in _bannerEntity.GetAllMeshesWithTag("banner_replacement_mesh"))
			{
				ApplyBannerTextureToMesh(item, newTexture);
			}

			if (_bannerEntity.Skeleton?.GetAllMeshes() == null)
			{
				return;
			}

			foreach (Mesh item2 in _bannerEntity.Skeleton?.GetAllMeshes())
			{
				if (item2.HasTag("banner_replacement_mesh"))
				{
					ApplyBannerTextureToMesh(item2, newTexture);
				}
			}
		}

		private void ApplyBannerTextureToMesh(Mesh bannerMesh, Texture bannerTexture)
		{
			if (bannerMesh != null)
			{
				Material material = bannerMesh.GetMaterial().CreateCopy();
				material.SetTexture(Material.MBTextureType.DiffuseMap2, bannerTexture);
				uint num = (uint)material.GetShader().GetMaterialShaderFlagMask("use_tableau_blending");
				ulong shaderFlags = material.GetShaderFlags();
				material.SetShaderFlags(shaderFlags | num);
				bannerMesh.SetMaterial(material);
			}
		}

		internal void CharacterTableauContinuousRenderFunction(Texture sender, EventArgs e)
		{
			TableauView tableauView = View;
			if (tableauView == null)
				return;

			// Workaround: tableau-requires-postfx, see docs/native_limitations.md
			tableauView.SetRenderWithPostfx(value: true);

			if (_continuousRenderCamera != null)
			{
				_continuousRenderCamera.SetFovVertical(
					_verticalFov,
					_cameraRatio,
					0.2f, 200f
				);

				_continuousRenderCamera.Frame = _camPos;

				tableauView.SetCamera(_continuousRenderCamera);
				tableauView.SetSceneUsesSkybox(value: false);
				tableauView.SetContinuousRendering(true);
				tableauView.SetDeleteAfterRendering(value: false);
				tableauView.SetDoNotRenderThisFrame(value: true);
				tableauView.SetClearColor(0u);
			}
		}

	}
}
#endif
