#if !SERVER
using System;
using System.Collections.Generic;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>Batches Lod2 impostors into merged double-buffered mesh pairs per texture key (statics + movers, one draw call each); 
	/// walk animation runs through per-MetaMesh args, and members join/leave around the near-camera band. 
	/// Kill switch: FakeAgentImpostor.ImpostorBatching.</summary>
	public static class FakeImpostorBatch
	{
		/// <summary>Which mesh pair of a batch a member's quad is currently baked into.</summary>
		internal enum BatchPair
		{
			None = -1,
			Statics = 0,
			Movers = 1,
		}

		/// <summary>A fake's quad baked into one of a batch's mesh pairs.</summary>
		internal class Member
		{
			public FakeAgent Fake;
			/// <summary>Owning batch (member records are cached on the fake via FakeAgent._batchMember).</summary>
			public Batch Owner;
			public Vec3 Origin;
			public float Heading;
			/// <summary>The quad's own yaw (Heading - view * sector), baked during the last rebuild.</summary>
			public float Yaw;
			/// <summary>The atlas view the last rebuild baked; the camera-drift pre-pass compares against it.</summary>
			public int View;
			/// <summary>The member's random walk-phase row: the shared movers args Y offset advances it from that row.</summary>
			public int PhaseRow;
			public bool Moving;
			public float Width;
			public float Height;
			/// <summary>The mesh pair currently containing this member's quad; a fresh member starts as <see cref="BatchPair.None"/> so it keeps its own quad visible until the next rebuild includes it.</summary>
			public BatchPair IncludedPair;
		}

		/// <summary>Double-buffered MetaMesh slot pair on the batch entity: a rebuild writes the hidden slot, publishes it, and the previous slot is hidden one tick LATER.</summary>
		internal class SlotPair
		{
			public MetaMesh A;
			public MetaMesh B;
			public bool UsingB;
			public MetaMesh Current => UsingB ? B : A;
			/// <summary>The previous slot, still visible on the publish tick; hidden at the start of the next tick.</summary>
			public MetaMesh PendingHide;
			/// <summary>A rebuild published a mesh: the next <see cref="FakeImpostorBatch.Tick"/> completes the publish (hides members' own quads it contains).</summary>
			public bool PendingDisplay;

			public void Reset()
			{
				A = null;
				B = null;
				UsingB = false;
				PendingHide = null;
				PendingDisplay = false;
			}
		}

		/// <summary>One texture key's batch: the merged-mesh entity, its slot pairs and its members.</summary>
		internal class Batch
		{
			public string Key;
			public Texture Texture;
			public Scene Scene;
			public Dictionary<FakeAgent, Member> Members = new Dictionary<FakeAgent, Member>();
			public GameEntity Entity;
			public Material Material;
			public SlotPair Statics = new SlotPair();
			public SlotPair Movers = new SlotPair();
			/// <summary>Membership/extent or mover drift changed: recompute the bounding box (movers walk outside the box baked at join time - a stale box frustum-culls the batch).</summary>
			public bool BoundsDirty;
			public Vec3? BakeCameraOrigin;
			public Vec3? PendingCameraOrigin;
			public bool Dirty;
			/// <summary>A static member left: the current mesh still draws its quad, so this rebuild is visually urgent (mover ghosts self-heal at the mover bake rate).</summary>
			public bool Urgent;
			/// <summary>The pending rebuild was scheduled by a mover re-bake: rebuild ONLY the movers pair and keep the frozen bake camera for view selection.</summary>
			public bool DirtyFromMovers;
			/// <summary>Distance-squared of the nearest moving member at the last bake; drives the adaptive mover interval.</summary>
			public float MoverMinDistSq = 2025f;
			/// <summary>Members currently walking in this batch; while > 0 the movers pair re-bakes at the adaptive interval.</summary>
			public int MovingCount;
			public bool MoversDirty;
			public double LastMoverRebuild;
		}

		/// <summary>Last camera origin the simulation host published for this frame (hosts ticking fakes manually must set it too).</summary>
		public static Vec3? LastTickCameraOrigin;

		private static readonly Dictionary<string, Batch> _batches = new Dictionary<string, Batch>(StringComparer.Ordinal);
		private static readonly List<string> _tickKeys = new List<string>();
		/// <summary>Benchmark cost bisection: when true, every batch mesh renders nothing while the rest of the scene stays; 
		/// rebuilds published while hidden stay masked off.</summary>
		private static bool _hiddenForDiagnostics;
		private const int MaxRebuildsPerFrame = 2;
		/// <summary>Priority budget for batches that lost a STATIC member (ghost removal).</summary>
		private const int MaxUrgentRebuildsPerFrame = 8;
		/// <summary>Hard count ceiling for mover re-bakes, alongside the time budget (safety valve).</summary>
		private const int MaxMoverRebuildsPerFrame = 8;
		private const double MaxMoverRebuildBudgetMs = 3.0;
		private static readonly System.Diagnostics.Stopwatch _moverBakeWatch = new System.Diagnostics.Stopwatch();
		/// <summary>Rotating start index over <see cref="_tickKeys"/> (lane fairness).</summary>
		private static int _tickCursor;
		/// <summary>Camera displacement (meters) past which the baked atlas views are recomputed.</summary>
		private const float ReyawDistance = 8f;
		/// <summary>Minimum adaptive mover re-bake interval (seconds); distant batches adapt their interval UP from this floor.</summary>
		private const float MoverRebuildInterval = 0.04f;
		private static int _rebuildCount;
		private static int _urgentRebuildCount;
		private static int _moverRebuildCount;
		private static readonly HashSet<string> _refusalLogged = new HashSet<string>(StringComparer.Ordinal);

		private static void LogRefusalOnce(string reason)
		{
			if (_refusalLogged.Add(reason))
				Log($"[FakeImpostorBatch] join refused: {reason}.", LogLevel.Warning);
		}

		/// <summary>Joins the fake's impostor quad into its texture key's batch (near-camera movers are refused and render individually); 
		/// the own quad stays visible until a rebuilt mesh contains it. Server-side this is compiled out.</summary>
		internal static bool TryJoin(FakeAgent fake, string key, Texture texture, MatrixFrame frame, float width, float height)
		{
			if (fake == null) { LogRefusalOnce("no fake"); return false; }
			if (string.IsNullOrEmpty(key)) { LogRefusalOnce("no key"); return false; }
			if (texture == null) { LogRefusalOnce("no texture"); return false; }
			if (fake.Scene == null) { LogRefusalOnce("fake has no scene"); return false; }
			// Texture mismatch BEFORE Leave: a refused join must leave the fake's existing membership untouched.
			if (_batches.TryGetValue(key, out Batch existing) && existing.Texture != texture)
			{
				LogRefusalOnce("texture mismatch within a batch");
				return false;
			}
			// Leave first: it destroys an empty batch, so it must never run on the batch created below.
			bool joiningWasBatched = fake._batched;
			Leave(fake);
			if (!_batches.TryGetValue(key, out Batch batch))
			{
				batch = new Batch { Key = key, Texture = texture, Scene = fake.Scene };
				_batches[key] = batch;
			}
			else if (batch.Scene != fake.Scene)
			{
				// Scene changed between crowds: the old entity died with its scene - never Remove (native assert);
				// members fall back to their own quads until the rebuild.
				batch.Entity = null;
				batch.Statics.Reset();
				batch.Movers.Reset();
				batch.BoundsDirty = true;
				batch.Material = null;
				batch.Scene = fake.Scene;
				batch.Dirty = true;
				batch.DirtyFromMovers = false;
				foreach (Member staleMember in batch.Members.Values)
				{
					staleMember.IncludedPair = BatchPair.None;
					FakeAgentImpostor.OnBatchLost(staleMember.Fake);
				}
				// The joining fake was removed by Leave: un-hide it too.
				if (joiningWasBatched) FakeAgentImpostor.OnBatchLost(fake);
			}
			float heading = FakeAgentHelper.ExtractYaw(frame);
			Member member = new Member
			{
				Fake = fake,
				Owner = batch,
				Origin = frame.origin,
				Heading = heading,
				Yaw = heading,
				View = 0,
				Moving = false,
				// Same formula as the individual impostors' pose clock, so a fake keeps its phase across the individual/batched boundary.
				PhaseRow = fake._walkFrameOffsetCached % FakeImpostorCache.WalkFrameCount,
				Width = width,
				Height = height,
				IncludedPair = BatchPair.None
			};
			batch.Members[fake] = member;
			fake._batchMember = member;
			batch.BoundsDirty = true;
			batch.Dirty = true;
			return true;
		}

		/// <summary>Removes the fake from its batch; its own quad must be shown again by the caller.</summary>
		internal static void Leave(FakeAgent fake)
		{
			if (fake == null || fake.ImpostorTextureKey == null) return;
			if (_batches.TryGetValue(fake.ImpostorTextureKey, out Batch batch))
			{
				if (batch.Members.TryGetValue(fake, out Member member))
				{
					batch.Members.Remove(fake);
					fake._batchMember = null;
					if (member.Moving)
					{
						batch.MovingCount--;
						batch.MoversDirty = true;
					}
					else
					{
						batch.Urgent = true;
					}
					batch.BoundsDirty = true;
					batch.Dirty = true;
				}
				if (batch.Members.Count == 0) DestroyBatch(batch);
			}
		}

		private static void DestroyBatch(Batch batch)
		{
			SafeRemove(batch.Entity);
			batch.Entity = null;
			batch.Statics.Reset();
			batch.Movers.Reset();
			batch.Material = null;
			_batches.Remove(batch.Key);
		}

		/// <summary>Removes an entity only while its scene is still alive: entities whose scene died assert natively on Remove.</summary>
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
		private static int _pruneTickCounter;
		/// <summary>Dead-member pruning is a pure safety net; it runs one batch every <see cref="PruneIntervalTicks"/> ticks.</summary>
		private const int PruneIntervalTicks = 10;

		private static void PruneDeadMembers(Batch batch)
		{
			List<FakeAgent> dead = null;
			foreach (KeyValuePair<FakeAgent, Member> entry in batch.Members)
			{
				FakeAgent fake = entry.Key;
				if (fake == null || !fake.IsValid)
				{
					(dead ??= new List<FakeAgent>()).Add(fake);
					if (entry.Value.Moving) batch.MovingCount--;
					if (fake != null) { fake._batchMember = null; FakeAgentImpostor.OnBatchLost(fake); }
					batch.Dirty = true;
				}
			}
			if (dead == null) return;
			foreach (FakeAgent fake in dead) batch.Members.Remove(fake);
			batch.BoundsDirty = true;
		}

		/// <summary>Budgeted rebuilds + camera-drift re-yaws in three lanes: urgent (static ghosts), movers 
		/// (adaptive rate under a time budget, rotating order), regular (drift / membership).</summary>
		internal static void Tick(Vec3? cameraOrigin)
		{
			if (_batches.Count == 0) return;
			int fullRebuilds = 0;
			int urgentRebuilds = 0;
			int moverRebuilds = 0;
			double moverBudgetMs = MaxMoverRebuildBudgetMs;
			_tickKeys.Clear();
			_tickKeys.AddRange(_batches.Keys);
			if (_tickCursor >= _tickKeys.Count) _tickCursor = 0;
			int startCursor = _tickCursor;
			_tickCursor = (_tickCursor + 1) % Math.Max(1, _tickKeys.Count);
			if (_pruneCursor >= _tickKeys.Count) _pruneCursor = 0;
			if (++_pruneTickCounter >= PruneIntervalTicks)
			{
				_pruneTickCounter = 0;
				if (_tickKeys.Count > 0 && _batches.TryGetValue(_tickKeys[_pruneCursor++], out Batch pruneBatch))
					PruneDeadMembers(pruneBatch);
			}
			for (int n = 0; n < _tickKeys.Count; n++)
			{
				int keyIndex = (startCursor + n) % _tickKeys.Count;
				if (!_batches.TryGetValue(_tickKeys[keyIndex], out Batch batch)) continue;
				if (batch.Members.Count == 0) { DestroyBatch(batch); continue; }
				// Finish the previous publishes first: the old slots have had a full frame and can be hidden without a blank frame.
				ProcessPending(batch);
				// Walk animation via per-MetaMesh args: a shared Y offset slides every member from its own phase row; negative plays the gait backward.
				if (batch.MovingCount > 0)
				{
					float cycleSeconds = FakeImpostorCache.GetWalkCycleSeconds(batch.Key);
					int delta = (int)(FakeAgent.TimeSeconds() / cycleSeconds * FakeImpostorCache.WalkFrameCount)
						% FakeImpostorCache.WalkFrameCount;
					float offsetW = (float)delta / FakeImpostorCache.WalkFrameCount;
					batch.Movers.A?.SetVectorArgument2(1f, 1f, 0f, offsetW);
					batch.Movers.B?.SetVectorArgument2(1f, 1f, 0f, offsetW);
				}
				if (batch.Urgent && urgentRebuilds < MaxUrgentRebuildsPerFrame)
				{
					Rebuild(batch);
					urgentRebuilds++;
					continue;
				}
				if (batch.MovingCount > 0 && !batch.Dirty && batch.MoversDirty
					&& FakeAgent.TimeSeconds() - batch.LastMoverRebuild >= FarMoverInterval(batch))
				{
					if (moverBudgetMs <= 0 || moverRebuilds >= MaxMoverRebuildsPerFrame) continue; // retry next frame
					batch.DirtyFromMovers = true;
					batch.BoundsDirty = true;
					_moverBakeWatch.Restart();
					Rebuild(batch);
					moverBudgetMs -= _moverBakeWatch.Elapsed.TotalMilliseconds;
					moverRebuilds++;
					continue;
				}
				// View refresh on camera drift; no mover-dirt guard - a drift during a march just becomes a full rebuild.
				if (cameraOrigin.HasValue)
				{
					if (batch.Dirty)
					{
						// Membership/drift dirt aims at the live camera; mover-only dirt keeps the frozen bake camera.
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
							// Cheap pre-pass: skip the rebuild when the drift selects the same views (the mesh would be identical);
							// otherwise rebase the drift anchor.
							if (AnyViewChanged(batch, cameraOrigin.Value))
							{
								batch.Dirty = true;
								batch.PendingCameraOrigin = cameraOrigin;
							}
							else
							{
								batch.BakeCameraOrigin = cameraOrigin;
							}
						}
					}
				}
				if (!batch.Urgent && batch.Dirty && fullRebuilds < MaxRebuildsPerFrame)
				{
					Rebuild(batch);
					fullRebuilds++;
				}
			}
		}

		/// <summary>Completes the previous publishes: hides the old slots and only then the members' own quads, 
		/// deferred one tick so the new slots have had a frame to become renderable.</summary>
		private static void ProcessPending(Batch batch)
		{
			CompleteSlotPending(batch, batch.Statics, BatchPair.Statics);
			CompleteSlotPending(batch, batch.Movers, BatchPair.Movers);
		}

		private static void CompleteSlotPending(Batch batch, SlotPair slots, BatchPair pair)
		{
			if (slots.PendingHide != null)
			{
				try { slots.PendingHide.SetVisibilityMask(0); }
				catch (Exception ex) { Log($"[FakeImpostorBatch] hiding the previous slot failed ({ex.Message}).", LogLevel.Debug); }
				slots.PendingHide = null;
			}
			if (slots.PendingDisplay)
			{
				slots.PendingDisplay = false;
				foreach (Member member in batch.Members.Values)
				{
					if (member.IncludedPair == pair) FakeAgentImpostor.OnBatchDisplayed(member.Fake);
				}
			}
		}

		/// <summary>Benchmark cost bisection toggle: hides/shows every batch mesh and re-marks all batches dirty.</summary>
		public static void SetHiddenForDiagnostics(bool hidden)
		{
			if (_hiddenForDiagnostics == hidden) return;
			_hiddenForDiagnostics = hidden;
			foreach (Batch batch in _batches.Values)
			{
				ApplyDiagnosticsMask(batch.Statics);
				ApplyDiagnosticsMask(batch.Movers);
				if (!hidden) batch.Dirty = true;
			}
		}

		private static void ApplyDiagnosticsMask(SlotPair slots)
		{
			if (_hiddenForDiagnostics)
			{
				slots.A?.SetVisibilityMask(0);
				slots.B?.SetVisibilityMask(0);
				return;
			}
			// Re-show ONLY the current slot: the other is the stale double-buffer slot kept masked off.
			slots.Current?.SetVisibilityMask(FakeAgentImpostor.ImpostorShadowVisibilityMask);
		}

		public static string GetDiagnostics()
		{
			int members = 0, movers = 0, dirty = 0, urgent = 0, pending = 0;
			foreach (Batch batch in _batches.Values)
			{
				members += batch.Members.Count;
				movers += batch.MovingCount;
				if (batch.Dirty) dirty++;
				if (batch.Urgent) urgent++;
				if (batch.Statics.PendingHide != null || batch.Statics.PendingDisplay
					|| batch.Movers.PendingHide != null || batch.Movers.PendingDisplay) pending++;
			}
			return $"{_batches.Count} batches/{members} impostors ({movers} moving) (dirty {dirty}, urgent {urgent}, pending {pending}), rebuilds {_rebuildCount} (urgent {_urgentRebuildCount}, mover {_moverRebuildCount})";
		}

		private static bool AnyViewChanged(Batch batch, Vec3 camera)
		{
			foreach (Member member in batch.Members.Values)
			{
				int view = FakeImpostorCache.GetViewIndex(member.Heading, member.Origin, camera);
				if (view != member.View) return true;
			}
			return false;
		}

		/// <summary>Distance-adaptive re-bake interval for the movers pair: distant movers re-bake proportionally less often 
		/// (bounded by <see cref="MoverRebuildInterval"/> and 250 ms).</summary>
		private static float FarMoverInterval(Batch batch)
		{
			float nearestDist = (float)Math.Sqrt(batch.MoverMinDistSq);
			float interval = nearestDist * 0.0008f;
			return Math.Max(Math.Min(interval, 0.25f), MoverRebuildInterval);
		}

		/// <summary>Rebuilds the batch meshes: one entity, quads in world coordinates; the entity, material and slot pairs are created once and reused. 
		/// A mover-only bake rebuilds only the movers pair and keeps the frozen bake camera.</summary>
		private static void Rebuild(Batch batch)
		{
			// Validate BEFORE clearing the flags: a return after clearing them would leave the batch permanently un-rebuildable.
			if (batch.Members.Count == 0) { DestroyBatch(batch); return; }
			if (batch.Scene == null) { LogRefusalOnce("batch scene lost"); return; }
			bool moversOnly = batch.DirtyFromMovers;
			bool wasUrgent = batch.Urgent;
			batch.Dirty = false;
			batch.Urgent = false;
			batch.DirtyFromMovers = false;
			batch.MoversDirty = false;
			batch.LastMoverRebuild = FakeAgent.TimeSeconds();
			try
			{
				// Same material recipe as the individual impostor quads, with the texture-scaler branch enabled
				// for the movers' walk args (statics carry identity args).
				if (batch.Material == null)
				{
					Material material = FakeAgentImpostor.CreateImpostorMaterial(textureScalers: true);
					material.SetTexture(Material.MBTextureType.DiffuseMap, batch.Texture);
					batch.Material = material;
				}

				// Build the replacement geometry BEFORE touching any live slot, so a builder failure leaves the previous mesh visible.
				if (!moversOnly) RebuildSlot(batch, batch.Statics, BatchPair.Statics);
				RebuildSlot(batch, batch.Movers, BatchPair.Movers);
				if (batch.BoundsDirty)
				{
					batch.Entity.RecomputeBoundingBox();
					batch.BoundsDirty = false;
				}
				_rebuildCount++;
				if (wasUrgent) _urgentRebuildCount++;
				if (moversOnly) _moverRebuildCount++;
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorBatch] rebuild of '{batch.Key}' failed ({ex.Message}) - batch members fall back to their individual quads.", LogLevel.Error);
				foreach (Member member in batch.Members.Values) FakeAgentImpostor.OnBatchLost(member.Fake);
				DestroyBatch(batch);
			}
		}

		/// <summary>Shared mesh builder; Finalize() clears its lists, so sequential reuse is safe (all bakes run on the game thread).</summary>
		private static readonly MeshBuilder _builder = new MeshBuilder();

		/// <summary>Rebuilds ONE mesh pair, then the double-buffered publish; an empty member set hides both slots. 
		/// The MetaMesh vector args are RE-APPLIED after the publish (replacing the mesh content resets them).</summary>
		private static void RebuildSlot(Batch batch, SlotPair slots, BatchPair pair)
		{
			bool statics = pair == BatchPair.Statics;
			MeshBuilder builder = _builder;
			Vec3? camera = batch.PendingCameraOrigin ?? batch.BakeCameraOrigin;
			int quads = 0;
			float nearestDistSq = float.MaxValue;
			foreach (Member member in batch.Members.Values)
			{
				// statics pass skips movers, movers pass skips statics; a member excluded from this mesh must not be hidden by its next publish either.
				if (member.Moving == statics)
				{
					if (member.IncludedPair == pair) member.IncludedPair = BatchPair.None;
					continue;
				}
				// Heading-locked quads: the quad keeps the fake's heading and snaps to the atlas view chosen for the camera
				// (rotation matches the capture's steps, or the quad presents its edge).
				int view = 0;
				if (camera.HasValue)
				{
					view = FakeImpostorCache.GetViewIndex(member.Heading, member.Origin, camera.Value);
				}
				member.Yaw = member.Heading - view * (2f * (float)Math.PI / FakeImpostorCache.ViewCount);
				member.View = view;
				// Statics bake the idle tile; movers bake their own phase row so the shared Y offset keeps phases desynced
				// (a uniform pose would lockstep the crowd).
				int poseRow = statics ? FakeImpostorCache.IdleFrame : member.PhaseRow;
				AddQuad(builder, member.Origin, member.Yaw, member.Width, member.Height, view, poseRow);
				member.IncludedPair = pair;
				quads++;
				if (!statics && camera.HasValue)
				{
					Vec3 toCam = member.Origin - camera.Value;
					toCam.z = 0f;
					float dSq = toCam.LengthSquared;
					if (dSq < nearestDistSq) nearestDistSq = dSq;
				}
			}
			if (!statics) batch.MoverMinDistSq = nearestDistSq == float.MaxValue ? 2025f : nearestDistSq;

			if (batch.Entity == null || !batch.Entity.WeakEntity.IsValid)
			{
				SafeRemove(batch.Entity);
				batch.Statics.Reset();
				batch.Movers.Reset();
				batch.BoundsDirty = true;
				batch.Entity = GameEntity.CreateEmpty(batch.Scene, true, false, false);
				batch.Entity.Name = "FakeImpostorBatch";
				batch.Entity.EntityFlags |= EntityFlags.DontSaveToScene;
				batch.Entity.SetVisibilityExcludeParents(true);
			}
			if (slots.A == null || !slots.A.IsValid)
			{
				slots.A = MetaMesh.CreateMetaMesh("FakeImpostorBatch_" + batch.Key + (statics ? "_S_A" : "_M_A"));
				batch.Entity.AddMultiMesh(slots.A);
				slots.A.SetVisibilityMask(0);
				// Identity args: the material runs the texture-scaler branch, and unset args would collapse the baked absolute UVs to a point
				// (UV' = UV * (x,y) + (z,w)).
				slots.A.SetVectorArgument2(1f, 1f, 0f, 0f);
			}
			if (slots.B == null || !slots.B.IsValid)
			{
				slots.B = MetaMesh.CreateMetaMesh("FakeImpostorBatch_" + batch.Key + (statics ? "_S_B" : "_M_B"));
				batch.Entity.AddMultiMesh(slots.B);
				slots.B.SetVisibilityMask(0);
				slots.B.SetVectorArgument2(1f, 1f, 0f, 0f);
			}
			if (quads == 0)
			{
				slots.A.SetVisibilityMask(0);
				slots.B.SetVisibilityMask(0);
				slots.PendingHide = null;
				slots.PendingDisplay = false;
				return;
			}
			Mesh mesh = builder.Finalize();
			mesh.SetMaterial(batch.Material);

			// Publish into the hidden slot; the old slot is hidden one tick LATER (engine visibility changes can lag a frame).
			MetaMesh hidden = slots.UsingB ? slots.A : slots.B;
			MetaMesh visible = slots.UsingB ? slots.B : slots.A;
			hidden.ClearMeshes();
			hidden.AddMesh(mesh);
			// Prepare GPU buffers for the slot being published; it is visible this frame, so a deferred upload must not leave the batch empty.
			hidden.PreloadForRendering();
			hidden.SetVisibilityMask(_hiddenForDiagnostics ? 0 : FakeAgentImpostor.ImpostorShadowVisibilityMask);
			if (visible.MeshCount > 0) slots.PendingHide = visible;
			else visible.SetVisibilityMask(0);
			slots.PendingDisplay = true;
			slots.UsingB = !slots.UsingB;
			// Re-apply the vector args AFTER the mesh swap (replacing the mesh content resets them).
			if (statics)
			{
				hidden.SetVectorArgument2(1f, 1f, 0f, 0f);
			}
			else
			{
				float cycleSeconds = FakeImpostorCache.GetWalkCycleSeconds(batch.Key);
				int delta = (int)(FakeAgent.TimeSeconds() / cycleSeconds * FakeImpostorCache.WalkFrameCount)
					% FakeImpostorCache.WalkFrameCount;
				float offsetW = (float)delta / FakeImpostorCache.WalkFrameCount;
				hidden.SetVectorArgument2(1f, 1f, 0f, offsetW);
				visible.SetVectorArgument2(1f, 1f, 0f, offsetW);
			}
		}

		/// <summary>The walk pose a fake's member currently displays (baked row advanced by the shared args clock); 
		/// -1 when the fake has no member record.</summary>
		internal static int GetDisplayedWalkPose(FakeAgent fake)
		{
			Member member = fake?._batchMember;
			if (member == null) return -1;
			float cycleSeconds = FakeImpostorCache.GetWalkCycleSeconds(member.Owner.Key);
			int delta = (int)(FakeAgent.TimeSeconds() / cycleSeconds * FakeImpostorCache.WalkFrameCount)
				% FakeImpostorCache.WalkFrameCount;
			return ((member.PhaseRow - delta) % FakeImpostorCache.WalkFrameCount + FakeImpostorCache.WalkFrameCount)
				% FakeImpostorCache.WalkFrameCount;
		}

		/// <summary>Flags a fake's member as moving (called from MoveTo); one urgent rebuild moves it from the statics to the movers pair.</summary>
		internal static void OnMemberStartMove(FakeAgent fake)
		{
			Member member = fake?._batchMember;
			if (member == null || member.Moving) return;
			member.Moving = true;
			member.Owner.MovingCount++;
			member.Owner.Dirty = true;
			member.Owner.Urgent = true;
		}

		/// <summary>Flags a fake's member as arrived: it re-bakes into the statics pair through the regular budget; the fake stays batched.</summary>
		internal static void OnMemberStopMove(FakeAgent fake)
		{
			Member member = fake?._batchMember;
			if (member == null || !member.Moving) return;
			member.Moving = false;
			member.Owner.MovingCount--;
			member.Owner.MoversDirty = true;
			member.Owner.Dirty = true;
			member.Owner.BoundsDirty = true;
		}

		/// <summary>Per-tick sync of a batched mover through the cached member record; the walk POSE is not synced (animated via the movers' args). 
		/// Static members are skipped.</summary>
		internal static void UpdateMovingMember(FakeAgent fake)
		{
			Member member = fake?._batchMember;
			if (member == null || !member.Moving) return;
			Batch batch = member.Owner;
			Vec3 origin = fake._frame.origin;
			if (member.Origin.x != origin.x || member.Origin.y != origin.y || member.Origin.z != origin.z)
			{
				member.Origin = origin;
				batch.MoversDirty = true;
			}
			if (fake._headingCacheDirty)
			{
				// CachedHeadingYaw recomputes and clears the flag.
				member.Heading = fake.CachedHeadingYaw;
				batch.MoversDirty = true;
			}
		}

		/// <summary>World-space quad on the ground at origin facing yaw, sampling the given view/pose tile 
		/// (same vertex layout as the individual impostor quad).</summary>
		private static void AddQuad(MeshBuilder builder, Vec3 origin, float yaw, float width, float height, int view, int pose)
		{
			FakeImpostorCache.GetTileUv(view, pose, out float uMin, out float uMax, out float vMin, out float vMax);
			float cos = (float)Math.Cos(yaw);
			float sin = (float)Math.Sin(yaw);
			// Vertex normal: a 50/50 blend of the quad's face direction and world-up (GetQuadNormal's trig inlined).
			Vec3 normal = new Vec3(-sin * 0.5f, cos * 0.5f, 0.8660254f);
			float halfWidth = width / 2f;
			// U runs from the +X corner to the -X corner: a viewer facing the quad has +X on their LEFT, else the texture reads mirrored.
			int c0 = AddCorner(builder, origin, cos, sin, normal, -halfWidth, height, uMax, vMax);
			int c1 = AddCorner(builder, origin, cos, sin, normal, halfWidth, height, uMin, vMax);
			int c2 = AddCorner(builder, origin, cos, sin, normal, halfWidth, 0f, uMin, vMin);
			int c3 = AddCorner(builder, origin, cos, sin, normal, -halfWidth, 0f, uMax, vMin);
			builder.AddFace(c0, c1, c2);
			builder.AddFace(c0, c2, c3);
		}

		private static int AddCorner(MeshBuilder builder, Vec3 origin, float cos, float sin, Vec3 normal, float x, float z, float u, float v)
		{
			Vec3 world = new Vec3(origin.x + x * cos, origin.y + x * sin, origin.z + z);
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
