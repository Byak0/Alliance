using System;
using System.Collections.Generic;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using Alliance.Common.Core.Utils;

using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>Lod2 impostor runtime: quad material/geometry, texture application, view/pose animation, batching.</summary>
	internal static class FakeAgentImpostor
	{
		/// <summary>Static impostors merge per impostor key (FakeImpostorBatch, client only); false = individual quads.</summary>
		private const bool ImpostorBatching = true;
		private static bool _batchJoinDiagnosticLogged;

		internal static void UnregisterImpostor(FakeAgent fake)
		{
#if !SERVER
			if (fake._tier == FakeAgent.FakeAgentTier.Lod2Impostor) FakeImpostorCache.Unregister(fake);
#endif
		}

		/// <summary>Called by the batcher when it lost this fake's batch: fall back to the individual quad.</summary>
		internal static void OnBatchLost(FakeAgent fake)
		{
			fake._batched = false;
			fake._hiddenByBatch = false;
#if !SERVER
			fake._batchMember = null;
#endif
			if (fake._tier == FakeAgent.FakeAgentTier.Lod2Impostor && fake._impostorTextured && fake._visible)
				fake._body?.SetVisibilityExcludeParents(true);
		}

		/// <summary>Called by the batcher once a rebuilt mesh contains this fake's quad (joins are budgeted).</summary>
		internal static void OnBatchDisplayed(FakeAgent fake)
		{
			if (!fake._batched) return;
			// Movers hide too: their batch quad re-bakes at the mover rate while the entity parks at the join frame.
			if (fake._hiddenByBatch || !fake._visible) return;
			fake._hiddenByBatch = true;
			fake._body?.SetVisibilityExcludeParents(false);
		}

		/// <summary>Joins this impostor into its impostor key's batch.</summary>
		internal static void TryBatchJoin(FakeAgent fake)
		{
			if (!ImpostorBatching || fake._batched || !fake._allowBatching) return;
			if (fake._tier != FakeAgent.FakeAgentTier.Lod2Impostor || !fake._impostorTextured) return;
			if (fake.ImpostorTextureKey == null) return;
#if !SERVER
			bool haveAtlases = FakeImpostorCache.GetAtlases(fake.ImpostorTextureKey, out Texture idleTexture, out Texture walkTexture);
			bool joined = false;
			string refusal = null;
			if (!haveAtlases) refusal = "atlases not cached (key rejected by the cap?)";
			else if (!fake._visible) refusal = "fake is hidden";
			else
			{
				if (fake._body == null || !fake._body.WeakEntity.IsValid) refusal = "impostor quad entity is gone";
				else
				{
					// Member origin from the fake's LOGICAL frame: a mover's parked body frame lags behind it.
					MatrixFrame frame = new MatrixFrame(fake._frame.rotation * fake.FrameScale, fake._frame.origin);
					joined = FakeImpostorBatch.TryJoin(fake, fake.ImpostorTextureKey, idleTexture, walkTexture, frame, fake._impostorQuadWidth, fake._impostorQuadHeight);
					refusal = joined ? null : "TryJoin refused";
				}
			}
			if (joined)
			{
				fake._batched = true;
				if (fake._moveDestination.HasValue) FakeImpostorBatch.OnMemberStartMove(fake);
			}
			if (!_batchJoinDiagnosticLogged)
			{
				_batchJoinDiagnosticLogged = true;
				Log($"[FakeAgent] first batch join attempt for '{fake.ImpostorTextureKey}': {(joined ? "JOINED" : $"REFUSED ({refusal})")}.", LogLevel.Warning);
			}
#endif
		}

		/// <summary>Leaves the batch and re-shows the own quad.</summary>
		internal static void LeaveBatch(FakeAgent fake)
		{
			if (!fake._batched) return;
			fake._batched = false;
			fake._hiddenByBatch = false;
			fake._settlePending = false;
#if !SERVER
			fake._batchMember = null;
			FakeImpostorBatch.Leave(fake);
#endif
			if (fake._tier == FakeAgent.FakeAgentTier.Lod2Impostor && fake._impostorTextured && fake._visible)
			{
				// Re-sync the frame and re-aim BEFORE re-showing: the parked body kept the join-time frame.
				if (fake._body != null && fake._body.WeakEntity.IsValid)
				{
					fake._body.SetGlobalFrame(FakeAgentHelper.ScaleFrame(fake._frame, fake.FrameScale), true);
					fake._impostorYawValid = false;
					fake._impostorArgsView = -1;
					fake._impostorArgsFrame = -1;
					fake._impostorArgsAnimation = -1;
				}
				fake._body?.SetVisibilityExcludeParents(true);
			}
		}

#if !SERVER
		// Quad sizes in world units, authored 1:2; FakeImpostorFiles.GetFrameHeight uses them as pre-capture fallback.
		internal const float ImpostorWidth = 1f;
		internal const float ImpostorHeight = 1.95f;
		internal const float ImpostorMountedWidth = 1.4f;
		internal const float ImpostorMountedHeight = 2.8f;

		/// <summary>Shader flags making the pbr material alpha-test (from the native gold-pile reference material).</summary>
		private const int ImpostorShaderFlags = 4718736;

		private static Shader _batchShader;
		private static bool _batchShaderResolved;
		/// <summary>True if the al_impostor_batch shader family resolves.</summary>
		internal static bool BatchShaderAvailable => BatchShader != null;
		private static Shader BatchShader
		{
			get
			{
				if (!_batchShaderResolved)
				{
					_batchShaderResolved = true;
					try
					{
						Shader shader = Shader.GetFromResource("al_impostor_batch");
						if (shader != null && shader.IsValid) _batchShader = shader;
					}
					catch (Exception ex)
					{
						Log($"[FakeAgentImpostor] batch shader 'al_impostor_batch' unavailable ({ex.Message}) - rigid-formation mode disabled.", LogLevel.Debug);
					}
				}
				return _batchShader;
			}
		}

		/// <summary>Builds the impostor material.</summary>
		internal static Material CreateImpostorMaterial(bool batchShader = false)
		{
			Material material = Material.GetDefaultMaterial().CreateCopy();
			Shader shader = batchShader ? BatchShader : null;
			material.SetShader(shader ?? Shader.GetFromResource("pbr_metallic"));
			material.SetShaderFlags(ImpostorShaderFlags);
			material.AddMaterialShaderFlag("use_texture_scalers", true);
			material.SetTexture(Material.MBTextureType.BumpMap, Texture.GetFromResource("default_normal"));
			material.SetTexture(Material.MBTextureType.SpecularMap, Texture.GetFromResource("default_specular"));
			material.SetAlphaTestValue(.1960784f);
			material.IsDynamicShadowReceiver = true;
			material.Flags &= ~MaterialFlags.TwoSided;
			return material;
		}

		// Per-key, per-animation SHARED material: the atlas is bound once, tile selection lives in the per-mesh vector args.
		private static readonly Dictionary<string, Material> _impostorMaterialByKey = new Dictionary<string, Material>(StringComparer.Ordinal);

		private static Material GetImpostorMaterialForKey(string key, ImpostorAnimation animation)
		{
			string materialKey = FakeImpostorCache.AtlasKey(key, animation);
			if (!_impostorMaterialByKey.TryGetValue(materialKey, out Material material) || material == null)
			{
				material = CreateImpostorMaterial();
				_impostorMaterialByKey[materialKey] = material;
			}
			return material;
		}

		/// <summary>Drops the per-key impostor materials (their textures die at scene transitions).</summary>
		internal static void ClearImpostorMaterialCache()
		{
			_impostorMaterialByKey.Clear();
		}

		/// <summary>Final alone (0x1) excludes the shadow passes; DefaultStatic matches normal static meshes.</summary>
		internal static readonly VisibilityMaskFlags ImpostorShadowVisibilityMask = VisibilityMaskFlags.DefaultStatic;
		// Heading-locked textured quad; hidden until its texture arrives, reusing a cached one past the cap.
		internal static void GenerateVisualsForLod2(FakeAgent fake, AllianceData.CharacterDefinition character, int equipmentSeed, bool swapColors)
		{
			bool mounted = IsMountedRoster(fake, character, equipmentSeed);
			string key = FakeImpostorCache.KeyOf(character, fake._cultureId, swapColors, mounted);
			fake.ImpostorTextureKey = key;
			// Walk clip duration registered even for disk atlases: movers play frames at the real cadence.
			FakeImpostorCache.SetWalkCycleSeconds(key, FakeAgentHelper.ResolveImpostorWalkCycleSeconds(fake, character, equipmentSeed, mounted));
			fake._walkCycleSecondsCached = FakeImpostorCache.GetWalkCycleSeconds(key);
			// Per-fake phase offset (deterministic): keeps a crowd out of lockstep, survives LOD switches.
			fake._impostorFrameOffset = (fake.Name.GetHashCode() & 0x7fffffff) % FakeImpostorCache.FrameCount;
			// Parked-body reuse: re-show the fake's own quad built for this key instead of a full rebuild.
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
				if (FakeImpostorCache.GetAtlases(key, out Texture cachedIdleNow, out Texture cachedWalkNow))
				{
					OnImpostorTextureReady(fake, cachedIdleNow, cachedWalkNow);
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
				// One mesh for every view/frame: tile selection via per-mesh args, atlas bound by OnImpostorTextureReady.
				Material material = GetImpostorMaterialForKey(key, ImpostorAnimation.Idle);
				MetaMesh metaMesh = MetaMesh.CreateMetaMesh("FakeAgentImpostor_" + character.Id);
				fake._impostorMaterial = material;
				metaMesh.AddMesh(BuildImpostorQuad(material, fake._impostorBaseWidth, fake._impostorBaseHeight));
				fake._body.AddMultiMesh(metaMesh);
				metaMesh.SetVisibilityMask(ImpostorShadowVisibilityMask);
			}
			catch (Exception ex)
			{
				Log($"{fake}: impostor quad creation failed ({ex.Message}).", LogLevel.Error);
				fake._body.Remove(0);
				fake._body = null;
				// The textured default (true) would let a later TryBatchJoin place an identity-frame quad at the world origin.
				fake._impostorTextured = false;
				return;
			}

			// Hidden until the impostor texture is applied (see OnImpostorTextureReady).
			fake._impostorTextured = false;
			fake._body.SetVisibilityExcludeParents(false);

			if (FakeImpostorCache.GetAtlases(key, out Texture cachedIdle, out Texture cachedWalk))
			{
				OnImpostorTextureReady(fake, cachedIdle, cachedWalk);
				return;
			}
			// Registers this fake as a texture waiter (no-op when the key is already queued).
			if (FakeImpostorCache.Enqueue(fake, character, fake._cultureId, swapColors, equipmentSeed, mounted)) return;
			// Texture cap reached - reuse cached impostor atlases rather than showing nothing.
			if (FakeImpostorCache.GetAnyCached(out Texture fallbackIdle, out Texture fallbackWalk))
				OnImpostorTextureReady(fake, fallbackIdle, fallbackWalk);
			else Log($"{fake}: no impostor texture available yet for '{key}' (cap reached) - staying invisible until one is cached.", LogLevel.Warning);
		}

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

		/// <summary>Quad vertex normal: 50/50 blend of the face direction and world-up, tilted ~60 degrees up.</summary>
		internal static Vec3 GetQuadNormal(float yaw)
		{
			float horizontal = .5f;
			float vertical = (float)Math.Sqrt(1f - horizontal * horizontal);
			return new Vec3(-(float)Math.Sin(yaw) * horizontal, (float)Math.Cos(yaw) * horizontal, vertical);
		}

		/// <summary>Builds the atlas-backed quad with normalized UVs; per-mesh args map it to the animation, view and frame tile.</summary>
		private static Mesh BuildImpostorQuad(Material material, float width, float height)
		{
			MeshBuilder builder = new MeshBuilder();
			// v=1 at the top: render targets sample bottom-up (top-at-v0 displayed agents upside down).
			// U runs from the +X corner to the -X corner: a viewer facing the quad has +X on their left (else mirrored).
			Vec3 normal = GetQuadNormal(0f);
			float halfWidth = width / 2f;
			int c0 = builder.AddFaceCorner(new Vec3(-halfWidth, 0f, height), normal, new Vec2(1f, 1f), 0xFFFFFFFF);
			int c1 = builder.AddFaceCorner(new Vec3(halfWidth, 0f, height), normal, new Vec2(0f, 1f), 0xFFFFFFFF);
			int c2 = builder.AddFaceCorner(new Vec3(halfWidth, 0f, 0f), normal, new Vec2(0f, 0f), 0xFFFFFFFF);
			int c3 = builder.AddFaceCorner(new Vec3(-halfWidth, 0f, 0f), normal, new Vec2(1f, 0f), 0xFFFFFFFF);
			builder.AddFace(c0, c1, c2);
			builder.AddFace(c0, c2, c3);
			Mesh mesh = builder.Finalize();
			mesh.SetMaterial(material);
			return mesh;
		}

		private static void ApplyImpostorMaterial(FakeAgent fake, Material material)
		{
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
			fake._impostorMaterial = material;
		}

		/// <summary>Applies the per-key idle and walk atlases and shows the quad (called by FakeImpostorCache).
		/// Returns true when the fake was consumed (applied, or no longer a valid Lod2 target) and false when
		/// applying failed so the caller can keep its waiter registration for a retry.</summary>
		internal static bool OnImpostorTextureReady(FakeAgent fake, Texture idleTexture, Texture walkTexture)
		{
			// A queued texture can land after a tier switch: never apply it to another tier's entity.
			if (fake._tier != FakeAgent.FakeAgentTier.Lod2Impostor) return true;
			if (idleTexture == null || walkTexture == null) return false;
			if (fake._body == null || !fake._body.WeakEntity.IsValid) return true;
			try
			{
				Material idleMaterial = GetImpostorMaterialForKey(fake.ImpostorTextureKey, ImpostorAnimation.Idle);
				idleMaterial.SetTexture(Material.MBTextureType.DiffuseMap, idleTexture);
				Material walkMaterial = GetImpostorMaterialForKey(fake.ImpostorTextureKey, ImpostorAnimation.Walk);
				walkMaterial.SetTexture(Material.MBTextureType.DiffuseMap, walkTexture);
				ApplyImpostorMaterial(fake, idleMaterial);
				// View/animation switches re-bind the args on the active shared material's mesh.
				fake._impostorArgsView = -1;
				fake._impostorArgsFrame = -1;
				fake._impostorArgsAnimation = -1;
				fake._impostorTextured = true;
				// Size the quad to the texture's captured world height (auto-framed; quads are authored 1:2).
				float frameHeight = FakeImpostorFiles.GetFrameHeight(fake.ImpostorTextureKey, fake._impostorBaseHeight == ImpostorMountedHeight);
				fake._impostorQuadHeight = frameHeight;
				fake._impostorQuadWidth = frameHeight / 2f;
				fake._impostorScale = frameHeight / fake._impostorBaseHeight;
				// Re-apply the entity frame at the new scale (the billboard tick owns the yaw).
				fake._body.SetGlobalFrame(FakeAgentHelper.ScaleFrame(fake._frame, fake.FrameScale), true);
				// Restore the visibility mask the parked body had masked off, else the quad renders nothing.
				fake._body.GetMetaMesh(0)?.SetVisibilityMask(ImpostorShadowVisibilityMask);
				fake._hiddenByBatch = false;
				fake._body.SetVisibilityExcludeParents(fake._visible);
				// Texture update on a batched fake: leave and re-join so the batch picks up the new textures/size.
				if (fake._batched) LeaveBatch(fake);
				// Static impostors join their impostor key's batch; joining hides the own quad.
				TryBatchJoin(fake);
				return true;
			}
			catch (Exception ex)
			{
				Log($"{fake}: applying the impostor textures failed ({ex.Message}).", LogLevel.Error);
				return false;
			}
		}

		/// <summary>Movement heading (intrinsic facing), independent of any billboard rotation on the body frame.</summary>
		internal static float GetImpostorHeading(FakeAgent fake)
		{
			return fake.CachedHeadingYaw;
		}

		/// <summary>Picks the atlas for the current animation, its view and frame (non-batched only, one native call per change).</summary>
		internal static void RefreshImpostorView(FakeAgent fake, Vec3 cameraOrigin)
		{
			if (fake._batched || !fake._impostorTextured || fake._impostorMaterial == null) return;
			if (fake._body == null || !fake._body.WeakEntity.IsValid) return;
			// The MetaMesh is cached on the entity: GameEntity.GetMetaMesh constructs a new wrapper per call.
			if (!ReferenceEquals(fake._impostorMeshSource, fake._body))
			{
				fake._impostorMeshSource = fake._body;
				fake._impostorMetaMesh = fake._body.MultiMeshComponentCount > 0 ? fake._body.GetMetaMesh(0) : null;
			}
			ImpostorAnimation animation = fake._moveDestination.HasValue || fake._settlePending
				? ImpostorAnimation.Walk
				: ImpostorAnimation.Idle;
			int view = FakeImpostorCache.GetViewIndex(GetImpostorHeading(fake), fake._frame.origin, cameraOrigin);
			// Idle bakes only its first frame (no UV animation); only walking advances frames.
			int frame = animation == ImpostorAnimation.Idle ? 0 : FakeImpostorCache.CurrentWalkFrameFor(fake);
			if (view == fake._impostorArgsView && frame == fake._impostorArgsFrame && (int)animation == fake._impostorArgsAnimation) return;
			Material material = GetImpostorMaterialForKey(fake.ImpostorTextureKey, animation);
			if (!ReferenceEquals(fake._impostorMaterial, material)) ApplyImpostorMaterial(fake, material);
			FakeImpostorCache.GetTileArgs(view, frame, animation, out float x, out float y, out float z, out float w);
			fake._impostorMetaMesh?.SetVectorArgument2(x, y, z, w);
			fake._impostorArgsView = view;
			fake._impostorArgsFrame = frame;
			fake._impostorArgsAnimation = (int)animation;
		}

#endif
	}

	/// <summary>Animation clips captured into separate impostor atlases.</summary>
	internal enum ImpostorAnimation
	{
		Idle = 0,
		Walk = 1,
	}
}
