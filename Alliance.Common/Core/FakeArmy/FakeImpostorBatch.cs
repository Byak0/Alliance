#if !SERVER
using System;
using System.Collections.Generic;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>Batches Lod2 impostors into merged double-buffered mesh pairs per impostor key (statics on the idle atlas, movers on the walk atlas, one draw call each);
	/// animation plays through per-MetaMesh vertical args, and our custom shader handles ground following between bakes.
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
			/// <summary>Absolute position at the last rigid movers bake; the per-frame drift check compares Origin against this + the shared offset.</summary>
			public Vec3 RigidBakedPos;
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

		/// <summary>One impostor key's batch: the merged-mesh entity, its slot pairs and its members.</summary>
		internal class Batch
		{
			public string Key;
			public Texture IdleTexture;
			public Texture WalkTexture;
			public Scene Scene;
			public Dictionary<FakeAgent, Member> Members = new Dictionary<FakeAgent, Member>();
			public GameEntity Entity;
			public Material IdleMaterial;
			public Material WalkMaterial;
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
			/// <summary>Rigid-formation mode: centroid of the moving members at the last movers bake
			/// (baked positions are absolute); the per-frame args offset = current centroid - this.
			/// Null disables the mode for the batch (next bake re-arms it).</summary>
			public Vec3? RigidCentroid;
			public Vec3 LastRigidOffset;
			public bool RigidOffsetArmed;
		}

		/// <summary>Last camera origin the simulation host published for this frame (hosts ticking fakes manually must set it too).</summary>
		public static Vec3? LastTickCameraOrigin;

		/// <summary>Rigid-formation mode (default ON, benchmark F7 toggles it OFF as a native-shader fallback):
		/// batches use the custom al_impostor_batch shader, the C# translates the movers mesh per frame
		/// through the per-Mesh vector argument (XY) and the shader aligns every vertex to the engine
		/// terrain heightmap. No re-bakes during a rigid march. Members that diverge (individual orders/speeds)
		/// fall back to the normal re-bake path per batch. OFF = pbr_metallic + normal mover re-bakes.</summary>
		public static bool RigidFormationMode = true;
		/// <summary>Per-member horizontal drift past which the batch falls back to normal re-bakes.</summary>
		private const float RigidDriftToleranceSq = 0.25f;
		/// <summary>Horizontal args offset past which a recentering bake re-arms the mode (keeps the offset inside the baked bounding box).</summary>
		private const float RigidRecenterDistanceSq = 144f;
		/// <summary>Padding of the external mesh bounds: covers the args march offset between recenters and the shader's terrain z overwrite.</summary>
		private const float RigidBoundsMargin = 30f;
		/// <summary>Editor-facing shader availability (public: the benchmark toggles the mode with it).</summary>
		public static bool RigidShaderAvailable => FakeAgentImpostor.BatchShaderAvailable;

		/// <summary>Re-evaluates every batch after a mode toggle: drops the rigid state and the cached
		/// materials (custom shader vs native fallback), so the next full bake rebuilds both pairs
		/// with the matching shader and fresh positions.</summary>
		public static void NotifyRigidModeChanged()
		{
			foreach (Batch batch in _batches.Values)
			{
				batch.RigidCentroid = null;
				batch.RigidOffsetArmed = false;
				batch.IdleMaterial = null;
				batch.WalkMaterial = null;
				batch.Dirty = true;
				batch.BoundsDirty = true;
				if (batch.MovingCount > 0) batch.MoversDirty = true;
			}
		}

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

		/// <summary>Joins the fake's impostor quad into its impostor key's batch;
		/// the own quad stays visible until a rebuilt mesh contains it. Server-side this is compiled out.</summary>
		internal static bool TryJoin(FakeAgent fake, string key, Texture idleTexture, Texture walkTexture, MatrixFrame frame, float width, float height)
		{
			if (fake == null) { LogRefusalOnce("no fake"); return false; }
			if (string.IsNullOrEmpty(key)) { LogRefusalOnce("no key"); return false; }
			if (idleTexture == null || walkTexture == null) { LogRefusalOnce("no texture"); return false; }
			if (fake.Scene == null) { LogRefusalOnce("fake has no scene"); return false; }
			// Texture mismatch BEFORE Leave: a refused join must leave the fake's existing membership untouched.
			if (_batches.TryGetValue(key, out Batch existing) && (existing.IdleTexture != idleTexture || existing.WalkTexture != walkTexture))
			{
				LogRefusalOnce("texture mismatch within a batch");
				return false;
			}
			// Leave first: it destroys an empty batch, so it must never run on the batch created below.
			bool joiningWasBatched = fake._batched;
			Leave(fake);
			if (!_batches.TryGetValue(key, out Batch batch))
			{
				batch = new Batch { Key = key, IdleTexture = idleTexture, WalkTexture = walkTexture, Scene = fake.Scene };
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
				batch.IdleMaterial = null;
				batch.WalkMaterial = null;
				batch.IdleTexture = idleTexture;
				batch.WalkTexture = walkTexture;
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
				// Same formula as the individual impostors' frame clock, so a fake keeps its phase across the individual/batched boundary.
				PhaseRow = fake._impostorFrameOffset % FakeImpostorCache.FrameCount,
				Width = width,
				Height = height,
				IncludedPair = BatchPair.None
			};
			batch.Members[fake] = member;
			fake._batchMember = member;
			batch.BoundsDirty = true;
			batch.Dirty = true;
			RebaseRigidCentroid(batch);
			return true;
		}

		/// <summary>Keeps the rendered formation continuous across membership changes (joins, leaves,
		/// tier promotions, prunes, start/stop-move): re-derives the baked centroid from the current
		/// still-marching set while preserving the offset the shader currently applies - the mesh
		/// must not move.</summary>
		private static void RebaseRigidCentroid(Batch batch)
		{
			if (!batch.RigidCentroid.HasValue) return;
			Vec3 sum = default;
			int count = 0;
			foreach (Member member in batch.Members.Values)
			{
				if (!member.Moving || !member.Fake.IsMoving) continue;
				sum += member.Origin;
				count++;
			}
			if (count == 0)
			{
				batch.RigidCentroid = null;
				batch.RigidOffsetArmed = false;
				return;
			}
			batch.RigidCentroid = sum / count - batch.LastRigidOffset;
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
					RebaseRigidCentroid(batch);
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
			batch.IdleMaterial = null;
			batch.WalkMaterial = null;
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
			RebaseRigidCentroid(batch);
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
				// Statics keep their baked random idle frame; only movers animate via the shared vertical walk offset.
				if (batch.MovingCount > 0)
					ApplyAnimationArgs(batch.Movers, AnimationOffsetW(batch));
				// Rigid-formation path: one shared translation offset in the shader replaces the per-interval
				// mover re-bakes; per-member divergence (individual orders) falls back to the normal path.
				if (batch.RigidCentroid.HasValue && batch.MovingCount > 0)
				{
					UpdateRigidFormation(batch);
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

		/// <summary>Walk frames elapsed on a key's animation clock.</summary>
		private static int AnimationFrameDelta(string key)
		{
			float cycleSeconds = FakeImpostorCache.GetWalkCycleSeconds(key);
			return (int)(FakeAgent.TimeSeconds() / cycleSeconds * FakeImpostorCache.FrameCount) % FakeImpostorCache.FrameCount;
		}

		/// <summary>Vertical texture-scaler offset that advances every mover from its baked phase row through the walk animation.</summary>
		private static float AnimationOffsetW(Batch batch) =>
			(float)AnimationFrameDelta(batch.Key) / FakeImpostorCache.FrameCount;

		private static void ApplyAnimationArgs(SlotPair slots, float offsetW)
		{
			slots.A?.SetVectorArgument2(1f, 1f, 0f, offsetW);
			slots.B?.SetVectorArgument2(1f, 1f, 0f, offsetW);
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

		/// <summary>Rigid-formation per-frame update: computes the still-marching members' centroid
		/// and pushes the translation-since-bake offset into the per-Mesh args (XY; the same value
		/// rides the slot Frame) and as the shader's z-sampling displacement. Either recenters
		/// (offset outgrew the baked bounding box) or falls back to normal re-bakes when a member
		/// diverges from the shared translation.</summary>
		private static void UpdateRigidFormation(Batch batch)
		{
			Vec3 sum = default;
			int count = 0;
			foreach (Member member in batch.Members.Values)
			{
				// Arrived members (destination consumed, settle pending) are future statics: they
				// neither advance the formation nor diverge from it - counting them froze the
				// centroid while the offset grew, faking drift bursts after every march.
				if (!member.Moving || !member.Fake.IsMoving) continue;
				sum += member.Origin;
				count++;
			}
			if (count == 0)
			{
				batch.RigidCentroid = null;
				return;
			}
			Vec3 offset = sum / count - batch.RigidCentroid.Value;
			offset.z = 0f; // Z is the shader's job (heightmap per vertex) - the offset is horizontal only.
			float maxDriftSq = 0f;
			foreach (Member member in batch.Members.Values)
			{
				if (!member.Moving || !member.Fake.IsMoving) continue;
				Vec3 drift = member.Origin - (member.RigidBakedPos + offset);
				drift.z = 0f; // Z deviation is terrain shape, not formation divergence - never triggers the fallback.
				float dSq = drift.LengthSquared;
				if (dSq > maxDriftSq) maxDriftSq = dSq;
			}
			if (maxDriftSq > RigidDriftToleranceSq)
			{
				Member worst = null;
				foreach (Member member in batch.Members.Values)
				{
					if (!member.Moving || !member.Fake.IsMoving) continue;
					Vec3 drift = member.Origin - (member.RigidBakedPos + offset);
					drift.z = 0f;
					if (drift.LengthSquared > maxDriftSq - 0.0001f) worst = member;
				}
				Log($"[FakeImpostorBatch] DRIFT-FALLBACK '{batch.Key}': '{(worst?.Fake.Name ?? "?")}' diverged {(float)Math.Sqrt(maxDriftSq):0.00} m (origin {worst.Origin}, baked {worst.RigidBakedPos}, offset {offset}, moving {worst.Fake.IsMoving}, remaining {worst.Fake._moveRemainingDistance:0.0}, settle {worst.Fake._settlePending}, batched {worst.Fake._batched}) - rigid mode dropped.", LogLevel.Debug);
				batch.RigidCentroid = null;
				batch.MoversDirty = true;
				return;
			}
			batch.LastRigidOffset = offset;
			batch.RigidOffsetArmed = true;
			// XY march via the C# slot frame (the shader is a pure z-aligner). The same offset
			// rides the args as the shader's z-sampling displacement. During the publish window
			// the old slot still renders with its own frame/args - rewriting them would ghost-
			// jump it for one frame.
			if (!batch.Movers.PendingDisplay)
			{
				MatrixFrame translation = MatrixFrame.Identity;
				translation.origin = new Vec3(offset.x, offset.y, 0f);
				batch.Movers.A.Frame = translation;
				batch.Movers.B.Frame = translation;
				batch.Movers.A?.SetVectorArgument(offset.x, offset.y, 0f, 1f);
				batch.Movers.B?.SetVectorArgument(offset.x, offset.y, 0f, 1f);
			}
			// Recenter trigger: the offset must stay inside the bounding box baked at the last bake
			// (the engine culls the entity by it). Recenter bakes are seamless with the stateless z.
			if (offset.x * offset.x + offset.y * offset.y > RigidRecenterDistanceSq) batch.MoversDirty = true;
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

		/// <summary>Per-pair material on the batch shader family (or pbr_metallic fallback), bound to that pair's animation atlas.</summary>
		private static Material EnsureBatchMaterial(Batch batch, BatchPair pair)
		{
			Material material = pair == BatchPair.Statics ? batch.IdleMaterial : batch.WalkMaterial;
			if (material != null) return material;
			material = FakeAgentImpostor.CreateImpostorMaterial(batchShader: RigidFormationMode);
			material.SetTexture(Material.MBTextureType.DiffuseMap, pair == BatchPair.Statics ? batch.IdleTexture : batch.WalkTexture);
			if (pair == BatchPair.Statics) batch.IdleMaterial = material;
			else batch.WalkMaterial = material;
			return material;
		}

		/// <summary>Rebuilds ONE mesh pair, then the double-buffered publish; an empty member set hides both slots. 
		/// The MetaMesh vector args are RE-APPLIED after the publish (replacing the mesh content resets them).</summary>
		private static void RebuildSlot(Batch batch, SlotPair slots, BatchPair pair)
		{
			bool statics = pair == BatchPair.Statics;
			MeshBuilder builder = _builder;
			Vec3? camera = batch.PendingCameraOrigin ?? batch.BakeCameraOrigin;
			int quads = 0;
			float nearestDistSq = float.MaxValue;
			// Bounds of the baked quads, padded for the GPU-side displacement (the args march
			// offset and the shader z overwrite): the engine culls the mesh by these bounds, and
			// displaced vertices outside them make the whole crowd vanish (the historic "LOD2
			// disappear during the march").
			Vec3 boundsMin = new Vec3(float.MaxValue, float.MaxValue, float.MaxValue);
			Vec3 boundsMax = new Vec3(float.MinValue, float.MinValue, float.MinValue);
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
				// Movers bake their own walk phase row so the shared vertical offset keeps phases desynced;
				// statics use the idle atlas's single frame.
				int poseRow = statics ? 0 : member.PhaseRow;
				// Rigid movers bake ON the terrain (sane culling bounds) and carry the height above
				// terrain in the vertex color - the shader computes the z from the heightmap per
				// frame (stateless; see the functions file).
				Vec3 bakeOrigin = member.Origin;
				uint bottomColor = 0xFFFFFFFF, topColor = 0xFFFFFFFF;
				if (!statics && RigidFormationMode && FakeAgentImpostor.BatchShaderAvailable)
				{
					GetRigidQuadColors(member.Height, out bottomColor, out topColor);
					if (batch.Scene != null && batch.Scene.HasTerrainHeightmap)
					{
						try { batch.Scene.GetTerrainHeightAndNormal(bakeOrigin.AsVec2, out float groundZ, out _); bakeOrigin.z = groundZ; }
						catch { }
					}
				}
				AddQuad(builder, bakeOrigin, member.Yaw, member.Width, member.Height, view, poseRow, statics ? ImpostorAnimation.Idle : ImpostorAnimation.Walk, bottomColor, topColor);
				Vec3 half = new Vec3(member.Width * 0.5f + RigidBoundsMargin, 0f, RigidBoundsMargin);
				boundsMin = Vec3.Vec3Min(boundsMin, bakeOrigin - half - new Vec3(0f, member.Height + RigidBoundsMargin, 0f));
				boundsMax = Vec3.Vec3Max(boundsMax, bakeOrigin + half + new Vec3(0f, member.Height + RigidBoundsMargin, 0f));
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
				// (UV' = UV * (x,y) + (z,w)). Vector argument 1 (the rigid-formation offset) MUST be zeroed too: a fresh MetaMesh's
				// default is non-zero and would enable the shader's height correction on slots it must not touch (the statics).
				slots.A.SetVectorArgument2(1f, 1f, 0f, 0f);
				slots.A.SetVectorArgument(0f, 0f, 0f, 0f);
			}
			if (slots.B == null || !slots.B.IsValid)
			{
				slots.B = MetaMesh.CreateMetaMesh("FakeImpostorBatch_" + batch.Key + (statics ? "_S_B" : "_M_B"));
				batch.Entity.AddMultiMesh(slots.B);
				slots.B.SetVisibilityMask(0);
				slots.B.SetVectorArgument2(1f, 1f, 0f, 0f);
				slots.B.SetVectorArgument(0f, 0f, 0f, 0f);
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
			mesh.SetMaterial(EnsureBatchMaterial(batch, pair));
			// Padded external bounds: the GPU displaces vertices (march offset, terrain z), the
			// engine culls by the CPU-side box - without the margin the displaced crowd vanishes
			// whenever the baked box leaves the frustum.
			Vec3 margin = new Vec3(RigidBoundsMargin, RigidBoundsMargin, RigidBoundsMargin);
			BoundingBox bounds = new BoundingBox(boundsMin - margin);
			bounds.RelaxMinMaxWithPoint(boundsMax + margin);
			bounds.RecomputeRadius();
			mesh.SetExternalBoundingBox(bounds);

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
			float animationOffsetW = statics ? 0f : AnimationOffsetW(batch);
			hidden.SetVectorArgument2(1f, 1f, 0f, animationOffsetW);
			visible.SetVectorArgument2(1f, 1f, 0f, animationOffsetW);
			if (statics)
			{
				// The statics slots must NEVER carry the rigid-formation offset: their baked z is
				// absolute, and a non-zero enable flag (the fresh MetaMesh default is NOT zero) would
				// run the height correction on them with the white vertex color as grid UV.
				hidden.SetVectorArgument(0f, 0f, 0f, 0f);
				visible.SetVectorArgument(0f, 0f, 0f, 0f);
			}
			else
			{
				// The baked positions are current at publish time, so the rigid offset restarts at zero;
				// re-arm the mode here (every movers bake re-arms it; drift/recentering temporarily drop it).
				if (RigidFormationMode && FakeAgentImpostor.BatchShaderAvailable && batch.MovingCount > 0)
				{
					Vec3 sum = default;
					int count = 0;
					foreach (Member member in batch.Members.Values)
					{
						// Same population as UpdateRigidFormation: still-marching members only.
						if (!member.Moving || !member.Fake.IsMoving) continue;
						sum += member.Origin;
						member.RigidBakedPos = member.Origin;
						count++;
					}
					batch.RigidCentroid = count > 0 ? sum / count : null;
					batch.RigidOffsetArmed = false;
					// Fresh bake at current positions: identity frame and zero offset on the NEW
					// slot only. The OLD slot still renders for one tick with its own frame and
					// args - resetting them here would ghost-jump it backwards for a frame.
					MatrixFrame identity = MatrixFrame.Identity;
					hidden.Frame = identity;
					hidden.SetVectorArgument(0f, 0f, 0f, 1f);
				}
				else
				{
					// Non-rigid bake (native fallback or batch fully settled): reset the frame and clear
					// the enable flag on the NEW slot (the bake is absolute); the old slot keeps its own state.
					hidden.Frame = MatrixFrame.Identity;
					hidden.SetVectorArgument(0f, 0f, 0f, 0f);
				}
			}
		}

		/// <summary>The walk frame a fake's member currently displays (baked row advanced by the shared args clock);
		/// -1 when the fake has no member record.</summary>
		internal static int GetDisplayedWalkPose(FakeAgent fake)
		{
			Member member = fake?._batchMember;
			if (member == null) return -1;
			int delta = AnimationFrameDelta(member.Owner.Key);
			return ((member.PhaseRow - delta) % FakeImpostorCache.FrameCount + FakeImpostorCache.FrameCount)
				% FakeImpostorCache.FrameCount;
		}

		/// <summary>Flags a fake's member as moving (called from MoveTo); one urgent rebuild moves it from the statics to the movers pair.</summary>
		internal static void OnMemberStartMove(FakeAgent fake)
		{
			Member member = fake?._batchMember;
			if (member == null || member.Moving) return;
			member.Moving = true;
			// Mid-march joins (e.g. a texture arriving during a formation's march) would otherwise
			// carry a zero baked position: the whole join position counts as drift, the batch
			// falls back and the args freeze - one visible step per late joiner.
			member.RigidBakedPos = member.Origin;
			member.Owner.MovingCount++;
			member.Owner.Dirty = true;
			member.Owner.Urgent = true;
			RebaseRigidCentroid(member.Owner);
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
			RebaseRigidCentroid(member.Owner);
		}

		/// <summary>Per-tick sync of a batched mover through the cached member record; the walk POSE is not synced (animated via the movers' args). 
		/// Static members are skipped. In rigid-formation mode position changes do not dirty the batch (the shader offset carries them).</summary>
		internal static void UpdateMovingMember(FakeAgent fake)
		{
			Member member = fake?._batchMember;
			if (member == null || !member.Moving) return;
			Batch batch = member.Owner;
			Vec3 origin = fake._frame.origin;
			if (member.Origin.x != origin.x || member.Origin.y != origin.y || member.Origin.z != origin.z)
			{
				member.Origin = origin;
				if (!batch.RigidCentroid.HasValue) batch.MoversDirty = true;
			}
			if (fake._headingCacheDirty)
			{
				// CachedHeadingYaw recomputes and clears the flag.
				member.Heading = fake.CachedHeadingYaw;
				batch.MoversDirty = true;
			}
		}

		/// <summary>World-space quad on the ground at origin facing yaw, sampling the given view/pose tile 
		/// (same vertex layout as the individual impostor quad). For rigid movers the vertex color
		/// carries the height-above-terrain the shader adds to the heightmap: r = 0 bottom / 255 top,
		/// g = quad height in 1/50 m units; anything else renders the baked z untouched.</summary>
		private static void AddQuad(MeshBuilder builder, Vec3 origin, float yaw, float width, float height, int view, int pose, ImpostorAnimation animation, uint vertexColor, uint topVertexColor = 0xFFFFFFFF)
		{
			FakeImpostorCache.GetTileUv(view, pose, animation, out float uMin, out float uMax, out float vMin, out float vMax);
			float cos = (float)Math.Cos(yaw);
			float sin = (float)Math.Sin(yaw);
			// Vertex normal: a 50/50 blend of the quad's face direction and world-up (GetQuadNormal's trig inlined).
			Vec3 normal = new Vec3(-sin * 0.5f, cos * 0.5f, 0.8660254f);
			float halfWidth = width / 2f;
			// U runs from the +X corner to the -X corner: a viewer facing the quad has +X on their LEFT, else the texture reads mirrored.
			int c0 = AddCorner(builder, origin, cos, sin, normal, -halfWidth, height, uMax, vMax, topVertexColor);
			int c1 = AddCorner(builder, origin, cos, sin, normal, halfWidth, height, uMin, vMax, topVertexColor);
			int c2 = AddCorner(builder, origin, cos, sin, normal, halfWidth, 0f, uMin, vMin, vertexColor);
			int c3 = AddCorner(builder, origin, cos, sin, normal, -halfWidth, 0f, uMax, vMin, vertexColor);
			builder.AddFace(c0, c1, c2);
			builder.AddFace(c0, c2, c3);
		}

		/// <summary>Rigid mover vertex colors: r = 0 bottom / 255 top, g = height in 1/50 m units
		/// (2 cm resolution over ~5 m); b/a stay opaque. The shader reads these channels directly
		/// (vertex color = .bgra swizzle of the packed uint, color.r = byte0, color.g = byte1).</summary>
		private static void GetRigidQuadColors(float height, out uint bottomColor, out uint topColor)
		{
			byte heightByte = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(height * 50f)));
			bottomColor = 0xFF000000u | 0x00FF0000u | ((uint)heightByte << 8);
			topColor = bottomColor | 0xFFu;
		}

		private static int AddCorner(MeshBuilder builder, Vec3 origin, float cos, float sin, Vec3 normal, float x, float z, float u, float v, uint vertexColor)
		{
			Vec3 world = new Vec3(origin.x + x * cos, origin.y + x * sin, origin.z + z);
			return builder.AddFaceCorner(world, normal, new Vec2(u, v), vertexColor);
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
