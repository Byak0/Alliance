#if !SERVER
using System;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using Alliance.Common.Core.Utils;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>
	/// The capture set-up shared by every impostor generation: a dedicated EMPTY scene with
	/// our own atmosphere, the capture camera, model framing/calibration and view rotation. 
	/// One capture at a time, driven by FakeImpostorCache.
	/// </summary>
	internal static class FakeImpostorCaptureScene
	{
		internal static Scene _scene;
		internal static Camera _camera;
		/// <summary>Origin of the capture: the model rotates around it for the view captures
		/// and the camera frames on it.</summary>
		internal static Vec3 _captureAnchor;
		/// <summary>Entity yaw of the front view after pose calibration; the other views are
		/// captured by rotating the model around this yaw in 90° steps.</summary>
		internal static float _captureFrontYaw;

		internal static Texture LastCaptureRT;
		/// <summary>Race scale of the model being captured (BodyScale) - lets the overlay
		/// preview size agents by their race scale (big races render bigger in the preview).</summary>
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

		/// <summary>Rotates the capture model to the given view (0 front, 1 right, 2 back,
		/// 3 left); the camera stay fixed. The race scale lives in the entity
		/// frame's rotation basis: a fresh yaw matrix MUST re-apply it, otherwise giant races
		/// render at skeleton-native size.</summary>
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
					// Per-view bounds diagnostic: the mounted captures appeared to change SCALE
					// between views in the live preview - this tells whether the MODEL actually
					// changes bounds per view (animation/meshes) or the difference is downstream
					// (camera/RT sampling).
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

		/// <summary>Scale carried by the capture model's move root. Seated captures rotate the
		/// mount (scale 1; the rider's race scale sits in its local frame), on-foot captures
		/// rotate the body itself, whose frame carries the race scale.</summary>
		internal static float CaptureFrameScale(FakeAgent model)
		{
			if (model == null) return 1f;
			return model.IsSeatedOnMount ? 1f : model.BodyScale;
		}

		// Frames the capture camera on the model's ACTUAL bounds instead of fixed per-mounted
		// guesses (helmets, back weapons, big custom races were cropped). Returns the world
		// height the texture covers; every impostor quad of that key is sized to match.
		// Width follows the 1:2 tableau aspect.
		private const float FrameMargin = 1.15f;
		private const float MinCameraDistance = 3.2f;
		/// <summary>Camera height for every capture: a person's eye level.</summary>
		private const float EyeHeight = 1.6f;
		/// <summary>Vertical fov cap (radians): the camera backs off to keep it, avoiding the
		/// wide-angle distortion a close camera produces on tall frames.</summary>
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
				// Anchor the frame bottom at the model ORIGIN (= ground contact): the AABB of
				// mounts/big races dips below it (straps, hooves) and anchoring there sank them.
				float height = max.z - _captureAnchor.z;
				LastModelRaceScale = model.BodyScale;
				modelBackX = min.x - _captureAnchor.x;
				// The frame is centered on the capture anchor and every view rotates the model
				// AROUND that anchor, so each side needs the largest RADIAL extent from the
				// anchor - not the AABB span (a mount's head reaches far in front of the saddle
				// while the body barely extends behind it: span-based framing clipped it).
				float extentX = Math.Max(Math.Abs(min.x - _captureAnchor.x), Math.Abs(max.x - _captureAnchor.x));
				float extentY = Math.Max(Math.Abs(min.y - _captureAnchor.y), Math.Abs(max.y - _captureAnchor.y));
				horizontal = 2f * Math.Max(extentX, extentY);
				if (height > 0.2f && height < 20f)
				{
					// Tableau aspect is 1:2 (width = height/2): a wide model needs a taller frame.
					frameHeight = Math.Max(height, horizontal * 2f) * FrameMargin;
					// Human viewpoint: the camera stays at eye height and looks at the frame center.
					// The distance keeps the vertical fov moderate (a close camera on a tall frame
					// = wide fov = strong perspective distortion) and stays outside the model depth.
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

		// Facing self-calibration: some characters can render a quarter turn sideways. The
		// thorax bone frame (entity-LOCAL space) gives the pose offset from the entity front;
		// clean quarter/half-turn offsets are corrected by rotating the entity by the offset's
		// inverse, so entity yaw + pose offset lands back on the camera direction.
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
				// Entity-LOCAL pose offset (Vec2.RotationInRadians = Atan2(-x, y)): 0 = the pose
				// faces the entity front (which StartNext yawed toward the camera).
				float poseOffsetYaw = (float)Math.Atan2(-facing.x, facing.y);
				float errorDeg = poseOffsetYaw * 57.29578f;
				// Normalize to [-180, 180].
				while (errorDeg > 180f) errorDeg -= 360f;
				while (errorDeg < -180f) errorDeg += 360f;
				// Snap: only correct clean quarter/half-turn offsets - captures within ~35 deg of
				// correct stay untouched.
				bool snap = Math.Abs(errorDeg) > 55f && Math.Abs(errorDeg) < 125f;
				if (!snap) return;
				// New entity yaw = the camera-facing yaw StartNext applied (-PI/2) minus the pose
				// offset, so entity yaw + pose offset = camera facing again. Re-apply the race
				// scale: a fresh Mat3 has unit basis vectors and would drop it (see ApplyCaptureView).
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