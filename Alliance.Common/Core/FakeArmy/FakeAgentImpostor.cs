using System;
using System.Collections.Generic;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using Alliance.Common.Core.Utils;

using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>
	/// Per-fake Lod2 impostor runtime: quad material + geometry, texture application,
	/// heading-locked view / walk-pose animation, and impostor batch membership.
	/// All methods take the owning FakeAgent (its state fields are internal).
	/// </summary>
	internal static class FakeAgentImpostor
	{
		/// <summary>When true, static impostors merge into one mesh per texture key
		/// (FakeImpostorBatch, client only): one draw call per texture instead of per impostor
		/// (draw-call submission was the crowd bottleneck). Set to false to fall back to
		/// individual quads.</summary>
		private const bool ImpostorBatching = true;
		private static bool _batchJoinDiagnosticLogged;

		/// <summary>Drops the fake from the impostor cache's waiter list (Lod2 only, no-op otherwise).</summary>
		internal static void UnregisterImpostor(FakeAgent fake)
		{
#if !SERVER
			if (fake._tier == FakeAgent.FakeAgentTier.Lod2Impostor) FakeImpostorCache.Unregister(fake);
#endif
		}

		/// <summary>Called by the impostor batcher when it lost this fake's batch (rebuild
		/// failure, clear): fall back to the individual quad.</summary>
		internal static void OnBatchLost(FakeAgent fake)
		{
			fake._batched = false;
			fake._hiddenByBatch = false;
			if (fake._tier == FakeAgent.FakeAgentTier.Lod2Impostor && fake._impostorTextured && fake._visible)
				fake._body?.SetVisibilityExcludeParents(true);
		}

		private static int _movingJoinWarnings;
		private static int _hideMovingWarnings;

		/// <summary>Called by the batcher once a rebuilt mesh actually contains this fake's
		/// quad (joins are budgeted - hiding earlier made newly batched impostors disappear).</summary>
		internal static void OnBatchDisplayed(FakeAgent fake)
		{
			if (!fake._batched) return;
			// A moving fake must never be hidden by the batch: its own quad is the only thing
			// rendering it (batch quads are frozen at a static origin).
			if (fake._moveDestination.HasValue)
			{
				if (++_hideMovingWarnings <= 10)
					Log($"[FakeAgent] '{fake.Name}' batch display asked to hide a MOVING fake - keeping the own quad visible.", LogLevel.Warning);
				return;
			}
			// Already hidden (previous publish) or logically invisible: skip the native call.
			if (fake._hiddenByBatch || !fake._visible) return;
			fake._hiddenByBatch = true;
			fake._body?.SetVisibilityExcludeParents(false);
		}

		/// <summary>Joins this impostor into its texture key's batch (static impostors only -
		/// moving fakes stay individual and rejoin on arrival). The own quad stays visible
		/// until a rebuilt mesh actually contains it (OnBatchDisplayed).</summary>
		internal static void TryBatchJoin(FakeAgent fake)
		{
			if (!ImpostorBatching || fake._batched || !fake._allowBatching) return;
			// Moving fakes stay individual: the merged batch stores a static origin, and a
			// moving member would be frozen in place (and could not animate its walk pose).
			if (fake._moveDestination.HasValue) return;
			if (fake._tier != FakeAgent.FakeAgentTier.Lod2Impostor || !fake._impostorTextured) return;
			if (fake.ImpostorTextureKey == null) return;
#if !SERVER
			Texture texture = FakeImpostorCache.GetCached(fake.ImpostorTextureKey);
			bool joined = false;
			string refusal = null;
			if (texture == null) refusal = "texture not cached (key rejected by the cap?)";
			else if (!fake._visible) refusal = "fake is hidden";
			else
			{
				if (fake._body == null || !fake._body.WeakEntity.IsValid) refusal = "impostor quad entity is gone";
				else
				{
					MatrixFrame frame = fake._body.GetGlobalFrame();
					// The impostor body is camera-facing (pivot), the batch needs the fake's
					// heading for its per-member view selection: re-inject it.
					frame.rotation = fake._frame.rotation * fake.FrameScale;
					joined = FakeImpostorBatch.TryJoin(fake, fake.ImpostorTextureKey, texture, frame, fake._impostorQuadWidth, fake._impostorQuadHeight);
					refusal = joined ? null : "TryJoin refused";
				}
			}
			if (joined) fake._batched = true;
			// Unreachable (the mover guard above); logged if a path ever reaches it.
			if (joined && fake._moveDestination.HasValue && (++_movingJoinWarnings <= 10))
				Log($"[FakeAgent] '{fake.Name}' JOINED ITS BATCH WHILE MOVING (destination set) - investigate the join path.", LogLevel.Warning);
			// One-shot diagnostic on the first join attempt: a silently-refused join looks
			// exactly like "batching does nothing" from the outside.
			if (!_batchJoinDiagnosticLogged)
			{
				_batchJoinDiagnosticLogged = true;
				Log($"[FakeAgent] first batch join attempt for '{fake.ImpostorTextureKey}': {(joined ? "JOINED" : $"REFUSED ({refusal})")}.", LogLevel.Warning);
			}
#endif
		}

		/// <summary>Leaves the batch (move, hide, despawn) and shows the own quad again.</summary>
		internal static void LeaveBatch(FakeAgent fake)
		{
			if (!fake._batched) return;
			fake._batched = false;
			fake._hiddenByBatch = false;
#if !SERVER
			FakeImpostorBatch.Leave(fake);
#endif
			if (fake._tier == FakeAgent.FakeAgentTier.Lod2Impostor && fake._impostorTextured && fake._visible)
				fake._body?.SetVisibilityExcludeParents(true);
		}

#if !SERVER
		// Impostor quad sizes in world units (authored at the tableau's 1:2 aspect): one standing
		// human, one mounted (horse + rider). Scaled per key to the captured frame height.
		// Internal: FakeImpostorFiles.GetFrameHeight uses them as its pre-capture fallback, so
		// the quad size and the fallback framing can never drift apart.
		internal const float ImpostorWidth = 1f;
		internal const float ImpostorHeight = 1.95f;
		internal const float ImpostorMountedWidth = 1.4f;
		internal const float ImpostorMountedHeight = 2.8f;

		/// <summary>Builds the impostor quad material (a transparency-configured default copy).
		/// textureScalers enables the pbr texture-scaler branch for the INDIVIDUAL impostors
		/// (tile selection via mesh args); the batch bakes absolute per-member UVs and must NOT
		/// use it (unset args would collapse its UVs).</summary>
		internal static Material CreateImpostorMaterial(bool textureScalers)
		{
			Material material = Material.GetDefaultMaterial().CreateCopy();
			material.SetShader(Shader.GetFromResource("pbr_metallic"));
			material.SetShaderFlags(4718736);
			if (textureScalers)
				material.AddMaterialShaderFlag("use_texture_scalers", true);
			material.SetTexture(Material.MBTextureType.BumpMap, Texture.GetFromResource("default_normal"));
			material.SetTexture(Material.MBTextureType.SpecularMap, Texture.GetFromResource("default_specular"));
			material.SetAlphaTestValue(.1960784f);
			material.IsDynamicShadowReceiver = true;
			material.Flags &= ~MaterialFlags.TwoSided;
			return material;
		}

		// Per-key SHARED material: tile selection lives in the per-mesh vector args.
		private static readonly Dictionary<string, Material> _impostorMaterialByKey = new Dictionary<string, Material>(StringComparer.Ordinal);

		private static Material GetImpostorMaterialForKey(string key)
		{
			if (!_impostorMaterialByKey.TryGetValue(key, out Material material) || material == null)
			{
				material = CreateImpostorMaterial(textureScalers: true);
				_impostorMaterialByKey[key] = material;
			}
			return material;
		}

		/// <summary>Drops the per-key impostor materials (their textures die at scene
		/// transitions - see FakeImpostorCache.OnMissionEnded).</summary>
		internal static void ClearImpostorMaterialCache()
		{
			_impostorMaterialByKey.Clear();
		}

		/// <summary>Visibility mask for a rendered impostor slot: <c>Final</c> alone (0x1)
		/// excludes the shadow-pass bits, so the shadow map would never receive the quads.
		/// <c>DefaultStatic</c> (Final | ShadowStatic | ShadowDynamic) matches how normal static
		/// level meshes are published.</summary>
		internal static readonly VisibilityMaskFlags ImpostorShadowVisibilityMask = VisibilityMaskFlags.DefaultStatic;
		// Lod2: a heading-locked textured quad standing in for the whole agent (rider + mount) -
		// the tier for distant agents and very large crowds. The texture is generated once per
		// character by FakeImpostorCache; until it arrives the quad stays invisible, and past
		// the cache cap a cached texture is reused rather than showing nothing.
		internal static void GenerateVisualsForLod2(FakeAgent fake, AllianceData.CharacterDefinition character, int equipmentSeed, bool swapColors)
		{
			bool mounted = IsMountedRoster(fake, character, equipmentSeed);
			string key = FakeImpostorCache.KeyOf(character, fake._cultureId, swapColors, mounted);
			fake.ImpostorTextureKey = key;
			// Register the walk clip duration even for disk-served atlases: moving impostors
			// play the captured poses at the clip's real cadence.
			FakeImpostorCache.SetWalkCycleSeconds(key, FakeAgentHelper.GetCaptureWalkCycleSeconds(fake));
			fake._walkCycleSecondsCached = FakeImpostorCache.GetWalkCycleSeconds(key);
			// Per-fake walk offset: keeps a crowd out of lockstep; deterministic per fake so it
			// survives LOD switches.
			fake._walkFrameOffsetCached = Math.Abs(fake.Name.GetHashCode()) % FakeImpostorCache.WalkFrameCount;
			// Parked-body reuse: re-show the fake's own single-mesh quad (built for this exact
			// key) instead of a full rebuild per demotion (~1 ms).
			if (fake._parkedImpostorBody != null && fake._parkedImpostorBody.WeakEntity.IsValid)
			{
				// Migration: pre-args bodies carried one MetaMesh per pose - recreate.
				if (fake._parkedImpostorBody.MultiMeshComponentCount > 1)
				{
					fake._parkedImpostorBody.Remove(0);
					fake._parkedImpostorBody = null;
				}
			}
			if (fake._parkedImpostorBody != null && fake._parkedImpostorBody.WeakEntity.IsValid)
			{
				fake._body = fake._parkedImpostorBody;
				fake._parkedImpostorBody = null;
				Texture cachedNow = FakeImpostorCache.GetCached(key);
				if (cachedNow != null)
				{
					OnImpostorTextureReady(fake, cachedNow);
					return;
				}
				// Texture gone (session cache reset): fall through to the fresh creation path.
				fake._body.Remove(0);
				fake._body = null;
			}
			fake._impostorBaseWidth = mounted ? ImpostorMountedWidth : ImpostorWidth;
			fake._impostorBaseHeight = mounted ? ImpostorMountedHeight : ImpostorHeight;
			fake._impostorQuadWidth = fake._impostorBaseWidth;
			fake._impostorQuadHeight = fake._impostorBaseHeight;
			fake._impostorMaterial = null;
			fake._body = GameEntity.CreateEmpty(fake._scene, true, false, false);
			FakeAgentVisuals.GetOrCreateRoot(fake._scene).AddChild(fake._body);
			fake._body.Name = "FakeAgentImpostor";
			fake._body.SetGlobalFrame(FakeAgentHelper.ScaleFrame(fake._frame, fake.FrameScale));
			try
			{
				// One mesh for every view and pose: the tile selection is a per-mesh arg on the
				// shared material; the atlas is bound to DiffuseMap by OnImpostorTextureReady.
				Material material = GetImpostorMaterialForKey(key);
				MetaMesh metaMesh = MetaMesh.CreateMetaMesh("FakeAgentImpostor_" + character.Id);
				fake._impostorMaterial = material;
				metaMesh.AddMesh(BuildImpostorQuad(material, fake._impostorBaseWidth, fake._impostorBaseHeight, 0, 0f, FakeImpostorCache.IdleFrame));
				fake._body.AddMultiMesh(metaMesh);
				// Impostors must be published with the shadow-pass visibility bits: Final alone
				// (0x1) excludes ShadowStatic/ShadowDynamic, so the shadow map never receives them.
				metaMesh.SetVisibilityMask(ImpostorShadowVisibilityMask);
			}
			catch (Exception ex)
			{
				Log($"{fake}: impostor quad creation failed ({ex.Message}).", LogLevel.Error);
				fake._body.Remove(0);
				fake._body = null;
				// The textured default (true) would let a later TryBatchJoin place an
				// identity-frame quad at the world origin - keep the quad unbatchable.
				fake._impostorTextured = false;
				return;
			}

			// Hidden until the impostor texture is applied (see OnImpostorTextureReady).
			fake._impostorTextured = false;
			fake._body.SetVisibilityExcludeParents(false);

			Texture cached = FakeImpostorCache.GetCached(key);
			if (cached != null)
			{
				OnImpostorTextureReady(fake, cached);
				return;
			}
			// Registers this fake as a texture waiter and queues the generation (no-op when the
			// key is already queued - the texture is then pushed to every waiter).
			if (FakeImpostorCache.Enqueue(fake, character, fake._cultureId, swapColors, equipmentSeed, mounted)) return;
			// Texture cap reached - reuse a cached impostor texture rather than showing nothing.
			Texture fallback = FakeImpostorCache.GetAnyCached();
			if (fallback != null) OnImpostorTextureReady(fake, fallback);
			else Log($"{fake}: no impostor texture available yet for '{key}' (cap reached) - staying invisible until one is cached.", LogLevel.Warning);
		}

		/// <summary>True when the character's selected roster carries a mount: the impostor quad
		/// and the impostor texture framing must fit horse + rider.</summary>
		internal static bool IsMountedRoster(FakeAgent fake, AllianceData.CharacterDefinition character, int equipmentSeed)
		{
			try
			{
				if (character.SelectResolvedRoster(equipmentSeed).TryGetValue((int)EquipmentIndex.ArmorItemEndSlot, out AllianceData.ItemDefinition mountItem))
				{
					return mountItem != null && mountItem.Kind == AllianceData.ItemKind.Mount;
				}
			}
			catch (Exception ex)
			{
				Log($"{fake}: mount roster check failed ({ex.Message}).", LogLevel.Debug);
			}
			return false;
		}

		/// <summary>Vertex normal for an impostor quad of the given yaw: a 50/50 blend of the
		/// quad's face direction and world-up (unit length, tilted 60° above the horizon).
		/// The face half gives the quad a sun response agreeing with the tile's baked shading
		/// (bright on the side facing the in-game sun); the world-up half halves the brightness
		/// swing across crowd headings and keeps the sky contribution in the hemisphere ambient.</summary>
		internal static Vec3 GetQuadNormal(float yaw)
		{
			float horizontal = .5f;
			float vertical = (float)Math.Sqrt(1f - horizontal * horizontal);
			return new Vec3(-(float)Math.Sin(yaw) * horizontal, (float)Math.Cos(yaw) * horizontal, vertical);
		}

		/// <summary>Heading-locked standing quad: corners span X and Z (y = 0) so the plane faces
		/// +Y at yaw 0, matching the fake's heading. Mounted characters need a wider/taller quad
		/// (horse + rider). The UVs come from the impostor atlas view (front/right/back/left), so
		/// one texture shows the side the viewer actually sees instead of a single front pose.
		/// <paramref name="viewYaw"/> rotates the quad around Z in local space (-view*90 deg), so
		/// the geometry snaps to the captured side while keeping the fake's heading.</summary>
		private static Mesh BuildImpostorQuad(Material material, float width, float height, int view, float viewYaw, int frame)
		{
			FakeImpostorCache.GetTileUv(view, frame, out float uMin, out float uMax, out float vMin, out float vMax);
			MeshBuilder builder = new MeshBuilder();
			// Corners span X and Z (y = 0) so the quad faces +Y at yaw 0, matching the fake
			// heading convention. v=1 at the top: render targets sample bottom-up (the
			// top-at-v0 layout displayed agents upside down). U runs from the +X corner to
			// the -X corner: a viewer facing the quad has +X on their LEFT, so u=0 sits
			// there (else the texture reads mirrored).
			float cos = (float)Math.Cos(viewYaw);
			float sin = (float)Math.Sin(viewYaw);
			// Lighting: the vertex normal is a 50/50 blend of the quad's face direction and world-up
			Vec3 normal = GetQuadNormal(viewYaw);
			Vec3 halfRight = new Vec3(cos * width / 2f, sin * width / 2f, 0f);
			int c0 = builder.AddFaceCorner(new Vec3(-halfRight.x, -halfRight.y, height), normal, new Vec2(uMax, vMax), 0xFFFFFFFF);
			int c1 = builder.AddFaceCorner(new Vec3(halfRight.x, halfRight.y, height), normal, new Vec2(uMin, vMax), 0xFFFFFFFF);
			int c2 = builder.AddFaceCorner(new Vec3(halfRight.x, halfRight.y, 0f), normal, new Vec2(uMin, vMin), 0xFFFFFFFF);
			int c3 = builder.AddFaceCorner(new Vec3(-halfRight.x, -halfRight.y, 0f), normal, new Vec2(uMax, vMin), 0xFFFFFFFF);
			builder.AddFace(c0, c1, c2);
			builder.AddFace(c0, c2, c3);
			Mesh mesh = builder.Finalize();
			mesh.SetMaterial(material);
			return mesh;
		}

		/// <summary>Applies the impostor texture to the quad and shows it (Lod2 only, called by
		/// FakeImpostorCache). The material is the per-key shared instance - no per-fake copies.</summary>
		internal static void OnImpostorTextureReady(FakeAgent fake, Texture texture)
		{
			// A queued texture can land after a dynamic tier switch: never apply it to the
			// rebuilt skeleton entity of another tier.
			if (fake._tier != FakeAgent.FakeAgentTier.Lod2Impostor) return;
			if (fake._body == null || !fake._body.WeakEntity.IsValid || texture == null) return;
			try
			{
				Material material = GetImpostorMaterialForKey(fake.ImpostorTextureKey);
				material.SetTexture(Material.MBTextureType.DiffuseMap, texture);
				for (int i = 0; i < fake._body.MultiMeshComponentCount; i++)
				{
					MetaMesh metaMesh = fake._body.GetMetaMesh(i);
					if (metaMesh == null) continue;
					for (int j = 0; j < metaMesh.MeshCount; j++)
					{
						Mesh subMesh = metaMesh.GetMeshAtIndex(j);
						if (subMesh == null) continue;
						subMesh.SetMaterial(material);
					}
					metaMesh.ManualInvalidate();
				}
				// View/pose switches re-bind the args on this shared material's meshes.
				fake._impostorMaterial = material;
				fake._impostorTextured = true;
				// Size the billboard to the texture's captured world height (auto-framed per
				// character: helmets, back weapons, big races) - quads are authored 1:2.
				float frameHeight = FakeImpostorFiles.GetFrameHeight(fake.ImpostorTextureKey, fake._impostorBaseHeight == ImpostorMountedHeight);
				fake._impostorQuadHeight = frameHeight;
				fake._impostorQuadWidth = frameHeight / 2f;
				fake._impostorScale = frameHeight / fake._impostorBaseHeight;
				// Re-apply the entity frame at the new scale (the billboard tick owns the yaw).
				fake._body.SetGlobalFrame(FakeAgentHelper.ScaleFrame(fake._frame, fake.FrameScale), true);
				// Restore the visibility mask the parked body had masked off - without this the
				// re-shown quad renders nothing.
				fake._body.GetMetaMesh(0)?.SetVisibilityMask(ImpostorShadowVisibilityMask);
				fake._hiddenByBatch = false;
				fake._body.SetVisibilityExcludeParents(fake._visible);
				// A texture UPDATE (raw capture replaced by the keyed one) on a batched fake:
				// leave and re-join so the batch picks up the new texture and quad size.
				if (fake._batched) LeaveBatch(fake);
				// Static impostors join their texture key's batch (one draw call per texture);
				// joining hides the own quad - the batch displays it.
				TryBatchJoin(fake);
			}
			catch (Exception ex)
			{
				Log($"{fake}: applying the impostor texture failed ({ex.Message}).", LogLevel.Error);
			}
		}

		/// <summary>The fake's movement heading (its intrinsic facing), independent of any
		/// billboard rotation applied to the body frame. Delegates to the shared heading
		/// convention (FakeAgentHelper.ExtractYaw).</summary>
		internal static float GetImpostorHeading(FakeAgent fake)
		{
			return fake.CachedHeadingYaw;
		}

		/// <summary>Picks the atlas view matching the fake's heading as seen from the camera
		/// (and the walk pose for movers): only non-batched fakes, one native call per change.</summary>
		internal static void RefreshImpostorView(FakeAgent fake, Vec3 cameraOrigin)
		{
			if (fake._batched || !fake._impostorTextured || fake._impostorMaterial == null) return;
			if (fake._body == null || !fake._body.WeakEntity.IsValid) return;
			int view = FakeImpostorCache.GetViewIndex(GetImpostorHeading(fake), fake._frame.origin, cameraOrigin);
			int pose = fake._moveDestination.HasValue ? FakeImpostorCache.CurrentWalkFrameFor(fake) : FakeImpostorCache.IdleFrame;
			if (view == fake._impostorArgsView && pose == fake._impostorArgsPose) return;
			FakeImpostorCache.GetTileArgs(view, pose, out float x, out float y, out float z, out float w);
			for (int i = 0; i < fake._body.MultiMeshComponentCount; i++)
				fake._body.GetMetaMesh(i)?.SetVectorArgument2(x, y, z, w);
			fake._impostorArgsView = view;
			fake._impostorArgsPose = pose;
		}

#endif
	}
}
