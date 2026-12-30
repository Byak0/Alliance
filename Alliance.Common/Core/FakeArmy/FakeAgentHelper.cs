using System;
using System.Collections.Generic;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using Alliance.Common.Core.Utils;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	public static class FakeAgentHelper
	{
		internal static readonly Dictionary<string, FakeAgent.DefaultClips> _bodyClipsByActionSet = new Dictionary<string, FakeAgent.DefaultClips>(StringComparer.OrdinalIgnoreCase);
		internal static readonly Dictionary<string, (FakeAgent.DefaultClips Mount, FakeAgent.DefaultClips Rider)> _mountedClipsByActionSet = new Dictionary<string, (FakeAgent.DefaultClips, FakeAgent.DefaultClips)>(StringComparer.OrdinalIgnoreCase);

		public static FakeAgent.DefaultClips ResolveBodyClips(string actionSetId)
		{
			if (string.IsNullOrEmpty(actionSetId)) actionSetId = FakeAgent.HumanActionSet;
			if (!_bodyClipsByActionSet.TryGetValue(actionSetId, out FakeAgent.DefaultClips clips))
			{
				clips = new FakeAgent.DefaultClips(
					AllianceData.Instance.GetAnimationOfAction(actionSetId, FakeAgent.BaseIdleAction) ?? AllianceData.Instance.GetAnimationOfAction(FakeAgent.HumanActionSet, FakeAgent.BaseIdleAction) ?? FakeAgent.DefaultIdleClip,
					AllianceData.Instance.GetAnimationOfAction(actionSetId, FakeAgent.BaseWalkAction) ?? AllianceData.Instance.GetAnimationOfAction(FakeAgent.HumanActionSet, FakeAgent.BaseWalkAction),
					AllianceData.Instance.GetAnimationOfAction(actionSetId, FakeAgent.BaseRunAction) ?? AllianceData.Instance.GetAnimationOfAction(FakeAgent.HumanActionSet, FakeAgent.BaseRunAction));
				_bodyClipsByActionSet[actionSetId] = clips;
				Log($"[FakeAgent] body clips for '{actionSetId}': idle '{clips.Idle}', walk '{clips.Walk}', run '{clips.Run}'.", LogLevel.Debug);
			}
			return clips;
		}

		// Monster_usage movement paces: 1 = stand, 2 = walk, 3 = trot, 4 = canter, 5 = gallop.
		private const int UsagePaceStand = 1;
		private const int UsagePaceWalk = 2;
		private const int UsagePaceTrot = 3;

		public static (FakeAgent.DefaultClips Mount, FakeAgent.DefaultClips Rider) ResolveMountedClips(string mountActionSetId, string riderActionSetId, string usageId)
		{
			string cacheKey = $"{mountActionSetId}|{riderActionSetId}|{usageId}";
			if (!_mountedClipsByActionSet.TryGetValue(cacheKey, out (FakeAgent.DefaultClips Mount, FakeAgent.DefaultClips Rider) resolved))
			{
				AllianceData data = AllianceData.Instance;
				AllianceData.MonsterUsageDefinition usage = data.GetMonsterUsage(usageId);
				string idleAction = usage?.GetUpperBodyAction(UsagePaceStand);
				string walkAction = usage?.GetMovementAction(UsagePaceWalk);
				string runAction = usage?.GetMovementAction(UsagePaceTrot);
				resolved.Mount = new FakeAgent.DefaultClips(
					data.GetAnimationOfAction(mountActionSetId, idleAction) ?? OptionalClip(FakeAgent.DefaultMountIdleClip),
					data.GetAnimationOfAction(mountActionSetId, walkAction) ?? OptionalClip(FakeAgent.DefaultMountWalkClip),
					data.GetAnimationOfAction(mountActionSetId, runAction) ?? OptionalClip(FakeAgent.DefaultMountTrotClip));
				resolved.Rider = new FakeAgent.DefaultClips(
					data.GetAnimationOfAction(riderActionSetId, idleAction) ?? OptionalClip(FakeAgent.DefaultMountedIdleClip),
					data.GetAnimationOfAction(riderActionSetId, walkAction),
					data.GetAnimationOfAction(riderActionSetId, runAction));
				_mountedClipsByActionSet[cacheKey] = resolved;
				Log($"[FakeAgent] mounted clips for '{cacheKey}': mount (idle '{resolved.Mount.Idle}', walk '{resolved.Mount.Walk}', run '{resolved.Mount.Run}'), rider (idle '{resolved.Rider.Idle}', walk '{resolved.Rider.Walk}', run '{resolved.Rider.Run}').", LogLevel.Debug);
			}
			return resolved;
		}

		public static string OptionalClip(string clipName) => AllianceData.Instance.ClipExists(clipName) ? clipName : null;
		
		public static SkinMask VisibleSkinMask(Dictionary<int, AllianceData.ItemDefinition> roster)
		{
			SkinMask mask = SkinMask.AllVisible;
			foreach (AllianceData.ItemDefinition item in roster.Values)
			{
				if (item.HasArmor) mask &= item.MeshesMask;
			}
			return mask;
		}

		public static (AllianceData.ItemDefinition MainHand, AllianceData.ItemDefinition OffHand) ElectDrawnWeapons(Dictionary<int, AllianceData.ItemDefinition> roster)
		{
			AllianceData.ItemDefinition mainHand = null;
			AllianceData.ItemDefinition offHand = null;
			for (int slot = (int)EquipmentIndex.Weapon0; slot <= (int)EquipmentIndex.ExtraWeaponSlot; slot++)
			{
				if (!roster.TryGetValue(slot, out AllianceData.ItemDefinition item)) continue;
				if (item.Kind == AllianceData.ItemKind.Ammo || item.Kind == AllianceData.ItemKind.Banner) continue;
				if (item.IsOffHand)
				{
					offHand ??= item;
				}
				else mainHand ??= item;
			}
			return (mainHand, offHand);
		}

		public static AllianceData.HolsterDefinition ResolveHolster(AllianceData.ItemDefinition item, HashSet<string> usedHolsters)
		{
			foreach (string holsterId in item.Holsters)
			{
				AllianceData.HolsterDefinition holster = AllianceData.Instance.GetHolster(holsterId);
				if (holster != null && !usedHolsters.Contains(holster.Id)) return holster;
			}
			return null;
		}

		public static string SheathedMeshOf(AllianceData.ItemDefinition item)
		{
			return FirstNonEmpty(item.HolsterWithWeaponMesh, item.HolsterMesh);
		}

		public static string FirstNonEmpty(string a, string b)
		{
			return !string.IsNullOrEmpty(a) ? a : b;
		}

		private static readonly Dictionary<string, MatrixFrame> _holsterRigCorrectionCache = new Dictionary<string, MatrixFrame>(StringComparer.OrdinalIgnoreCase);

		public static MatrixFrame HolsterRigCorrection(AllianceData.HolsterDefinition holster)
		{
			if (holster == null || string.IsNullOrEmpty(holster.Group) || string.IsNullOrEmpty(holster.Skeleton)) return MatrixFrame.Identity;
			if (_holsterRigCorrectionCache.TryGetValue(holster.Id, out MatrixFrame cached)) return cached;

			MatrixFrame correction = MatrixFrame.Identity;
			try
			{
				AllianceData data = AllianceData.Instance;
				AllianceData.HolsterDefinition anchor = null;
				int anchorUsage = data.GetHolsterRigUsage(holster.Skeleton);
				int anchorPrefix = 0;
				foreach (AllianceData.HolsterDefinition sibling in data.GetHolstersOfGroup(holster.Group))
				{
					if (ReferenceEquals(sibling, holster)) continue;
					if (string.IsNullOrEmpty(sibling.Skeleton) || string.Equals(sibling.Skeleton, holster.Skeleton, StringComparison.OrdinalIgnoreCase)) continue;
					int prefix = CommonPrefixLength(sibling.Id, holster.Id);
					if (prefix <= 0) continue;
					int usage = data.GetHolsterRigUsage(sibling.Skeleton);
					if (usage > anchorUsage || (usage == anchorUsage && prefix > anchorPrefix))
					{
						anchor = sibling;
						anchorUsage = usage;
						anchorPrefix = prefix;
					}
				}
				if (anchor != null)
				{
					int anchorIndex = MBItem.GetItemHolsterIndex(anchor.Id);
					int ownIndex = MBItem.GetItemHolsterIndex(holster.Id);
					if (anchorIndex >= 0 && ownIndex >= 0)
					{
						MatrixFrame anchorFrame = MBItem.GetHolsterFrameByIndex(anchorIndex);
						MatrixFrame ownFrame = MBItem.GetHolsterFrameByIndex(ownIndex);
						// Native frames can come back unfilled: Inverse() asserts on them; Fill() both first.
						anchorFrame.Fill();
						ownFrame.Fill();
						correction = anchorFrame.TransformToParent(ownFrame.Inverse());
					}
				}
			}
			catch (Exception ex)
			{
				Log($"[FakeAgent] rig correction for holster '{holster.Id}' failed ({ex.Message}).", LogLevel.Warning);
				correction = MatrixFrame.Identity;
			}
			_holsterRigCorrectionCache[holster.Id] = correction;
			return correction;
		}

		public static int CommonPrefixLength(string a, string b)
		{
			int length = Math.Min(a?.Length ?? 0, b?.Length ?? 0);
			int i = 0;
			while (i < length && a[i] == b[i]) i++;
			return i;
		}

		public static string HolsterBoneOnMonster(AllianceData.MonsterDefinition monster, string holsterBone)
		{
			switch (holsterBone)
			{
				case "biped_thorax": return monster?.ThoraxBone;
				case "biped_abdomen": return monster?.SpineLowerBone;
				case "biped_item_r": return monster?.MainHandItemBone;
				case "biped_item_l": return monster?.OffHandItemBone;
				case "biped_forearm1_l": return monster?.OffHandItemSecondaryBone;
				case "biped_forearm1_r": return monster?.OffHandItemSecondaryBone?.Replace("l_", "r_");
				default: return holsterBone;
			}
		}

		private const float DegToRad = 0.017453292f;

		public static MatrixFrame WeaponFrameOf(AllianceData.ItemDefinition item)
		{
			Vec3 position = item.WeaponPosition;
			Vec3 rotation = item.WeaponRotation;
			if (position.LengthSquared < 0.0001f && rotation.LengthSquared < 0.0001f) return MatrixFrame.Identity;
			Mat3 rot = Mat3.Identity;
			// Native euler convention (Mat3.ApplyEulerAngles): x -> side, y -> forward, z -> up.
			rot.ApplyEulerAngles(rotation * DegToRad);
			return new MatrixFrame(rot, position);
		}

		/// <summary>Applies the double-colormap shader flag on a material copy, skipping meshes tagged no_team_color.</summary>
		public static void ApplyTeamColor(MetaMesh mesh, uint color1, uint color2)
		{
			if (mesh == null) return;
			for (int i = 0; i < mesh.MeshCount; i++)
			{
				Mesh subMesh = mesh.GetMeshAtIndex(i);
				if (subMesh == null || subMesh.HasTag("no_team_color")) continue;
				subMesh.Color = color1;
				subMesh.Color2 = color2;
				Material material = subMesh.GetMaterial().CreateCopy();
				material.AddMaterialShaderFlag("use_double_colormap_with_mask_texture", showErrors: false);
				subMesh.SetMaterial(material);
			}
		}
		public static sbyte ResolveBone(string skeletonName, string boneName1, string boneName2 = null)
		{
			foreach (string name in new[] { boneName1, boneName2 })
			{
				if (string.IsNullOrEmpty(name)) continue;
				try
				{
					sbyte bone = Skeleton.GetBoneIndexFromName(skeletonName, name);
					if (bone >= 0) return bone;
				}
				catch { }
			}
			return -1;
		}
		/// <summary>Plays a clip on channel 0 and records it in the looper for Tick-driven looping.</summary>
		public static void PlayClipOn(Skeleton skeleton, ref FakeAgent.ClipLooper looper, string clipName, float speed, bool loop, string logPrefix, float maxStartOffset)
		{
			if (skeleton == null || string.IsNullOrEmpty(clipName)) return;
			float randomizedStart = MBRandom.RandomFloat * (speed != 1f ? FakeAgent.MaxFastClipOffset : maxStartOffset);
			try
			{
				skeleton.SetAnimationAtChannel(clipName, 0, speed > 0f ? speed : 1f, -1, randomizedStart);
			}
			catch (Exception ex)
			{
				Log($"{logPrefix}clip '{clipName}' failed ({ex.Message}).", LogLevel.Error);
				return;
			}
			looper.Set(clipName, speed, loop, randomizedStart);
		}

		/// <summary>Bakes the race scale into a frame (mounted riders scale via their local frame under the mount).</summary>
		public static MatrixFrame ScaleFrame(MatrixFrame frame, float bodyScale)
		{
			if (bodyScale == 1f) return frame;
			frame.rotation = frame.rotation * bodyScale;
			return frame;
		}

		/// <summary>Counter-scales a weapon frame: skeleton attach applies the race scale, which weapon meshes must not inherit.</summary>
		public static MatrixFrame UnscaleFrame(MatrixFrame frame, float bodyScale)
		{
			if (bodyScale == 1f) return frame;
			frame.rotation = frame.rotation * (1f / bodyScale);
			return frame;
		}

#if !SERVER
		internal static void FreezeClothForCapture(FakeAgent fake)
		{
			try
			{
				fake._body?.SetClothComponentKeepStateOfAllMeshes(true);
				fake._mountEntity?.SetClothComponentKeepStateOfAllMeshes(true);
			}
			catch (Exception ex)
			{
				Log($"{fake}: freezing cloth for capture failed ({ex.Message}).", LogLevel.Debug);
			}
		}

		/// <summary>Capture support: poses the model at the given phase of the idle or walk clip for one atlas frame.</summary>
		internal static void SetCapturePose(FakeAgent fake, bool idle, float phase)
		{
			try
			{
				Skeleton body = fake._body?.Skeleton;
				if (body == null) return;
				if (fake._seatedOnMount && fake._mountedClips.HasValue)
				{
					FakeAgent.DefaultClips mount = fake._mountedClips.Value.Mount;
					FakeAgent.DefaultClips rider = fake._mountedClips.Value.Rider;
					ApplyPose(fake.Root, idle ? mount.Idle : (mount.Walk ?? mount.Idle), phase);
					ApplyPose(fake._body, idle ? rider.Idle : (rider.Walk ?? rider.Idle), phase);
				}
				else
				{
					FakeAgent.DefaultClips clips = fake._bodyClips ?? FakeAgentHelper.ResolveBodyClips(FakeAgent.HumanActionSet);
					ApplyPose(fake.Root, idle ? clips.Idle : (clips.Walk ?? clips.Idle), phase);
				}
			}
			catch (Exception ex)
			{
				Log($"{fake}: setting the capture pose failed ({ex.Message}).", LogLevel.Debug);
			}
		}

		/// <summary>Capture support: true when the body and mount report their resources loaded (a failed check reports ready).</summary>
		internal static bool AreVisualResourcesReady(FakeAgent fake)
		{
			try
			{
				if (fake._body != null && fake._body.WeakEntity.IsValid && !fake._body.CheckResources(true, true)) return false;
				if (fake._mountEntity != null && fake._mountEntity.WeakEntity.IsValid && !fake._mountEntity.CheckResources(true, true)) return false;
				return true;
			}
			catch (Exception ex)
			{
				Log($"{fake}: resource check failed ({ex.Message}) - treating visuals as ready.", LogLevel.Debug);
				return true;
			}
		}

		/// <summary>Capture/runtime support: walk clip duration (s) driving the walk atlas playback of a key.</summary>
		internal static float ResolveImpostorWalkCycleSeconds(FakeAgent fake, AllianceData.CharacterDefinition character, int equipmentSeed, bool mounted)
		{
			FakeAgent.DefaultClips clips = ResolveImpostorClips(fake, character, equipmentSeed, mounted);
			return MeasureClipSeconds(clips.Walk ?? clips.Idle);
		}

		/// <summary>The clip pair an impostor key's frames are captured from / played at.</summary>
		private static FakeAgent.DefaultClips ResolveImpostorClips(FakeAgent fake, AllianceData.CharacterDefinition character, int equipmentSeed, bool mounted)
		{
			if (mounted)
			{
				// The capture model carries its own mount; a runtime Lod2 fake resolves the mount from its roster.
				if (fake._tier != FakeAgent.FakeAgentTier.Lod2Impostor)
					return fake._seatedOnMount && fake._mountedClips.HasValue ? fake._mountedClips.Value.Mount : ResolveBodyClipSet(fake);
				AllianceData.MonsterDefinition mountMonster = ResolveRosterMountMonster(character, equipmentSeed);
				if (mountMonster != null)
					return ResolveMountedClips(mountMonster.ActionSetId, fake._bodyActionSetId, mountMonster.MonsterUsage).Mount;
			}
			return ResolveBodyClipSet(fake);
		}

		private static FakeAgent.DefaultClips ResolveBodyClipSet(FakeAgent fake) =>
			fake._bodyClips ?? ResolveBodyClips(fake._bodyActionSetId ?? FakeAgent.HumanActionSet);

		private static AllianceData.MonsterDefinition ResolveRosterMountMonster(AllianceData.CharacterDefinition character, int equipmentSeed)
		{
			try
			{
				if (character.SelectResolvedRoster(equipmentSeed).TryGetValue((int)EquipmentIndex.ArmorItemEndSlot, out AllianceData.ItemDefinition mountItem)
					&& mountItem != null && mountItem.Kind == AllianceData.ItemKind.Mount)
					return AllianceData.Instance.GetMonster(mountItem.MountMonsterId);
			}
			catch (Exception ex)
			{
				Log($"[FakeAgent] mount clip resolution failed ({ex.Message}).", LogLevel.Debug);
			}
			return null;
		}

		private static float MeasureClipSeconds(string clip)
		{
			if (string.IsNullOrEmpty(clip)) return 0f;
			try
			{
				return MBAnimation.GetAnimationDuration(clip);
			}
			catch (Exception ex)
			{
				Log($"[FakeAgent] reading the clip duration of '{clip}' failed ({ex.Message}).", LogLevel.Debug);
				return 0f;
			}
		}

		internal static void ApplyPose(GameEntity entity, string clip, float phase)
		{
			Skeleton skeleton = entity?.Skeleton;
			if (skeleton == null || string.IsNullOrEmpty(clip)) return;
			try
			{
				skeleton.Freeze(false);
				skeleton.SetAnimationAtChannel(clip, 0, 1f, 0f, phase);
				skeleton.TickAnimationsAndForceUpdate(0.001f, entity.GetGlobalFrame(), false);
				skeleton.Freeze(true);
			}
			catch (Exception ex)
			{
				Log($"capture pose '{clip}' at {phase:0.00} failed ({ex.Message}).", LogLevel.Debug);
			}
		}

		/// <summary>Movement heading (radians) encoded in a frame; shared convention of FakeAgent.Tick and the impostor quad/batch/capture paths.</summary>
		internal static float ExtractYaw(MatrixFrame frame)
		{
			Vec3 forward = frame.rotation.f;
			return (float)Math.Atan2(-forward.x, forward.y);
		}
#endif
	}
}
