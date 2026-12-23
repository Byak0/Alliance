using System;
using System.Collections.Generic;
using Alliance.Common.Patch.Utilities;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.ObjectSystem;
using Alliance.Common.Core.Utils;

#if !SERVER
using TaleWorlds.MountAndBlade.View.Tableaus.Thumbnails;
#endif
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>Lod0/Lod1/Lod2 visual builders and dressing machinery (bodies, weapons, mounts, banners, colors).</summary>
	internal static class FakeAgentVisuals
	{
		private static readonly Dictionary<string, MatrixFrame> _seatByMountSkeleton = new Dictionary<string, MatrixFrame>();
		// Shared parent per scene (a mission and a tableau scene can hold fakes at the same time)
		private static readonly Dictionary<Scene, GameEntity> _roots = new Dictionary<Scene, GameEntity>();

		internal static GameEntity GetOrCreateRoot(Scene scene)
		{
			// WeakEntity.IsValid detects entities destroyed with their scene.
			if (!_roots.TryGetValue(scene, out GameEntity root) || root == null || !root.WeakEntity.IsValid)
			{
				// Prune roots destroyed with their scene - the dictionary would otherwise pin them.
				List<Scene> deadScenes = null;
				foreach (KeyValuePair<Scene, GameEntity> entry in _roots)
				{
					if (entry.Value == null || !entry.Value.WeakEntity.IsValid)
						(deadScenes ??= new List<Scene>()).Add(entry.Key);
				}
				if (deadScenes != null)
				{
					foreach (Scene dead in deadScenes) _roots.Remove(dead);
				}

				root = GameEntity.CreateEmpty(scene, true, false, false);
				root.EntityFlags |= EntityFlags.DontSaveToScene;
				root.Name = "FakeAgents";
				_roots[scene] = root;
			}
			return root;
		}

		internal static void RemoveSceneRoot(Scene scene)
		{
			if (_roots.TryGetValue(scene, out GameEntity root))
			{
				if (root != null && root.WeakEntity.IsValid) root.Remove(0);
				_roots.Remove(scene);
			}
		}

		internal static void RemoveAllRoots()
		{
			foreach (KeyValuePair<Scene, GameEntity> entry in _roots)
			{
				if (entry.Value != null && entry.Value.WeakEntity.IsValid) entry.Value.Remove(0);
			}
			_roots.Clear();
		}

		internal static void GenerateVisualsForTier(FakeAgent fake, AllianceData.CharacterDefinition character, int equipmentSeed, AllianceData.SkinDefinition skin, AllianceData.MonsterDefinition monster, string bodyPropertiesCode, uint color1, uint color2, bool weaponsDrawn, bool swapColors = false)
		{
#if !SERVER
			if (fake._tier == FakeAgent.FakeAgentTier.Lod2Impostor)
			{
				FakeAgentImpostor.GenerateVisualsForLod2(fake, character, equipmentSeed, swapColors);
				return;
			}
			if (fake._tier == FakeAgent.FakeAgentTier.Lod0FullVisuals)
			{
				if (Game.Current == null)
				{
					Log($"{fake}: no Game - Lod0 unavailable, degrading to Lod1.", LogLevel.Debug);
				}
				else if (FakeAgent._lod0Count >= FakeAgent.MaxLod0Fakes)
				{
					Log($"{fake}: Lod0 budget reached ({FakeAgent.MaxLod0Fakes}) - degrading to Lod1.", LogLevel.Warning);
				}
				else
				{
					Dictionary<int, string> slotItems = character.SelectRoster(equipmentSeed);
					Dictionary<int, AllianceData.ItemDefinition> resolvedRoster = character.SelectResolvedRoster(equipmentSeed);
					if (GenerateVisualsForLod0(fake, character, slotItems, resolvedRoster, bodyPropertiesCode, skin, monster, color1, color2, weaponsDrawn))
					{
						FakeAgent._lod0Count++;
						// A fresh slot takes over: re-arm the (idempotent) release flag.
						fake._lod0SlotReleased = false;
						return;
					}
				}
				fake._tier = FakeAgent.FakeAgentTier.Lod1SimpleSkeleton;
			}
#endif
#if SERVER
			// No rendering server-side: visual tiers fall back to Lod1 (callers read the final tier).
			if (fake._tier == FakeAgent.FakeAgentTier.Lod2Impostor || fake._tier == FakeAgent.FakeAgentTier.Lod0FullVisuals)
				fake._tier = FakeAgent.FakeAgentTier.Lod1SimpleSkeleton;
#endif
			// Lod1: a raw skeleton wearing the character's meshes. Relatively cheap, but no morph key.
			GenerateVisualsForLod1(fake, character.SelectResolvedRoster(equipmentSeed), skin, monster, color1, color2, weaponsDrawn);
		}

#if !SERVER

		/// <summary>Lod0: native BasicCharacterTableau body pipeline; the required tier for UI previews.</summary>
		[System.Runtime.ExceptionServices.HandleProcessCorruptedStateExceptions, System.Security.SecurityCritical]
		internal static bool GenerateVisualsForLod0(FakeAgent fake, AllianceData.CharacterDefinition character, Dictionary<int, string> slotItems, Dictionary<int, AllianceData.ItemDefinition> resolvedRoster, string bodyPropertiesCode, AllianceData.SkinDefinition skin, AllianceData.MonsterDefinition monster, uint color1, uint color2, bool weaponsDrawn)
		{
			try
			{
				// Native Equipment drives the coverage/deform types; mount slots are dressed by Dress.
				Equipment equipment = new Equipment();
				foreach (KeyValuePair<int, string> entry in slotItems)
				{
					if (entry.Key == (int)EquipmentIndex.ArmorItemEndSlot || entry.Key == (int)EquipmentIndex.HorseHarness) continue;
					ItemObject item = MBObjectManager.Instance?.GetObject<ItemObject>(entry.Value);
					if (item == null) continue;
					equipment[entry.Key] = new EquipmentElement(item);
				}

				BodyProperties.FromString(!string.IsNullOrEmpty(bodyPropertiesCode) ? bodyPropertiesCode : FakeAgent.DefaultBodyPropertiesString, out BodyProperties bodyProperties);
				int race = TaleWorlds.Core.FaceGen.GetRaceOrDefault(character.RaceId);
				bool isFemale = bodyProperties.Age >= 14f && character.IsFemale;

				fake._body = GameEntity.CreateEmpty(fake._scene, true, false, false);
				GetOrCreateRoot(fake._scene).AddChild(fake._body);
				fake._body.SetGlobalFrame(FakeAgentHelper.ScaleFrame(fake._frame, fake._bodyScale));

				// Native parity (BasicCharacterTableau): skeleton recreated per generation, bound to the hardcoded human action set.
				try
				{
					AnimationSystemData animationSystemData = AnimationSystemData.GetHardcodedAnimationSystemDataForHumanSkeleton();
					fake._body.Skeleton = MBSkeletonExtensions.CreateWithActionSet(ref animationSystemData);
				}
				catch (Exception skeletonEx)
				{
					Log($"{fake}: action-set skeleton creation failed ({skeletonEx.Message}) - Lod1 fallback.", LogLevel.Error);
					fake._body.Remove(0);
					fake._body = null;
					return false;
				}

				// Native AgentVisuals body params; prepareImmediately must be true - deferred preparation crashes.
				SkinGenerationParams skinParams = new SkinGenerationParams(
					(int)equipment.GetSkinMeshesMask(),
					equipment.GetUnderwearType(isFemale),
					(int)equipment.BodyMeshType,
					(int)equipment.HairCoverType,
					(int)equipment.BeardCoverType,
					(int)equipment.BodyDeformType,
					true, 0f, isFemale ? 1 : 0, race, false, false, 0);

				// Gloves handed to the generator so body-deform morphs reach them (native tableau convention).
				int glovesSlot = (int)EquipmentIndex.Gloves;
				MetaMesh glovesMesh = null;
				if (slotItems.TryGetValue(glovesSlot, out string glovesId))
				{
					AllianceData.ItemDefinition glovesItem = AllianceData.Instance.GetItem(glovesId);
					if (glovesItem != null)
					{
						glovesMesh = GetMesh(fake, glovesItem, glovesItem.MeshName, color1, color2, fake._cultureId);
						if (glovesMesh != null) fake._body.AddMultiMeshToSkeleton(glovesMesh);
					}
				}

				MBAgentVisuals.FillEntityWithBodyMeshesWithoutAgentVisuals(fake._body, skinParams, bodyProperties, glovesMesh);
				fake._body.CheckResources(addToQueue: true, checkFaceResources: true);

				// Gear on top of the native-filled body; gloves were added above, the mount via Dress.
				Dress(fake, resolvedRoster, skin, monster, color1, color2, weaponsDrawn, fake._cultureId, addBodyMeshes: false, preAttachedSlot: glovesSlot);
				return true;
			}
			catch (Exception ex)
			{
				Log($"{fake}: Lod0 creation failed for character '{character.Id}' (race '{character.RaceId}', female: {character.IsFemale}) ({ex.Message}) - Lod1 fallback.", LogLevel.Error);
				if (fake._body != null)
				{
					fake._body.Remove(0);
					fake._body = null;
				}
				return false;
			}
		}

#endif

		private static readonly System.Diagnostics.Stopwatch _lod1CreateWatch = new System.Diagnostics.Stopwatch();
		public static double Lod1EntityMs { get; private set; }
		public static double Lod1DressMs { get; private set; }
		public static int Lod1CreateCount { get; private set; }
		public static void ResetLod1CreateStats() { Lod1EntityMs = 0; Lod1DressMs = 0; Lod1CreateCount = 0; }

		internal static void GenerateVisualsForLod1(FakeAgent fake, Dictionary<int, AllianceData.ItemDefinition> roster, AllianceData.SkinDefinition skin, AllianceData.MonsterDefinition monster, uint color1, uint color2, bool weaponsDrawn)
		{
			// Mounted fakes are never pooled: the native mount creation key is fake-specific.
			string poolKey = BodyReuseEnabled ? BuildLod1PoolKey(fake, roster, weaponsDrawn) : null;
			if (poolKey != null && TryTakePooledLod1(fake, poolKey, out GameEntity pooledBody))
			{
				fake._body = pooledBody;
				fake._pooledVisualsKey = poolKey;
				fake._body.SetGlobalFrame(FakeAgentHelper.ScaleFrame(fake._frame, fake._bodyScale));
				fake._body.SetVisibilityExcludeParents(fake._visible);
				// The next LOD2 period must re-aim the impostor body at the camera.
				fake._impostorYawValid = false;
				return;
			}
			fake._body = GameEntity.CreateEmpty(fake._scene, true, false, false);
			_lod1CreateWatch.Restart();
			GetOrCreateRoot(fake._scene).AddChild(fake._body);
			fake._body.SetGlobalFrame(FakeAgentHelper.ScaleFrame(fake._frame, fake._bodyScale));
			try
			{
				fake._body.CreateSimpleSkeleton(skin.Skeleton);
			}
			catch (Exception ex)
			{
				Log($"{fake}: skeleton '{skin.Skeleton}' creation failed ({ex.Message}) - skipped.", LogLevel.Error);
				fake._body.Remove(0);
				fake._body = null;
				Lod1EntityMs += _lod1CreateWatch.Elapsed.TotalMilliseconds;
				Lod1DressMs += 0;
				Lod1CreateCount++;
				return;
			}
			Lod1EntityMs += _lod1CreateWatch.Elapsed.TotalMilliseconds;
			_lod1CreateWatch.Restart();

			Dress(fake, roster, skin, monster, color1, color2, weaponsDrawn, fake._cultureId);
			Lod1DressMs += _lod1CreateWatch.Elapsed.TotalMilliseconds;
			Lod1CreateCount++;
			if (poolKey != null && fake._body != null && RegisterNewPooledLod1(fake, poolKey))
			{
				// Set the key ONLY when registered: an unregistered key leaks the body visible on demotion.
				fake._pooledVisualsKey = poolKey;
			}
		}
		private sealed class Lod1PoolEntry
		{
			public string Key;
			public GameEntity Body;
		}

		// Pooled dressed, unmounted Lod1 bodies; the cap must exceed the concurrent Lod1 population.
		private const int MaxLod1PoolEntries = 2048;
		private static readonly Dictionary<string, Stack<Lod1PoolEntry>> _lod1PoolFree = new Dictionary<string, Stack<Lod1PoolEntry>>(StringComparer.Ordinal);
		private static readonly Dictionary<FakeAgent, Lod1PoolEntry> _lod1PoolInUse = new Dictionary<FakeAgent, Lod1PoolEntry>();
		private static int _lod1PoolSize;

		/// <summary>Lod1 pool + parked impostor bodies; pooled bodies swap between fakes, impostors park in place.</summary>
		internal static bool BodyReuseEnabled = true;

		private static bool TryTakePooledLod1(FakeAgent fake, string key, out GameEntity body)
		{
			body = null;
			if (key == null) { _lod1PoolMisses++; return false; }
			if (_lod1PoolFree.TryGetValue(key, out Stack<Lod1PoolEntry> free) && free.Count > 0)
			{
				// LIFO: most recently returned body first (nearest to the action) keeps the parked window short.
				Lod1PoolEntry entry = free.Pop();
				if (entry.Body != null && entry.Body.WeakEntity.IsValid && entry.Body.Scene == fake._scene)
				{
					_lod1PoolInUse[fake] = entry;
					body = entry.Body;
					_lod1PoolHits++;
					return true;
				}
				_lod1PoolSize--;
			}
			_lod1PoolMisses++;
			return false;
		}

		private static int _lod1PoolHits;
		private static int _lod1PoolMisses;

		public static string GetLod1PoolDiagnostics()
		{
			int free = 0;
			foreach (Stack<Lod1PoolEntry> stack in _lod1PoolFree.Values) free += stack.Count;
			return $"pool {_lod1PoolSize} (free {free}) hits {_lod1PoolHits} misses {_lod1PoolMisses}";
		}

		public static void ResetLod1PoolDiagnostics()
		{
			_lod1PoolHits = 0;
			_lod1PoolMisses = 0;
		}

		private static bool RegisterNewPooledLod1(FakeAgent fake, string key)
		{
			if (!BodyReuseEnabled) return false;
			// Beyond the cap: return false so the caller destroys the body instead of leaking it in-use.
			if (_lod1PoolSize >= MaxLod1PoolEntries) return false;
			_lod1PoolInUse[fake] = new Lod1PoolEntry { Key = key, Body = fake._body };
			_lod1PoolSize++;
			return true;
		}

		internal static void ReturnPooledLod1(FakeAgent fake)
		{
			if (!_lod1PoolInUse.TryGetValue(fake, out Lod1PoolEntry entry)) return;
			_lod1PoolInUse.Remove(fake);
			if (entry.Body != null && entry.Body.WeakEntity.IsValid)
			{
				entry.Body.SetVisibilityExcludeParents(false);
				if (!_lod1PoolFree.TryGetValue(entry.Key, out Stack<Lod1PoolEntry> free))
				{
					free = new Stack<Lod1PoolEntry>();
					_lod1PoolFree[entry.Key] = free;
				}
				free.Push(entry);
			}
			else
			{
				// The entry died with its scene: it was counted in-use.
				_lod1PoolSize--;
			}
		}
		internal static void ClearLod1Pool()
		{
			foreach (Stack<Lod1PoolEntry> free in _lod1PoolFree.Values)
				foreach (Lod1PoolEntry entry in free)
					try { entry.Body?.Remove(0); } catch { }
			_lod1PoolFree.Clear();
			_lod1PoolInUse.Clear();
			_lod1PoolSize = 0;
		}

		private static string BuildLod1PoolKey(FakeAgent fake, Dictionary<int, AllianceData.ItemDefinition> roster, bool weaponsDrawn)
		{
			if (fake._character == null || fake._scene == null) return null;
			foreach (AllianceData.ItemDefinition item in roster.Values)
				if (item != null && item.Kind == AllianceData.ItemKind.Mount) return null;
			return $"{fake._character.Id}|{fake._equipmentSeed}|{fake._color1}|{fake._color2}|{fake._swapColors}|{weaponsDrawn}|{fake._cultureId}";
		}

		internal static void Dress(FakeAgent fake, Dictionary<int, AllianceData.ItemDefinition> roster, AllianceData.SkinDefinition skin, AllianceData.MonsterDefinition monster, uint color1, uint color2, bool weaponsDrawn, string cultureId, bool addBodyMeshes = true, int? preAttachedSlot = null)
		{
			// Skipped in Lod0: the native body generator already produced them.
			if (addBodyMeshes) AddBodyMeshes(fake, skin, FakeAgentHelper.VisibleSkinMask(roster));

			AllianceData.ItemDefinition mountItem = null;
			AllianceData.ItemDefinition harnessItem = null;
			AllianceData.ItemDefinition mainHand = null;
			AllianceData.ItemDefinition offHand = null;
			HashSet<string> usedHolsters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (weaponsDrawn) (mainHand, offHand) = FakeAgentHelper.ElectDrawnWeapons(roster);

			// Items with has_lower_holster_priority claim their holster after the others.
			List<AllianceData.ItemDefinition> lowerHolsterPriority = new List<AllianceData.ItemDefinition>();

			int sheathedCount = 0;
			int maxSheathed = fake._maxSheathed;

			foreach (KeyValuePair<int, AllianceData.ItemDefinition> pair in roster)
			{
				AllianceData.ItemDefinition item = pair.Value;
				// Lod0: the gloves mesh was handed to the body generator (morphs) and is already attached.
				if (preAttachedSlot.HasValue && pair.Key == preAttachedSlot.Value) continue;
				switch (item.Kind)
				{
					case AllianceData.ItemKind.Mount: mountItem = item; continue;
					case AllianceData.ItemKind.MountHarness: harnessItem = item; continue;
					// Banner: hidden while sheathed, carried in the off hand (with the culture's sigils/colors) when drawn.
					case AllianceData.ItemKind.Banner:
						if (weaponsDrawn) AttachBanner(fake, item, skin.Skeleton, monster, color1, color2, cultureId);
						continue;
				}
				bool drawn = ReferenceEquals(item, mainHand) || ReferenceEquals(item, offHand);
				bool sheathedWeapon = !drawn && (item.Kind == AllianceData.ItemKind.Weapon || item.Kind == AllianceData.ItemKind.Ammo);
				if (sheathedWeapon && sheathedCount >= maxSheathed) continue;
				if (item.HasLowerHolsterPriority && !drawn)
				{
					lowerHolsterPriority.Add(item);
					continue;
				}
				AttachEquippedItem(fake, item, skin, monster, color1, color2, drawn, usedHolsters, cultureId);
				if (sheathedWeapon) sheathedCount++;
			}
			// Attach the lower-priority items last, until the sheathed limit is reached.
			foreach (AllianceData.ItemDefinition item in lowerHolsterPriority)
			{
				if (sheathedCount >= maxSheathed) break;
				AttachEquippedItem(fake, item, skin, monster, color1, color2, false, usedHolsters, cultureId);
				sheathedCount++;
			}
			// The mount (+harness) becomes the fake's root, with the rider seated on it.
			SetupMount(fake, mountItem, harnessItem, color1, color2);
		}

		internal static void AttachEquippedItem(FakeAgent fake, AllianceData.ItemDefinition item, AllianceData.SkinDefinition skin, AllianceData.MonsterDefinition monster, uint color1, uint color2, bool drawn, HashSet<string> usedHolsters, string cultureId)
		{
			if (item.IsCrafted) AttachCraftedWeapon(fake, item, skin.Skeleton, monster, color1, color2, drawn, usedHolsters);
			else if (item.Kind == AllianceData.ItemKind.Weapon || item.Kind == AllianceData.ItemKind.Ammo) AttachWeapon(fake, item, skin.Skeleton, monster, color1, color2, drawn, usedHolsters, cultureId);
			else AddMeshToSkeleton(fake, fake._body, item.MeshName, color1, color2, 1, item, cultureId);
		}

		internal static void AddBodyMeshes(FakeAgent fake, AllianceData.SkinDefinition skin, SkinMask mask)
		{
			uint noTint = uint.MaxValue;
			if (mask.HasAnyFlag(SkinMask.HeadVisible)) AddMeshToSkeleton(fake, fake._body, skin.Head, noTint, noTint);
			if (mask.HasAnyFlag(SkinMask.BodyVisible))
			{
				AddMeshToSkeleton(fake, fake._body, skin.Body, noTint, noTint, 3);
				AddMeshToSkeleton(fake, fake._body, skin.BodyShoulders, noTint, noTint, 3);
			}
			if (mask.HasAnyFlag(SkinMask.UnderwearVisible)) AddMeshToSkeleton(fake, fake._body, skin.UnderwearBottom, noTint, noTint, 5);
			if (mask.HasAnyFlag(SkinMask.HandsVisible)) AddMeshToSkeleton(fake, fake._body, skin.Hands, noTint, noTint, 1);
			if (mask.HasAnyFlag(SkinMask.LegsVisible)) AddMeshToSkeleton(fake, fake._body, skin.Legs, noTint, noTint, 3);
		}

		internal static void AttachWeapon(FakeAgent fake, AllianceData.ItemDefinition item, string skeletonName, AllianceData.MonsterDefinition monster, uint color1, uint color2, bool drawn, HashSet<string> usedHolsters, string cultureId)
		{
			AllianceData.HolsterDefinition holster = FakeAgentHelper.ResolveHolster(item, usedHolsters);
			if (holster != null) usedHolsters.Add(holster.Id);
			bool isAmmo = item.Kind == AllianceData.ItemKind.Ammo;

			if (!drawn && holster != null)
			{
				string sheathMesh = FakeAgentHelper.SheathedMeshOf(item);
				string mesh = isAmmo ? sheathMesh : FakeAgentHelper.FirstNonEmpty(sheathMesh, item.MeshName);
				AttachSheathed(fake, mesh, holster, item, monster, skeletonName, color1, color2, cultureId);
				return;
			}
			if (isAmmo) return;
			if (drawn && holster != null && holster.ShowHolsterWhenDrawn && !string.IsNullOrEmpty(item.HolsterMesh))
			{
				AttachSheathed(fake, item.HolsterMesh, holster, item, monster, skeletonName, color1, color2, cultureId);
			}
			AttachHandHeldWeapon(fake, item, skeletonName, monster, color1, color2, cultureId);
		}

		internal static void AttachSheathed(FakeAgent fake, string meshName, AllianceData.HolsterDefinition holster, AllianceData.ItemDefinition item, AllianceData.MonsterDefinition monster, string skeletonName, uint color1, uint color2, string cultureId)
		{
			MetaMesh mesh = GetMesh(fake, item, meshName, color1, color2, cultureId);
			if (mesh == null) return;
			AttachOnRootFrame(fake, mesh, holster, monster, skeletonName, item.HolsterPositionShift);
		}

		private static readonly Dictionary<string, MatrixFrame> _holsterFrameCache = new Dictionary<string, MatrixFrame>(StringComparer.OrdinalIgnoreCase);
		private static readonly HashSet<string> _holsterLookupWarned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		internal static void AttachOnRootFrame(FakeAgent fake, MetaMesh mesh, AllianceData.HolsterDefinition holster, AllianceData.MonsterDefinition monster, string skeletonName, Vec3 shift)
		{
			try
			{
				if (!_holsterFrameCache.TryGetValue(holster.Id, out MatrixFrame holsterFrame))
				{
					int index = MBItem.GetItemHolsterIndex(holster.Id);
					if (index >= 0)
					{
						holsterFrame = MBItem.GetHolsterFrameByIndex(index);
						_holsterFrameCache[holster.Id] = holsterFrame;
						Log($"[FakeAgent] holster '{holster.Id}' (index {index}) resolved: origin {holsterFrame.origin}, rotation f {holsterFrame.rotation.f}, s {holsterFrame.rotation.s}, u {holsterFrame.rotation.u}.", LogLevel.Debug);
					}
					else
					{
						if (_holsterLookupWarned.Add(holster.Id))
							Log($"[FakeAgent] native holster registry has no entry for '{holster.Id}' (index -1) - falling back to identity placement.", LogLevel.Warning);
						holsterFrame = MatrixFrame.Identity;
					}
				}
				MatrixFrame finalFrame = holsterFrame;
				finalFrame.origin += holsterFrame.rotation.TransformToParent(shift);
				finalFrame = FakeAgentHelper.UnscaleFrame(finalFrame, fake._bodyScale);
				finalFrame = FakeAgentHelper.HolsterRigCorrection(holster).TransformToParent(finalFrame);
				string holsterBone = AllianceData.Instance.GetHolsterBone(holster.Id);
				string monsterBone = FakeAgentHelper.HolsterBoneOnMonster(monster, holsterBone);
				sbyte bone = 0;
				if (!string.IsNullOrEmpty(monsterBone))
				{
					sbyte resolved = Skeleton.GetBoneIndexFromName(skeletonName, monsterBone);
					if (resolved >= 0) bone = resolved;
				}
				mesh.Frame = finalFrame;
				fake._body.Skeleton.AddComponentToBone(bone, mesh);
			}
			catch (Exception ex)
			{
				Log($"{fake}: holster '{holster.Id}' placement failed ({ex.Message}).", LogLevel.Error);
			}
		}

		internal static void AttachHandHeldWeapon(FakeAgent fake, AllianceData.ItemDefinition item, string skeletonName, AllianceData.MonsterDefinition monster, uint color1, uint color2, string cultureId)
		{
			bool offHand = item.IsOffHand;
			sbyte bone = offHand
				? FakeAgentHelper.ResolveBone(skeletonName,
					item.NativeFlags.HasFlag(ItemFlags.ForceAttachOffHandSecondaryItemBone) ? monster?.OffHandItemSecondaryBone : null,
					monster?.OffHandItemBone)
				: FakeAgentHelper.ResolveBone(skeletonName, monster?.MainHandItemBone);
			if (bone < 0)
			{
				Log($"{fake}: no item bone for weapon '{item.MeshName}' - skipped.", LogLevel.Error);
				return;
			}
			MetaMesh mesh = GetMesh(fake, item, item.MeshName, color1, color2, cultureId);
			if (mesh == null) return;
			// The authored Weapon frame orients the grip in the hand.
			mesh.Frame = FakeAgentHelper.UnscaleFrame(FakeAgentHelper.WeaponFrameOf(item), fake._bodyScale);
			fake._body.Skeleton.AddComponentToBone(bone, mesh);
		}

#if !SERVER
		private static readonly Dictionary<WeaponDesign, TaleWorlds.MountAndBlade.View.CraftedDataView> _craftedViews = new Dictionary<WeaponDesign, TaleWorlds.MountAndBlade.View.CraftedDataView>();

		public static void ClearCraftedWeaponCache() => _craftedViews.Clear();

		internal static void AttachCraftedWeapon(FakeAgent fake, AllianceData.ItemDefinition item, string skeletonName, AllianceData.MonsterDefinition monster, uint color1, uint color2, bool drawn, HashSet<string> usedHolsters)
		{
			try
			{
				ItemObject itemObject = MBObjectManager.Instance?.GetObject<ItemObject>(item.Id);				
				WeaponDesign design = itemObject?.WeaponDesign;
				if (design == null)
				{
					Log($"{fake}: crafted weapon '{item.Id}' has no design data - skipped.", LogLevel.Debug);
					return;
				}
				if (!_craftedViews.TryGetValue(design, out TaleWorlds.MountAndBlade.View.CraftedDataView view))
				{
					_craftedViews[design] = view = new TaleWorlds.MountAndBlade.View.CraftedDataView(design);
				}

				AllianceData.HolsterDefinition holster = null;
				foreach (string holsterId in itemObject.ItemHolsters ?? new string[0])
				{
					AllianceData.HolsterDefinition candidate = AllianceData.Instance.GetHolster(holsterId);
					if (candidate != null && !usedHolsters.Contains(candidate.Id))
					{
						holster = candidate;
						break;
					}
				}
				if (holster != null) usedHolsters.Add(holster.Id);

				// Native colors only items flagged use_team_color (AgentVisuals.AddSkinArmorWeaponMultiMeshesToEntity).
				bool teamColored = itemObject.IsUsingTeamColor;
				MetaMesh weaponMesh = view.WeaponMesh?.CreateCopy();
				weaponMesh?.SetLodBias(1);
				MetaMesh sheathMesh = (view.HolsterMeshWithWeapon ?? view.HolsterMesh)?.CreateCopy();
				sheathMesh?.SetLodBias(1);
				if (teamColored)
				{
					FakeAgentHelper.ApplyTeamColor(weaponMesh, color1, color2);
					FakeAgentHelper.ApplyTeamColor(sheathMesh, color1, color2);
				}

				if (!drawn && holster != null)
				{
					MetaMesh sheath = sheathMesh ?? weaponMesh;
					if (sheath != null)
					{
						AttachOnRootFrame(fake, sheath, holster, monster, skeletonName, itemObject.HolsterPositionShift);
						return;
					}
				}
				if (drawn && holster != null && holster.ShowHolsterWhenDrawn && view.HolsterMesh != null)
				{
					MetaMesh holsterMesh = view.HolsterMesh.CreateCopy();
					if (teamColored) FakeAgentHelper.ApplyTeamColor(holsterMesh, color1, color2);
					AttachOnRootFrame(fake, holsterMesh, holster, monster, skeletonName, itemObject.HolsterPositionShift);
				}
				sbyte bone = FakeAgentHelper.ResolveBone(skeletonName, monster?.MainHandItemBone);
				if (weaponMesh == null || bone < 0)
				{
					Log($"{fake}: crafted weapon '{item.Id}' cannot be wielded - skipped.", LogLevel.Warning);
					return;
				}
				// Crafted meshes are authored at race scale - they must not inherit the body's entity scale.
				weaponMesh.Frame = FakeAgentHelper.UnscaleFrame(weaponMesh.Frame, fake._bodyScale);
				fake._body.Skeleton.AddComponentToBone(bone, weaponMesh);
			}
			catch (Exception ex)
			{
				Log($"{fake}: crafted weapon '{item.Id}' composition failed ({ex.Message}).", LogLevel.Error);
			}
			}

#else
		internal static void AttachCraftedWeapon(FakeAgent fake, AllianceData.ItemDefinition item, string skeletonName, AllianceData.MonsterDefinition monster, uint color1, uint color2, bool drawn, HashSet<string> usedHolsters)
		{
		}
#endif

		/// <summary>Creates the mount from the roster's Horse (+HorseHarness); the mount becomes the fake's root.</summary>
		internal static void SetupMount(FakeAgent fake, AllianceData.ItemDefinition mountItem, AllianceData.ItemDefinition harnessItem, uint color1, uint color2)
		{
			if (mountItem == null) return;

			AllianceData.MonsterDefinition mountMonster = AllianceData.Instance.GetMonster(mountItem.MountMonsterId);
			if (mountMonster == null)
			{
				Log($"{fake}: mount monster '{mountItem.MountMonsterId}' not found in monsters.xml - mount skipped.", LogLevel.Error);
				return;
			}
			string mountSkeletonName = AllianceData.Instance.GetSkeletonForActionSet(mountMonster.ActionSetId);
			if (string.IsNullOrEmpty(mountSkeletonName))
			{
				Log($"{fake}: no skeleton for mount action set '{mountMonster.ActionSetId}' (action_sets.xml) - mount skipped.", LogLevel.Error);
				return;
			}

			fake._mountEntity = GameEntity.CreateEmpty(fake._body.Scene, false);
			fake._mountEntity.Name = "MountEntity";
			try
			{
				fake._mountEntity.CreateSimpleSkeleton(mountSkeletonName);
			}
			catch (Exception ex)
			{
				Log($"{fake}: mount skeleton '{mountSkeletonName}' creation failed ({ex.Message}) - mount skipped.", LogLevel.Error);
				fake._mountEntity.Remove(0);
				fake._mountEntity = null;
				return;
			}

			// Native mount item: MountVisualCreator.AddMountMeshToEntity adds full meshes/reins.
			ItemObject nativeMount = MBObjectManager.Instance?.GetObject<ItemObject>(mountItem.Id);
			if (nativeMount != null)
			{
				ItemObject nativeHarness = harnessItem != null ? MBObjectManager.Instance?.GetObject<ItemObject>(harnessItem.Id) : null;
#if !SERVER
				string mountCreationKeyStr = TaleWorlds.Core.MountCreationKey.GetRandomMountKeyString(nativeMount, TaleWorlds.Library.Common.GetDJB2(fake.Name));
				TaleWorlds.MountAndBlade.View.MountVisualCreator.AddMountMeshToEntity(fake._mountEntity, nativeMount, nativeHarness, mountCreationKeyStr);
#endif
			}
			else
			{
				// Mount item unavailable - add the meshes manually (no full meshes/reins like native).
				AddMeshToSkeleton(fake, fake._mountEntity, mountItem.MeshName, uint.MaxValue, uint.MaxValue);
				if (harnessItem != null) AddMeshToSkeleton(fake, fake._mountEntity, harnessItem.MeshName, uint.MaxValue, uint.MaxValue);
				if (mountItem.AdditionalMeshes != null)
				{
					bool harnessCovers = harnessItem != null
						&& !string.IsNullOrEmpty(harnessItem.ManeCoverType)
						&& !harnessItem.ManeCoverType.Equals("none", StringComparison.OrdinalIgnoreCase);
					foreach (KeyValuePair<string, bool> additional in mountItem.AdditionalMeshes)
					{
						if (string.IsNullOrEmpty(additional.Key)) continue;
						if (harnessCovers && additional.Value) continue;
						AddMeshToSkeleton(fake, fake._mountEntity, additional.Key, uint.MaxValue, uint.MaxValue);
					}
				}
			}

			GetOrCreateRoot(fake._body.Scene).AddChild(fake._mountEntity);
			MatrixFrame mountSpawnFrame = fake._mountFrame ?? fake._frame;
			fake._mountEntity.SetGlobalFrame(mountSpawnFrame);
			fake._mountedClips = FakeAgentHelper.ResolveMountedClips(mountMonster.ActionSetId, fake._bodyActionSetId, mountMonster.MonsterUsage);
			fake.PlayMountClip(fake._mountedClips.Value.Mount.Idle, loop: true);
			if (fake._mountFrame.HasValue)
			{
				// Preview convention: the mount stands at its own slot, the rider stays on foot.
				return;
			}
			fake._seatedOnMount = SeatRiderOnMount(fake, mountSkeletonName, mountMonster.RiderSitBone);
		}

		internal static bool SeatRiderOnMount(FakeAgent fake, string mountSkeletonName, string riderSitBone)
		{
			if (string.IsNullOrEmpty(mountSkeletonName) || string.IsNullOrEmpty(riderSitBone))
			{
				Log($"{fake}: mount has no rider_sit_bone - rider not seated.", LogLevel.Warning);
				return false;
			}
			MatrixFrame riderLocal = MatrixFrame.Identity;
			if (!_seatByMountSkeleton.TryGetValue(mountSkeletonName, out MatrixFrame sitFrame))
			{
				sbyte sitBone = Skeleton.GetBoneIndexFromName(mountSkeletonName, riderSitBone);
				if (sitBone < 0)
				{
					Log($"{fake}: sit bone '{riderSitBone}' not found on skeleton '{mountSkeletonName}' - rider not seated.", LogLevel.Warning);
					return false;
				}
				// Tick animations so the skeleton has a meaningful pose before reading the bone frame.
				fake._mountEntity.Skeleton?.TickAnimations(0f, fake._frame, false);
				sitFrame = fake._mountEntity.GetBoneEntitialFrameWithIndex(sitBone);
				_seatByMountSkeleton[mountSkeletonName] = sitFrame;
			}
			riderLocal.origin = sitFrame.origin;
			riderLocal = FakeAgentHelper.ScaleFrame(riderLocal, fake._bodyScale);
			try
			{
				GetOrCreateRoot(fake._body.Scene).RemoveChild(fake._body, false, false, true, 0);
				fake._mountEntity.AddChild(fake._body);
				fake._body.SetLocalFrame(ref riderLocal, true);
				return true;
			}
			catch (Exception ex)
			{
				Log($"{fake}: rider re-parenting onto the mount failed ({ex.Message}).", LogLevel.Error);
				return false;
			}
		}

		/// <summary>Drawn banner in the off hand, textured with the culture's sigils/colors.</summary>
		internal static void AttachBanner(FakeAgent fake, AllianceData.ItemDefinition item, string skeletonName, AllianceData.MonsterDefinition monster, uint color1, uint color2, string cultureId)
		{
			sbyte bone = FakeAgentHelper.ResolveBone(skeletonName, monster?.OffHandItemBone, monster?.MainHandItemBone);
			if (bone < 0)
			{
				Log($"{fake}: no hand bone for banner '{item.MeshName}' - skipped.", LogLevel.Warning);
				return;
			}
			MetaMesh mesh = GetMesh(fake, item, item.MeshName, color1, color2, cultureId);
			if (mesh == null) return;
			mesh.Frame = FakeAgentHelper.UnscaleFrame(FakeAgentHelper.WeaponFrameOf(item), fake._bodyScale);
			fake._body.Skeleton.AddComponentToBone(bone, mesh);
#if !SERVER
			ApplyCultureBannerTexture(fake, mesh, cultureId, color1, color2);
#endif
		}

#if !SERVER
		internal static void ApplyCultureBannerTexture(FakeAgent fake, MetaMesh mesh, string cultureId, uint color1, uint color2)
		{
			Banner banner = BannerToCultureHelper.GetBannerFromCulture(fake._cultureId, color1, color2);
			if (banner == null)
			{
				Log($"{fake}: no banner design for culture '{cultureId}' - banner stays untextured.", LogLevel.Warning);
				return;
			}
			TaleWorlds.MountAndBlade.View.BannerVisual visual = new TaleWorlds.MountAndBlade.View.BannerVisual(banner);
			BannerDebugInfo debugInfo = TaleWorlds.MountAndBlade.View.Tableaus.Thumbnails.BannerDebugInfo.CreateManual("FakeAgent");
			visual.GetTableauTextureLarge(in debugInfo, delegate (Texture texture)
			{
				// Render-thread callback - keep exception-free; the texture applies to the whole mesh, shaders gate it.
				try
				{
					for (int i = 0; i < mesh.MeshCount; i++)
					{
						Mesh subMesh = mesh.GetMeshAtIndex(i);
						if (subMesh == null) continue;
						Material material = subMesh.GetMaterial().CreateCopy();
						material.SetTexture(Material.MBTextureType.DiffuseMap2, texture);
						ulong blendingFlag = (ulong)material.GetShader().GetMaterialShaderFlagMask("use_tableau_blending");
						material.SetShaderFlags(material.GetShaderFlags() | blendingFlag);
						subMesh.SetMaterial(material);
					}
				}
				catch (Exception ex)
				{
					Log($"{fake}: applying the banner texture of culture '{cultureId}' failed ({ex.Message}).", LogLevel.Warning);
				}
			});
		}
#endif

		internal static void AddMeshToSkeleton(FakeAgent fake, GameEntity entity, string meshName, uint color1, uint color2, int lodBias = 0, AllianceData.ItemDefinition item = null, string cultureId = null)
		{
			if (string.IsNullOrEmpty(meshName)) return;
			MetaMesh mesh = GetMesh(fake, item, meshName, color1, color2, cultureId);
			if (mesh == null) return;
			try
			{
				int bias = fake._lodBiasOverride >= 0 ? fake._lodBiasOverride : lodBias;
				if (bias != 0) mesh.SetLodBias(bias);
				entity.AddMultiMeshToSkeleton(mesh);
			}
			catch (Exception ex)
			{
				Log($"{fake}: mesh '{meshName}' binding failed ({ex.Message}).", LogLevel.Error);
			}
		}
		/// <summary>Tableau items get the banner motif, use_team_color items the culture colors.</summary>
		internal static MetaMesh PaintMesh(FakeAgent fake, AllianceData.ItemDefinition item, MetaMesh mesh, uint color1, uint color2, string cultureId)
		{
#if !SERVER
			if (item != null && item.UsingTableau)
			{
				ApplyCultureBannerTexture(fake, mesh, cultureId, color1, color2);
				return mesh;
			}

#endif
			if (item != null && item.NativeFlags.HasFlag(ItemFlags.UseTeamColor))
			{
				FakeAgentHelper.ApplyTeamColor(mesh, color1, color2);
			}
			return mesh;
		}

		internal static MetaMesh GetMesh(FakeAgent fake, AllianceData.ItemDefinition item, string meshName, uint color1, uint color2, string cultureId)
		{
			MetaMesh mesh;
			try
			{
				mesh = MetaMesh.GetCopy(meshName, true, false);
			}
			catch (Exception ex)
			{
				Log($"{fake}: mesh '{meshName}' unavailable ({ex.Message}).", LogLevel.Error);
				return null;
			}
			if (mesh == null) return null;
			try
			{
				return PaintMesh(fake, item, mesh, color1, color2, cultureId);
			}
			catch (Exception ex)
			{
				Log($"{fake}: painting mesh '{meshName}' failed ({ex.Message}) - kept unpainted.", LogLevel.Warning);
				return mesh;
			}
		}
	}
}
