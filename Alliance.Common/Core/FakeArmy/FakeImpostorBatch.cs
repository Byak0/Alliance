#if !SERVER
using System;
using System.Collections.Generic;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>
	/// Batches STATIC Lod2 impostors into ONE merged mesh per texture key: a single entity +
	/// mesh + draw call for every impostor sharing that texture (draw-call submission was the
	/// crowd bottleneck). Every member's quad is heading-locked: it keeps the fake's heading
	/// and snaps 90 deg to the captured atlas view chosen for the camera; a budgeted rebuild
	/// recomputes the views once the camera moved <see cref="ReyawDistance"/> from the bake
	/// position. Moving impostors stay individual and rejoin on arrival.
	/// Kill switch: FakeAgentImpostor.ImpostorBatching.
	/// </summary>
	public static class FakeImpostorBatch
	{
		private class Member
		{
			public FakeAgent Fake;
			public Vec3 Origin;
			/// <summary>The fake's heading (radians); the quad yaw derives from it
			/// (<c>Heading - view * 90 deg</c>).</summary>
			public float Heading;
			/// <summary>The quad's own yaw, baked during the last rebuild.</summary>
			public float Yaw;
			public float Width;
			public float Height;
			/// <summary>True once a published batch mesh contains this member's quad. Joins
			/// happen after the batch tick, so a fresh member must keep its own quad visible
			/// until the next rebuild includes it - calling OnBatchDisplayed earlier hid the
			/// impostor completely for a few frames (no batch quad, hidden own quad).</summary>
			public bool Included;
		}

		private class Batch
		{
			public string Key;
			public Texture Texture;
			public Scene Scene;
			/// <summary>Members keyed by fake: Leave is O(1) - a mass move (10k leaves in one
			/// frame) must not pay a linear member scan per departure.</summary>
			public Dictionary<FakeAgent, Member> Members = new Dictionary<FakeAgent, Member>();
			public GameEntity Entity;
			/// <summary>Cached material (impostor material copy + this key's texture). Created once and
			/// reused across rebuilds: recreating it every rebuild re-uploaded the texture and
			/// made whole batches blink.</summary>
			public Material Material;
			/// <summary>Double-buffered merged meshes on the same entity. A rebuild writes the
			/// next generation into the hidden slot, then publishes it. The previously visible
			/// slot is hidden one Tick LATER (see <see cref="PendingHide"/>): hiding both slots
			/// in the same tick made a whole batch blink for one frame whenever it re-aimed.</summary>
			public MetaMesh MetaMeshA;
			public MetaMesh MetaMeshB;
			/// <summary>Which double-buffer slot is currently visible (B when true).</summary>
			public bool UsingB;
			/// <summary>The previous generation, still visible on the publish tick. Hidden at
			/// the start of the next tick, after the new slot has had a full frame to become
			/// renderable. Hiding it in the publish tick itself left a one-frame gap.</summary>
			public MetaMesh PendingHide;
			/// <summary>A rebuild published a mesh: the next <see cref="ProcessPending"/> hides
			/// the individual quads of the members it contains (see <see cref="Member.Included"/>).</summary>
			public bool PendingDisplay;
			/// <summary>Membership/extent changed: recompute the entity bounding box. Camera-only
			/// re-aims keep the same extents and skip the recompute (which can disrupt culling
			/// for a frame).</summary>
			public bool BoundsDirty;
			/// <summary>Camera position the current baked facings were aimed at (null until the
			/// first camera-aware rebuild).</summary>
			public Vec3? BakeCameraOrigin;
			/// <summary>Latest camera position a pending rebuild should aim at.</summary>
			public Vec3? PendingCameraOrigin;
			public bool Dirty;
			/// <summary>A member left (promotion to Lod1, move, hide): the current mesh still
			/// draws its quad, so this rebuild is visually urgent - the ghost billboard would
			/// otherwise cover the new skeleton/quad until the regular budget reaches it.</summary>
			public bool Urgent;
		}

		/// <summary>Last camera origin the simulation host published for this frame: the
		/// re-yaw checks read it so merged impostors re-aim when the viewer walks around them.
		/// Hosts that tick their fakes manually (benchmark) must set it too.</summary>
		public static Vec3? LastTickCameraOrigin;

		private static readonly Dictionary<string, Batch> _batches = new Dictionary<string, Batch>(StringComparer.Ordinal);
		/// <summary>Reused per-tick batch key buffer (a per-frame allocation was GC churn).</summary>
		private static readonly List<string> _tickKeys = new List<string>();
		private const int MaxRebuildsPerFrame = 2;
		/// <summary>Priority budget for batches that lost a member (ghost removal). Kept
		/// separate from the regular membership/camera budget so neither starves the other.</summary>
		private const int MaxUrgentRebuildsPerFrame = 8;
		/// <summary>Camera displacement (meters) past which the baked atlas views are recomputed.</summary>
		private const float ReyawDistance = 8f;
		/// <summary>Lifetime rebuild counters for the benchmark perf line: continuous churn and
		/// urgent ghost cleanup are otherwise invisible in the log.</summary>
		private static int _rebuildCount;
		private static int _urgentRebuildCount;
		/// <summary>Once-per-reason diagnostics: a silently-refused join looks exactly like
		/// "batching does nothing" from the outside.</summary>
		private static readonly HashSet<string> _refusalLogged = new HashSet<string>(StringComparer.Ordinal);

		private static void LogRefusalOnce(string reason)
		{
			if (_refusalLogged.Add(reason))
				Log($"[FakeImpostorBatch] join refused: {reason}.", LogLevel.Warning);
		}

		/// <summary>Joins the fake's impostor quad into its texture key's batch. The fake must
		/// hide its own quad when this returns true (the batch now displays it).</summary>
		internal static bool TryJoin(FakeAgent fake, string key, Texture texture, MatrixFrame frame, float width, float height)
		{
			if (fake == null) { LogRefusalOnce("no fake"); return false; }
			if (string.IsNullOrEmpty(key)) { LogRefusalOnce("no key"); return false; }
			if (texture == null) { LogRefusalOnce("no texture"); return false; }
			if (fake.Scene == null) { LogRefusalOnce("fake has no scene"); return false; }
			// Remove any stale membership FIRST (rejoin after a move): Leave() destroys a batch
			// left with zero members, so it must never run on the batch being created below -
			// that orphaned every first join (fake quad hidden, batch gone: nothing rendered).
			bool joiningWasBatched = fake._batched;
			Leave(fake);
			if (!_batches.TryGetValue(key, out Batch batch))
			{
				batch = new Batch { Key = key, Texture = texture, Scene = fake.Scene };
				_batches[key] = batch;
			}
			else if (batch.Scene != fake.Scene)
			{
				// The scene changed between crowds (mission restart): the old entity died with
				// its scene - never Remove it (native assert). Move the batch to the live scene;
				// the rebuild recreates the entity and resources there. Until that rebuild
				// publishes, members are contained in NO live mesh: restore their own quads
				// (OnBatchLost, same fallback as a rebuild failure) or the whole crowd stays
				// invisible until the budgeted rebuild happens to run.
				batch.Entity = null;
				batch.MetaMeshA = null;
				batch.MetaMeshB = null;
				batch.UsingB = false;
				batch.PendingHide = null;
				batch.PendingDisplay = false;
				batch.BoundsDirty = true;
				batch.Material = null;
				batch.Scene = fake.Scene;
				batch.Dirty = true;
				foreach (Member member in batch.Members.Values)
				{
					member.Included = false;
					FakeAgentImpostor.OnBatchLost(member.Fake);
				}
				// The joining fake left the member list above (Leave): un-hide it too, or its
				// own quad stays hidden while nothing displays it (TryBatchJoin re-batches on
				// success; on failure the visible quad is the correct fallback).
				if (joiningWasBatched) FakeAgentImpostor.OnBatchLost(fake);
			}
			if (batch.Texture != texture) { LogRefusalOnce("texture mismatch within a batch"); return false; }
			float heading = FakeAgentHelper.ExtractYaw(frame);
			batch.Members[fake] = new Member { Fake = fake, Origin = frame.origin, Heading = heading, Yaw = heading, Width = width, Height = height, Included = false };
			batch.BoundsDirty = true;
			batch.Dirty = true;
			return true;
		}

		/// <summary>Removes the fake from its batch (move, hide, despawn). Its own quad must be
		/// shown again by the caller.</summary>
		internal static void Leave(FakeAgent fake)
		{
			if (fake == null || fake.ImpostorTextureKey == null) return;
			if (_batches.TryGetValue(fake.ImpostorTextureKey, out Batch batch))
			{
				if (batch.Members.Remove(fake))
				{
					batch.BoundsDirty = true;
					batch.Dirty = true;
					batch.Urgent = true;
				}
				if (batch.Members.Count == 0) DestroyBatch(batch);
			}
		}

		private static void DestroyBatch(Batch batch)
		{
			SafeRemove(batch.Entity);
			batch.Entity = null;
			batch.MetaMeshA = null;
			batch.MetaMeshB = null;
			batch.UsingB = false;
			batch.PendingHide = null;
			batch.PendingDisplay = false;
			batch.Material = null;
			_batches.Remove(batch.Key);
		}

		/// <summary>Removes an entity only while it is still attached to a scene: entities whose
		/// scene died (mission ended without a despawn) assert natively on Remove ("already
		/// removed from its former scene") - after a scene change the old entity is simply gone.</summary>
		private static void SafeRemove(GameEntity entity)
		{
			try
			{
				if (entity != null && entity.WeakEntity.IsValid && entity.Scene != null) entity.Remove(0);
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorBatch] removing a batch entity failed ({ex.Message}).", LogLevel.Debug);
			}
		}

		private static int _pruneCursor;

		/// <summary>Drops members whose fake died without Despawn/Leave. Despawns remove their
		/// batch membership explicitly, so this is only a safety net and runs round-robin (one
		/// batch per frame) instead of validating every member of every batch each frame -
		/// at a 10k crowd the old full scan cost ~10k native IsValid calls per frame.</summary>
		private static void PruneDeadMembers(Batch batch)
		{
			List<FakeAgent> dead = null;
			foreach (KeyValuePair<FakeAgent, Member> entry in batch.Members)
			{
				FakeAgent fake = entry.Key;
				if (fake == null || !fake.IsValid)
				{
					(dead ??= new List<FakeAgent>()).Add(fake);
					if (fake != null) FakeAgentImpostor.OnBatchLost(fake);
					batch.Dirty = true;
				}
			}
			if (dead == null) return;
			foreach (FakeAgent fake in dead) batch.Members.Remove(fake);
			batch.BoundsDirty = true;
		}

		/// <summary>Budgeted rebuilds + camera-drift re-yaws. Driven by FakeImpostorCache.Tick.</summary>
		internal static void Tick(Vec3? cameraOrigin)
		{
			if (_batches.Count == 0) return;
			int regularRebuilds = 0;
			int urgentRebuilds = 0;
			// Reused buffer: allocating the key list every frame was a per-frame GC churn.
			_tickKeys.Clear();
			_tickKeys.AddRange(_batches.Keys);
			if (_pruneCursor >= _tickKeys.Count) _pruneCursor = 0;
			if (_tickKeys.Count > 0 && _batches.TryGetValue(_tickKeys[_pruneCursor++], out Batch pruneBatch))
				PruneDeadMembers(pruneBatch);
			foreach (string key in _tickKeys)
			{
				if (!_batches.TryGetValue(key, out Batch batch)) continue;
				if (batch.Members.Count == 0) { DestroyBatch(batch); continue; }
				// Finish the previous publish first: the old slot has now been visible for a
				// full frame alongside the new one and can be hidden without a blank frame.
				ProcessPending(batch);
				// Ghosts first: a departed member's quad is still in the live mesh and can
				// cover its new skeleton/quad, so these rebuilds get their own small budget.
				if (batch.Urgent && urgentRebuilds < MaxUrgentRebuildsPerFrame)
				{
					Rebuild(batch);
					urgentRebuilds++;
					continue;
				}
				// View refresh: recompute each member's atlas view (and its 90 deg quad snap)
				// once the camera moved far enough from the bake position. Merged quads cannot
				// billboard individually, so the whole batch mesh is rebuilt on a budget.
				if (cameraOrigin.HasValue)
				{
					if (batch.Dirty)
					{
						batch.PendingCameraOrigin = cameraOrigin;
					}
					else
					{
						bool needsRebuild = !batch.BakeCameraOrigin.HasValue;
						if (!needsRebuild)
						{
							Vec3 moved = cameraOrigin.Value - batch.BakeCameraOrigin.Value;
							moved.z = 0f;
							needsRebuild = moved.LengthSquared > ReyawDistance * ReyawDistance;
						}
						if (needsRebuild)
						{
							batch.Dirty = true;
							batch.PendingCameraOrigin = cameraOrigin;
						}
					}
				}
				if (!batch.Urgent && batch.Dirty && regularRebuilds < MaxRebuildsPerFrame)
				{
					Rebuild(batch);
					regularRebuilds++;
				}
			}
		}

		/// <summary>Completes the previous publish: hide the old slot and only now hide the
		/// members' individual quads. Both are deferred by one tick so the new slot has had a
		/// frame to become renderable - the engine can apply visibility/mesh changes a frame
		/// after the call, and doing both in the publish tick blinked the whole batch.</summary>
		private static void ProcessPending(Batch batch)
		{
			if (batch.PendingHide != null)
			{
				try { batch.PendingHide.SetVisibilityMask(0); }
				catch (Exception ex) { Log($"[FakeImpostorBatch] hiding the previous slot failed ({ex.Message}).", LogLevel.Debug); }
				batch.PendingHide = null;
			}
			if (batch.PendingDisplay)
			{
				batch.PendingDisplay = false;
				// Only members contained in the published mesh may hide their own quads; a
				// member that joined after the last rebuild stays individual until the next
				// rebuild includes it.
				foreach (Member member in batch.Members.Values)
					if (member.Included) FakeAgentImpostor.OnBatchDisplayed(member.Fake);
			}
		}

		/// <summary>One-line batch state for the benchmark perf log (Debug builds only:
		/// callers gate it behind a log level). Members and backlog show whether rebuilds are
		/// settling; the counters show lifetime churn.</summary>
		public static string GetDiagnostics()
		{
			int members = 0, dirty = 0, urgent = 0, pending = 0;
			foreach (Batch batch in _batches.Values)
			{
				members += batch.Members.Count;
				if (batch.Dirty) dirty++;
				if (batch.Urgent) urgent++;
				if (batch.PendingHide != null || batch.PendingDisplay) pending++;
			}
			return $"{_batches.Count} batches/{members} impostors (dirty {dirty}, urgent {urgent}, pending {pending}), rebuilds {_rebuildCount} (urgent {_urgentRebuildCount})";
		}

		/// <summary>Rebuilds the batch mesh: one entity at the world origin, quads in world
		/// coordinates (each member keeps its own position, facing and size). The entity,
		/// material and two MetaMeshes are created once and reused; each rebuild writes the new
		/// generation into the currently hidden slot, then swaps visibility masks. Batched fakes
		/// are standing still, so every quad samples the captured idle pose.</summary>
		private static void Rebuild(Batch batch)
		{
			// Validate BEFORE clearing the flags: a return after clearing them would leave the
			// batch permanently un-rebuildable under Tick's `Dirty/Urgent` gates.
			if (batch.Members.Count == 0) { DestroyBatch(batch); return; }
			if (batch.Scene == null) { LogRefusalOnce("batch scene lost"); return; }
			bool wasUrgent = batch.Urgent;
			batch.Dirty = false;
			batch.Urgent = false;
			try
			{
				// Same material as the individual impostor quads: a copy of the working
				// transparent gold-pile pbr resource with the batch atlas in DiffuseMap. One
				// shared recipe keeps batches and individual quads visually identical.
				if (batch.Material == null)
				{
					Material material = FakeAgentImpostor.CreateImpostorMaterial(textureScalers: false);
					material.SetTexture(Material.MBTextureType.DiffuseMap, batch.Texture);
					batch.Material = material;
				}

				// Build the replacement geometry BEFORE touching any live slot, so a builder
				// failure leaves the previous mesh visible instead of an empty batch.
				MeshBuilder builder = new MeshBuilder();
				Vec3? camera = batch.PendingCameraOrigin ?? batch.BakeCameraOrigin;
				foreach (Member member in batch.Members.Values)
				{
					// Heading-locked quads: each impostor's quad keeps the fake's heading and
					// snaps 90 deg to the atlas view chosen for the current camera, so the quad
					// and the Lod1 skeleton face the same direction. A merged mesh cannot
					// billboard per vertex, and continuous camera-facing yaw made the silhouette
					// pivot while the texture only changed at 45 deg boundaries. The view is
					// recomputed on every rebuild (camera drift / membership change).
					int view = 0;
					if (camera.HasValue)
					{
						view = FakeImpostorCache.GetViewIndex(member.Heading, member.Origin, camera.Value);
					}
					// The per-view bake rotates by the sector angle (2pi / ViewCount = 45deg
					// with 8 views) - matching the capture's rotation steps exactly, or the
					// batch quads present their edge to the camera (2x over-rotation with the
					// intermediate views).
					member.Yaw = member.Heading - view * (2f * (float)Math.PI / FakeImpostorCache.ViewCount);
					AddQuad(builder, member.Origin, member.Yaw, member.Width, member.Height, view);
					member.Included = true;
				}
				batch.BakeCameraOrigin = camera;
				batch.PendingCameraOrigin = null;
				Mesh mesh = builder.Finalize();
				mesh.SetMaterial(batch.Material);

				if (batch.Entity == null || !batch.Entity.WeakEntity.IsValid)
				{
					SafeRemove(batch.Entity);
					batch.MetaMeshA = null;
					batch.MetaMeshB = null;
					batch.UsingB = false;
					batch.PendingHide = null;
					batch.PendingDisplay = false;
					batch.BoundsDirty = true;
					batch.Entity = GameEntity.CreateEmpty(batch.Scene, true, false, false);
					batch.Entity.Name = "FakeImpostorBatch";
					batch.Entity.EntityFlags |= EntityFlags.DontSaveToScene;
					batch.Entity.SetVisibilityExcludeParents(true);
				}
				if (batch.MetaMeshA == null || !batch.MetaMeshA.IsValid)
				{
					batch.MetaMeshA = MetaMesh.CreateMetaMesh("FakeImpostorBatch_" + batch.Key + "_A");
					batch.Entity.AddMultiMesh(batch.MetaMeshA);
					batch.MetaMeshA.SetVisibilityMask(0);
				}
				if (batch.MetaMeshB == null || !batch.MetaMeshB.IsValid)
				{
					batch.MetaMeshB = MetaMesh.CreateMetaMesh("FakeImpostorBatch_" + batch.Key + "_B");
					batch.Entity.AddMultiMesh(batch.MetaMeshB);
					batch.MetaMeshB.SetVisibilityMask(0);
				}
				// Publish the new generation in the hidden slot. The old slot is hidden one
				// tick LATER (ProcessPending): engine visibility/mesh updates can take effect a
				// frame after the call, and hiding both slots on the publish tick made the whole
				// batch blink for one frame at every re-aim.
				MetaMesh hidden = batch.UsingB ? batch.MetaMeshA : batch.MetaMeshB;
				MetaMesh visible = batch.UsingB ? batch.MetaMeshB : batch.MetaMeshA;
				hidden.ClearMeshes();
				hidden.AddMesh(mesh);
				// Prepare GPU buffers for the slot being published; it is visible this frame
				// (the old slot stays visible too until the next tick), so a deferred upload
				// must not leave the batch empty.
				hidden.PreloadForRendering();
				hidden.SetVisibilityMask(FakeAgentImpostor.ImpostorShadowVisibilityMask);
				if (visible.MeshCount > 0) batch.PendingHide = visible;
				else visible.SetVisibilityMask(0);
				batch.PendingDisplay = true;
				batch.UsingB = !batch.UsingB;
				if (batch.BoundsDirty)
				{
					batch.Entity.RecomputeBoundingBox();
					batch.BoundsDirty = false;
				}
				_rebuildCount++;
				if (wasUrgent) _urgentRebuildCount++;
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorBatch] rebuild of '{batch.Key}' failed ({ex.Message}) - batch members fall back to their individual quads.", LogLevel.Error);
				foreach (Member member in batch.Members.Values) FakeAgentImpostor.OnBatchLost(member.Fake);
				DestroyBatch(batch);
			}
		}

		/// <summary>World-space quad standing on the ground at origin, facing yaw (same vertex
		/// layout as the individual impostor quad: corners span X/Z, v=1 at the top) and
		/// sampling the given view of the captured idle pose in the impostor atlas.</summary>
		private static void AddQuad(MeshBuilder builder, Vec3 origin, float yaw, float width, float height, int view)
		{
			Mat3 rotation = Mat3.Identity;
			rotation.ApplyEulerAngles(new Vec3(0f, 0f, yaw));
			// The view rectangle maps the quad's full 0..1 UVs into one atlas tile (the same
			// transform the capture-side composition used).
			FakeImpostorCache.GetViewUv(view, out float uMin, out float uMax, out float vMin, out float vMax);
			// U runs from the +X corner to the -X corner: a viewer facing the quad (normal +Y) has
			// +X on their LEFT, so u=0 must sit there or the texture reads mirrored (the Lod1
			// reference rows made it visible).
			Vec3 normal = FakeAgentImpostor.GetQuadNormal(yaw);
			int c0 = AddCorner(builder, origin, rotation, normal, -width / 2f, height, uMax, vMax);
			int c1 = AddCorner(builder, origin, rotation, normal, width / 2f, height, uMin, vMax);
			int c2 = AddCorner(builder, origin, rotation, normal, width / 2f, 0f, uMin, vMin);
			int c3 = AddCorner(builder, origin, rotation, normal, -width / 2f, 0f, uMax, vMin);
			builder.AddFace(c0, c1, c2);
			builder.AddFace(c0, c2, c3);
		}

		private static int AddCorner(MeshBuilder builder, Vec3 origin, Mat3 rotation, Vec3 normal, float x, float z, float u, float v)
		{
			Vec3 world = origin + rotation.TransformToParent(new Vec3(x, 0f, z));
			return builder.AddFaceCorner(world, normal, new Vec2(u, v), 0xFFFFFFFF);
		}

		/// <summary>Clears every batch (scene teardown). Members fall back to their own quads.</summary>
		internal static void Clear()
		{
			foreach (Batch batch in _batches.Values)
			{
				SafeRemove(batch.Entity);
				foreach (Member member in batch.Members.Values) FakeAgentImpostor.OnBatchLost(member.Fake);
			}
			_batches.Clear();
		}
	}
}
#endif
