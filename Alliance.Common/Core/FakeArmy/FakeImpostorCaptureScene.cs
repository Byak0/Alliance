#if !SERVER
using System;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using Alliance.Common.Core.Utils;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>Capture set-up shared by all impostor generation: a dedicated empty scene with its own atmosphere, capture camera and framing; 
	/// one capture at a time, driven by FakeImpostorCache.</summary>
	internal static class FakeImpostorCaptureScene
	{
		internal static Scene _scene;
		internal static Camera _camera;
		/// <summary>Origin the model rotates around for the view captures; the camera frames on it.</summary>
		internal static Vec3 _captureAnchor;
		/// <summary>Entity yaw of the front view; the other views rotate the model around it in 90° steps.</summary>
		internal static float _captureFrontYaw;

		internal static Texture LastCaptureRT;
		/// <summary>Race scale of the last captured model, for preview sizing.</summary>
		internal static float LastModelRaceScale = 1f;

		internal static void EnsureCaptureScene()
		{
			if (_scene != null) return;
			_scene = Scene.CreateNewScene(initialize_physics: false, enable_decals: false, DecalAtlasGroup.Battle);
			_scene.SetName("FakeImpostorCaptureScene");
			_scene.EnsurePostfxSystem();
			_scene.SetAtmosphereWithName("al_fake_capture");
			_scene.SetShadow(true);
			_captureAnchor = Vec3.Zero;
		}

		/// <summary>Rotates the capture model to the given view (0 front, 1 right, 2 back, 3 left); the camera stays fixed.</summary>
		internal static void ApplyCaptureView(FakeAgent model, int view)
		{
			try
			{
				GameEntity root = model?.Root;
				if (root == null || !root.WeakEntity.IsValid) return;
				MatrixFrame frame = root.GetGlobalFrame();
				float scale = CaptureFrameScale(model);
				Mat3 rotation = Mat3.Identity;
				rotation.ApplyEulerAngles(new Vec3(0f, 0f, _captureFrontYaw + view * (2f * (float)Math.PI / FakeImpostorCache.ViewCount)));
				if (scale > 0.0001f && Math.Abs(scale - 1f) > 0.0001f) rotation.ApplyScaleLocal(scale);
				frame.rotation = rotation;
				root.SetGlobalFrame(frame, true);
				try
				{
					root.ValidateBoundingBox();
					root.RecomputeBoundingBox();
					BoundingBox box = root.GetGlobalBoundingBox();
					Log($"[FakeImpostorCache] capture view {view} bounds: min ({box.min.x:0.00}, {box.min.y:0.00}, {box.min.z:0.00}) max ({box.max.x:0.00}, {box.max.y:0.00}, {box.max.z:0.00}) [anchor {_captureAnchor.x:0.00}, {_captureAnchor.y:0.00}, {_captureAnchor.z:0.00}].", LogLevel.Debug);
				}
				catch (Exception ex)
				{
					Log($"[FakeImpostorCache] view {view} bounds diagnostic failed ({ex.Message}).", LogLevel.Debug);
				}
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] rotating the capture model to view {view} failed ({ex.Message}).", LogLevel.Debug);
			}
		}

		/// <summary>Scale carried by the capture model's move root: the mount (seated) or the body's race scale.</summary>
		internal static float CaptureFrameScale(FakeAgent model)
		{
			if (model == null) return 1f;
			return model.IsSeatedOnMount ? 1f : model.BodyScale;
		}

		// Frames the camera on the model's actual bounds; every impostor quad of the key is sized to the framed height.
		private const float FrameMargin = 1.15f;
		private const float MinCameraDistance = 3.2f;
		private const float EyeHeight = 1.6f;
		/// <summary>Vertical fov cap (radians): the camera backs off to keep it and avoid close-camera distortion.</summary>
		private const float MaxVerticalFovRad = 35f * 0.017453292f;

		/// <summary>Frames the camera on the model's bounds. Returns the framed world height.</summary>
		internal static float FrameCamera(FakeAgent model, FakeImpostorCache.Request request)
		{
			float frameHeight = request.Mounted ? 3.1f : 2.1f;
			float cameraDistance = request.Mounted ? 4.2f : 3.2f;
			float lookHeight = request.Mounted ? 1.35f : 0.95f;
			float modelBackX = -0.5f;
			float horizontal = 0f;
			try
			{
				GameEntity root = model.Root;
				root.ValidateBoundingBox();
				root.RecomputeBoundingBox();
				BoundingBox box = root.GetGlobalBoundingBox();
				Vec3 min = box.min, max = box.max;
				// Anchor the frame bottom at the model origin (ground contact) - the AABB of mounts/big races dips below it.
				float height = max.z - _captureAnchor.z;
				LastModelRaceScale = model.BodyScale;
				modelBackX = min.x - _captureAnchor.x;
				// Views rotate the model around the anchor, so each side needs the largest RADIAL extent from it - not the AABB span.
				float extentX = Math.Max(Math.Abs(min.x - _captureAnchor.x), Math.Abs(max.x - _captureAnchor.x));
				float extentY = Math.Max(Math.Abs(min.y - _captureAnchor.y), Math.Abs(max.y - _captureAnchor.y));
				horizontal = 2f * Math.Max(extentX, extentY);
				if (height > 0.2f && height < 20f)
				{
					// Tableau aspect is 1:2 (width = height/2): a wide model needs a taller frame.
					frameHeight = Math.Max(height, horizontal * 2f) * FrameMargin;
					// Camera at eye height looking at the frame center; the distance keeps the fov moderate.
					float halfFovTan = (float)Math.Tan(MaxVerticalFovRad / 2f);
					cameraDistance = Math.Max(Math.Max(MinCameraDistance, (max.x - min.x) + 1.2f), frameHeight / 2f / halfFovTan);
					lookHeight = frameHeight / 2f;
					Log($"[FakeImpostorCache] '{request.Key}' framing: AABB height {height:0.00} m, horizontal {horizontal:0.00} m -> frame {frameHeight:0.00} m at {cameraDistance:0.00} m (race scale {CaptureFrameScale(model):0.00}).", LogLevel.Debug);
				}
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] bounding-box framing for '{request.Key}' failed ({ex.Message}) - fixed framing used.", LogLevel.Debug);
			}
			_camera.SetFovVertical(2f * (float)Math.Atan(frameHeight / 2f / cameraDistance), 0.5f, 0.1f, 50f);
			_camera.LookAt(_captureAnchor + new Vec3(cameraDistance, 0f, EyeHeight), _captureAnchor + new Vec3(0f, 0f, lookHeight), new Vec3(0f, 0f, 1f));
			return frameHeight;
		}

		// Self-calibration: some characters render a quarter turn sideways;
		// clean quarter/half-turn pose offsets are corrected via the thorax bone frame.
		private static readonly bool ImpostorYawCalibration = true;

		internal static void CalibrateModelFacing(FakeAgent model, FakeImpostorCache.Request request)
		{
			if (!ImpostorYawCalibration) return;
			try
			{
				AllianceData.MonsterDefinition monster = AllianceData.Instance.GetMonster(request.Character.RaceId);
				string skeletonName = AllianceData.Instance.GetSkeletonForActionSet(monster?.ActionSetId);
				string thoraxBone = !string.IsNullOrEmpty(monster?.ThoraxBone) ? monster.ThoraxBone : "biped_thorax";
				GameEntity entity = model.Root;
				Skeleton skeleton = entity?.Skeleton;
				if (string.IsNullOrEmpty(skeletonName) || skeleton == null) return;
				sbyte thorax = Skeleton.GetBoneIndexFromName(skeletonName, thoraxBone);
				if (thorax < 0)
				{
					Log($"[FakeImpostorCache] '{request.Key}' calibration skipped - bone '{thoraxBone}' not on skeleton '{skeletonName}'.", LogLevel.Debug);
					return;
				}
				// Force a pose tick so the idle pose is meaningful (same trick as SeatRiderOnMount).
				skeleton.TickAnimations(0f, entity.GetGlobalFrame(), false);
				Vec3 facing = entity.GetBoneEntitialFrameWithIndex(thorax).rotation.f;
				facing.z = 0f;
				if (facing.LengthSquared < 0.0001f) return;
				facing = facing.NormalizedCopy();
				// Entity-local pose offset (0 = the pose faces the entity front, yawed toward the camera by StartNext).
				float poseOffsetYaw = (float)Math.Atan2(-facing.x, facing.y);
				float errorDeg = poseOffsetYaw * 57.29578f;
				while (errorDeg > 180f) errorDeg -= 360f;
				while (errorDeg < -180f) errorDeg += 360f;
				// Snap: only correct clean quarter/half-turn offsets - captures within ~35 deg of correct stay untouched.
				bool snap = Math.Abs(errorDeg) > 55f && Math.Abs(errorDeg) < 125f;
				if (!snap) return;
				// New yaw = camera-facing yaw StartNext applied (-PI/2) minus the pose offset; re-apply the race scale (a fresh Mat3 drops it).
				float newYaw = -(float)Math.PI / 2f - poseOffsetYaw;
				float scale = model.IsSeatedOnMount ? 1f : model.BodyScale;
				Mat3 rotation = Mat3.Identity;
				rotation.ApplyEulerAngles(new Vec3(0f, 0f, newYaw));
				if (scale > 0.0001f && Math.Abs(scale - 1f) > 0.0001f) rotation.ApplyScaleLocal(scale);
				entity.SetGlobalFrame(new MatrixFrame(rotation, entity.GetGlobalFrame().origin), true);
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] facing calibration for '{request.Key}' failed ({ex.Message}).", LogLevel.Warning);
			}
		}
	}
}
#endif