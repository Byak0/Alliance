#if !SERVER
using System;
using System.Collections.Generic;
using System.Linq;
using Alliance.Common.Core.Utils;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Engine.Options;
using TaleWorlds.Library;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Extensions.PlayerSpawn.Widgets.CharacterPreview
{
	/// <summary>
	/// Shared formation preview: ONE scene row, ONE camera, one render for the whole character
	/// list of a formation. Characters are FakeAgents placed at the same normalized positions as their UI items,
	/// so the UI items overlay their own character.
	/// Each entry may also carry a depth (positive = closer to the camera) and an animation override.
	///
	/// Every instance owns a dedicated scene (pooled, never destroyed - see ALCharacterTableauSceneCache
	/// for why scenes can't be safely destroyed): a scene's skeletons advance once per render, so a
	/// shared scene rendered by N tableaus would speed all animations up by N. With one scene each,
	/// every tableau renders at full framerate with 1x animation speed, whatever the FPS.
	/// </summary>
	public class AL_FormationTableau
	{
		private const float RowY = -40f;
		private const float CameraDistance = 7.5f;
		private const float CameraHeight = 0.9f;
		private const float AimHeight = 1.9f;
		private const float VerticalFOV = .85f;
		/// <summary>Depth range (meters toward/away from the camera) an entry may ask for.</summary>
		private const float MaxFrontDepth = 3.5f;
		private const float MaxBackDepth = -1.5f;
		private const string DefaultIdleAction = "act_idle_1h_with_shield_5";

		/// <summary>Normalized row position of the hovered character (-1 = none), driven by the character item widgets.</summary>
		public static float HoveredX { get; set; } = -1f;

		/// <summary>Scenes abandoned by finalized formations, ready for the next one. Scenes are
		/// never destroyed (Workaround: tableau-scene-lifetime, see docs/native_limitations.md),
		/// they are recycled instead of growing the leak.</summary>
		private static readonly List<Scene> _scenePool = new List<Scene>();
		/// <summary>Render targets are keyed by name natively - a unique name per instance is
		/// required, otherwise several tableaus paint into the same texture.</summary>
		private static int _lastTableauIndex;

		private FakeAgent _selectedFake;
		private readonly List<FakeAgent> _fakes = new List<FakeAgent>();
		private readonly List<float> _fractions = new List<float>();
		private readonly List<Light> _stateLights = new List<Light>();
		private readonly List<string> _idleAnimations = new List<string>();

		private Scene _scene;
		private Camera _camera;
		private float _selectionX = -1f;
		private float _cameraRatio = 1.4f;
		private bool _isFinalized;
		private bool _isVisualsDirty = false;
		private List<AL_FormationTableauData> _characters = new List<AL_FormationTableauData>();
		/// <summary>Per-entry action overrides (index-aligned with the row), or null to play each
		/// entry's own idle. Set by callers (e.g. the team select menu) via SetAnimationOverrides.</summary>
		private List<string> _animationOverrides;

		public Texture Texture { get; private set; }

		private TableauView View => Texture?.TableauView;

		private float VisibleHalfWidth => CameraDistance * MathF.Tan((float)(Math.PI / 4f) * 0.5f) * _cameraRatio;

		public void SetCharacters(List<AL_FormationTableauData> characters)
		{
			_characters = characters;

			if (_isFinalized || _scene == null)
			{
				Log($"FormationTableau: {characters.Count} entries stored (scene not ready).", LogLevel.Debug);
				return;
			}

			DestroyCurrentFakes();

			float visibleWidth = VisibleHalfWidth * 2f;
			for (int i = 0; i < characters.Count; i++)
			{
				MatrixFrame frame = MatrixFrame.Identity;
				frame.origin.x = (0.5f - characters[i].X) * visibleWidth;
				frame.origin.y = RowY + MathF.Clamp(characters[i].Depth, MaxBackDepth, MaxFrontDepth);
				// Catalog outfit, or the equipment code's outfit (perk alternatives).
				AllianceData.ParsedEquipmentCode parsedCode = AllianceData.ParseEquipmentCode(characters[i].EquipmentCode);
				AllianceData.CharacterDefinition character = AllianceData.Instance.GetDisplayCharacter(characters[i].CharacterId, parsedCode);
				if (character == null || character.EquipmentRosters.Count == 0) continue;
				FakeAgent fake = new FakeAgent(
					_scene,
					frame,
					character,
					character.CultureId,
					name: "Row_" + characters[i].CharacterId,
					useFullAgentVisuals: false,
					weaponsDrawn: true,
					register: false,
					maxSheathedItems: int.MaxValue);
				if (!fake.IsValid) continue;
				fake.SetVisible(true);
				Light stateLight = Light.CreatePointLight(2f);
				stateLight.Intensity = 0f;
				stateLight.LightColor = new Vec3(255f, 235f, 190f);
				stateLight.Frame = new MatrixFrame(Mat3.Identity, new Vec3(0f, 1.0f, .5f));
				fake.Root?.AddLight(stateLight);
				_idleAnimations.Add(characters[i].Animation);
				_fakes.Add(fake);
				_fractions.Add(characters[i].X);
				_stateLights.Add(stateLight);
				PlayEntryAnimation(_fakes.Count - 1);
			}
			UpdateLights();
			_isVisualsDirty = false;
			Log($"FormationTableau: {characters.Count} entries parsed, {_fakes.Count} fakes spawned.", LogLevel.Debug);
		}

		/// <summary>Destroys the current row's fakes, their state lights detached (lights are
		/// per-set and recreated on the next build).</summary>
		private void DestroyCurrentFakes()
		{
			for (int i = 0; i < _fakes.Count; i++)
			{
				FakeAgent fake = _fakes[i];
				Light stateLight = _stateLights[i];
				GameEntity root = fake?.Root;
				if (stateLight != null && stateLight.IsValid && root != null && root.HasComponent(stateLight))
				{
					root.RemoveComponent(stateLight);
				}
				fake?.Despawn();
			}
			_fakes.Clear();
			_fractions.Clear();
			_stateLights.Clear();
			_idleAnimations.Clear();
			_selectedFake = null;
		}

		/// <summary>Resolves an action name to a clip compatible with the agent's body action set,
		/// falling back to the raw action name when no compatible variant exists.</summary>
		private string ResolveClip(FakeAgent fake, string action)
		{
			string clip = AllianceData.Instance.GetAnimationOfActionCompatible(fake?.BodyActionSetId, action);
			return string.IsNullOrEmpty(clip) ? action : clip;
		}

		private void PlayIdle(FakeAgent fake)
		{
			if (fake == null) return;
			if (fake.IsSeatedOnMount)
			{
				// On-foot actions don't fit the seat - mounted fakes keep their mounted idles.
				fake.PlayIdle();
				return;
			}
			// TODO, variants if fake has shield, 2h, bow, etc.
			fake.PlayClip(ResolveClip(fake, DefaultIdleAction), loop: true);
		}

		private void PlaySpecialAnim(FakeAgent fake)
		{
			if (fake == null || fake.IsSeatedOnMount) return; // no mounted variant available
			// TODO, variants if fake has shield, 2h, bow, etc.
			fake.PlayClip(AllianceData.Instance.GetAnimationOfActionCompatible(fake?.BodyActionSetId, "act_arena_winner_2"), loop: true);
		}

		/// <summary>Highlights the selected character (normalized row position, -1 = none).</summary>
		public void SetSelected(float x)
		{
			_selectionX = x;
			UpdateLights();
			UpdateSelectedFake();
		}

		/// <summary>Overrides the action played by each on-foot fake, index-aligned with the row
		/// ("action;action;..." - an empty/missing entry falls back to that entry's own idle, null
		/// clears all overrides). Mounted fakes always keep their mounted idles - on-foot actions
		/// don't fit the seat. Lets callers (e.g. the team select menu) drive reactions.</summary>
		public void SetAnimationOverrides(string data)
		{
			_animationOverrides = AL_FormationTableauData.ParseAnimOverrides(data);
			for (int i = 0; i < _fakes.Count; i++) PlayEntryAnimation(i);
		}

		/// <summary>Plays entry i's current animation: its override when one is set, otherwise its
		/// own idle (or the default one). Also applied to freshly spawned fakes so a rebuild
		/// preserves the state.</summary>
		private void PlayEntryAnimation(int index)
		{
			FakeAgent fake = _fakes[index];
			if (fake == null) return;
			if (fake.IsSeatedOnMount)
			{
				// On-foot actions don't fit the seat - mounted fakes keep their mounted idles.
				fake.PlayIdle();
				return;
			}
			string action = GetEntryAction(index);
			fake.PlayClip(ResolveClip(fake, action), loop: true);
		}

		private string GetEntryAction(int index)
		{
			if (_animationOverrides != null && index < _animationOverrides.Count && !string.IsNullOrEmpty(_animationOverrides[index]))
			{
				return _animationOverrides[index];
			}
			return string.IsNullOrEmpty(_idleAnimations[index]) ? DefaultIdleAction : _idleAnimations[index];
		}

		private void UpdateSelectedFake()
		{
			PlayIdle(_selectedFake);
			for (int i = 0; i < _fractions.Count; i++)
			{
				if (MathF.Abs(_fractions[i] - _selectionX) < 0.02f)
				{
					_selectedFake = _fakes[i];
					break;
				}
			}
			PlaySpecialAnim(_selectedFake);
		}

		/// <summary>Toggles each agent's state light: off, dim (hovered) or bright (selected).</summary>
		private void UpdateLights()
		{
			for (int i = 0; i < _fractions.Count; i++)
			{
				bool selected = MathF.Abs(_fractions[i] - _selectionX) < 0.02f;
				bool hovered = HoveredX >= 0f && MathF.Abs(_fractions[i] - HoveredX) < 0.02f;
				_stateLights[i].Intensity = selected ? 0.5f : hovered ? 0.25f : 0f;
			}
		}

		/// <summary>Hands this instance its own scene: recycled from the pool when one is available,
		/// freshly created otherwise (like the native BannerEditor/Crafting preview screens).</summary>
		private bool AcquireScene()
		{
			if (_scene != null) return true;
			if (_scenePool.Count > 0)
			{
				_scene = _scenePool[_scenePool.Count - 1];
				_scenePool.RemoveAt(_scenePool.Count - 1);
				Log("FormationTableau: scene recycled from pool.", LogLevel.Debug);
				return _scene != null;
			}

			_scene = Scene.CreateNewScene(initialize_physics: false, enable_decals: false);
			if (_scene == null)
			{
				Log("FormationTableau: Scene.CreateNewScene returned null.", LogLevel.Warning);
				return false;
			}

			_scene.SetName("AL_FormationTableauScene_" + _lastTableauIndex);
			_scene.DisableStaticShadows(value: true);

			Log($"FormationTableau: scene created (AL_FormationTableauScene_{_lastTableauIndex}).", LogLevel.Debug);
			return true;
		}

		public void SetTargetSize(int width, int height)
		{
			if (_isFinalized) return;
			if (width <= 0 || height <= 0) return;
			_cameraRatio = width / (float)height;

			int renderWidth = width;
			int renderHeight = height;
			if (width <= 0 || height <= 0)
			{
				renderWidth = 10;
				renderHeight = 10;
			}
			else
			{
				float RenderScale = NativeOptions.GetConfig(NativeOptions.NativeOptionsType.ResolutionScale) / 100f;
				renderWidth = (int)(width * RenderScale);
				renderHeight = (int)(height * RenderScale);
			}
			Log($"{renderWidth} / {renderHeight}", LogLevel.Debug);

			if (_scene == null && !AcquireScene()) return;

			if (_camera == null) _camera = Camera.CreateCamera();

			View?.SetEnable(value: false);
			View?.AddClearTask(clearOnlySceneview: true);
			Texture?.Release();
			Texture = TableauView.AddTableau("AL_FormationTableau_" + _lastTableauIndex++, new RenderTargetComponent.TextureUpdateEventHandler(FormationTableauRenderFunction), _scene, renderWidth, renderHeight);
			Texture.TableauView.SetSceneUsesContour(value: false);
			Texture.TableauView.SetClearColor(0u);
			ApplyCamera();
			View.SetCamera(_camera);
			View.SetScene(_scene);
			_isVisualsDirty = true;
		}

		public void Tick(float dt)
		{
			if (_isFinalized) return;
			if (_isVisualsDirty) SetCharacters(_characters);
			foreach (FakeAgent fake in _fakes) fake?.TickOnce(dt);
			UpdateLights();
			ApplyCamera();
			if (View != null)
			{
				View.SetCamera(_camera);
				View.SetDoNotRenderThisFrame(false);
				View.SetContinuousRendering(true);
			}
		}

		private void ApplyCamera()
		{
			if (_camera == null) return;
			_camera.SetFovVertical(VerticalFOV, _cameraRatio, 0.1f, 200f);
			Vec3 eye = new Vec3(0f, RowY + CameraDistance, CameraHeight);
			_camera.LookAt(eye, new Vec3(0f, RowY, AimHeight), new Vec3(0f, 0f, 1f));
		}

		private void FormationTableauRenderFunction(Texture sender, EventArgs e)
		{
			TableauView tableauView = View;
			if (tableauView == null)
				return;

			// This line is extremely important to ensure the tableau renders correctly (otherwise it might not render textures fully).
			tableauView.SetRenderWithPostfx(true);

			ApplyCamera();
			tableauView.SetCamera(_camera);
			tableauView.SetSceneUsesSkybox(false);
			tableauView.SetContinuousRendering(true);
			tableauView.SetDeleteAfterRendering(false);
			tableauView.SetDoNotRenderThisFrame(true);
			tableauView.SetClearColor(0u);
		}

		public void OnFinalize()
		{
			if (_isFinalized) return;
			_isFinalized = true;
			DestroyCurrentFakes();

			if (_camera != null)
			{
				_camera.ReleaseCameraEntity();
				_camera = null;
			}
			View?.SetEnable(value: false);
			View?.AddClearTask(clearOnlySceneview: true);
			Texture?.Release();
			Texture = null;

			if (_scene != null)
			{
				_scenePool.Add(_scene);
				_scene = null;
			}
		}
	}
}
#endif
