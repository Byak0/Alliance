using System;
using System.Collections.Generic;
using Alliance.Common.Core.Utils;
using TaleWorlds.Library;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>
	/// Automatic distance-based tier selection for fakes that opted in (AutoTier):
	/// Lod0 (FaceGen body) for the closest fakes, Lod1 in the mid bubble, Lod2 elsewhere.
	/// Budgets bound the expensive tiers; enter/exit radii provide hysteresis. Scans are
	/// throttled and the resulting switches are applied a little each frame under a small
	/// time budget, so expensive skeleton swaps never bunch into one visible frame drop.
	/// </summary>
	public static class FakeAgentTierManager
	{
		// Lod2 far away, Lod1 in the mid bubble, Lod0 (FaceGen body) for the closest fakes once
		// it is stable in live missions. Budgets bound the expensive tiers; everyone else stays
		// a billboard. Enter/exit radii provide hysteresis so boundary fakes do not oscillate.
		private const float Lod0EnterDistance = 18f;
		private const float Lod0ExitDistance = 26f;
		public const float Lod1EnterDistance = 40f;
		private const float Lod1ExitDistance = 55f;
		/// <summary>Hard LOD1 cap: skeleton fakes are far cheaper than impostor rebuilds but
		/// still cost memory/draw data - the promotion budget never exceeds this count.</summary>
		private const int MaxLod1Fakes = 512;
		/// <summary>How often the candidate set is re-scanned. The actual tier switches are
		/// spread over frames by a small time budget (see <see cref="TierApplyBudgetMs"/>), so a
		/// scan enqueues work instead of creating all its skeletons in one frame.</summary>
		private const float TierScanInterval = 0.15f;
		/// <summary>Promotions/demotions a single scan may enqueue. The queue drains at a
		/// frame-paced budget, so these are burst limits, not per-frame costs.</summary>
		private const int MaxTierPromotionsPerScan = 192;
		/// <summary>Lod1 demotions are processed before promotions, with their own cap.</summary>
		private const int MaxLod1DemotionsPerScan = 192;
		private const int MaxLod1SwapsPerScan = 64;
		/// <summary>Billboards outside this camera cone (≈ ±60°) never promote to Lod1.</summary>
		public const float MinPromoteAlignment = 0.5f;
		/// <summary>In-radius Lod1 fakes BEHIND the camera (alignment below this) hold slots
		/// donatable to a promotion - the demand-driven slot release (no proactive churn).</summary>
		public const float BehindReleaseAlignment = 0.25f;
		/// <summary>Per-frame time allowed for applying queued tier switches (skeleton creation
		/// costs a fraction of a millisecond each): keeps switches off one frame instead of a
		/// periodic burst.</summary>
		private const float TierApplyBudgetMs = 3f;
		/// <summary>Lod0 still trips FaceGen asserts inside live missions - the automatic
		/// manager keeps the closest fakes at Lod1 until that is resolved.</summary>
		internal static bool AutoLod0Enabled = false;
		/// <summary>When a Lod0 switch degrades to Lod1 (budget full, FaceGen refused), scans
		/// must stop re-enqueueing Lod0 for that fake: the refusal would repeat forever and
		/// every scan would destroy/rebuild its Lod1 skeleton. Cooldown in scans; after it
		/// expires the fake may try Lod0 again (budget space may have freed).</summary>
		private const int Lod0RefusalCooldownScans = 20;
		private static readonly Dictionary<FakeAgent, int> _lod0RefusalCooldown = new Dictionary<FakeAgent, int>();
		private static float _tierScanCooldown;
		private static bool _autoTierDiagnosticLogged;

		/// <summary>A tier change found by a scan, waiting for its frame-budget slice. Mutable so
		/// a later scan can update the target while it is still queued (never two entries for
		/// the same fake).</summary>
		private sealed class PendingTierChange
		{
			public FakeAgent Fake;
			public FakeAgent.FakeAgentTier Target;
		}

		private static readonly Queue<PendingTierChange> _pendingTierChanges = new Queue<PendingTierChange>();
		private static readonly Dictionary<FakeAgent, PendingTierChange> _pendingTierChangesByFake = new Dictionary<FakeAgent, PendingTierChange>();
		/// <summary>Reused candidate buffer for the tier scan (avoids per-scan allocations).</summary>
		private static readonly List<(float DistanceSq, FakeAgent Fake)> _tierCandidates = new List<(float, FakeAgent)>();
		// Reused exchange buffers: donors available for a swap this scan, and donors already
		// queued back to Lod2 (skipped by the rest of the promotion loop).
		private static readonly List<FakeAgent> _lod1SwapDonors = new List<FakeAgent>();
		private static readonly HashSet<FakeAgent> _lod1SwappedOut = new HashSet<FakeAgent>();
		private static readonly System.Diagnostics.Stopwatch _tierApplyWatch = new System.Diagnostics.Stopwatch();

		// Camera state of the last UpdateTiers call: pending switches are revalidated against
		// it right before they are applied, so a target computed near the camera in front is
		// dropped once the player moved/turned away (the queue can never apply stale work).
		private static Vec3 _lastCameraOrigin;
		private static Vec3 _lastCameraForward;
		private static bool _lastViewPriority;

		private static bool IsPinnedToLod1(FakeAgent fake)
		{
			return fake._character.HasClassType(AgentExtensions.ClassType.Hero)
				|| fake._character.HasClassType(AgentExtensions.ClassType.BannerBearer);
		}

		/// <summary>Filters a queued switch against the CURRENT camera: promotions computed
		/// near the camera are dropped once the player moved/turned away, demotions once the
		/// fake is near and in view again. Dropped switches are re-decided by the next scan.</summary>
		private static bool IsSwitchStillRelevant(FakeAgent fake, FakeAgent.FakeAgentTier target)
		{
			if (IsPinnedToLod1(fake)) return target != FakeAgent.FakeAgentTier.Lod2Impostor;
			Vec3 delta = fake._frame.origin - _lastCameraOrigin;
			float distanceSq = delta.LengthSquared;
			bool alignmentKnown = false;
			float alignment = 1f;
			if (_lastViewPriority)
			{
				Vec3 horizontal = delta;
				horizontal.z = 0f;
				float horizontalDist = horizontal.Length;
				if (horizontalDist > 0.001f)
				{
					alignment = (horizontal.x * _lastCameraForward.x + horizontal.y * _lastCameraForward.y) / horizontalDist;
					alignmentKnown = true;
				}
			}
			if (target == FakeAgent.FakeAgentTier.Lod1SimpleSkeleton)
			{
				if (distanceSq > Lod1EnterDistance * Lod1EnterDistance * 1.5625f) return false;
				return !alignmentKnown || alignment >= MinPromoteAlignment;
			}
			// Demotion: still wanted when the fake left the bubble or is behind the camera.
			if (distanceSq >= Lod1ExitDistance * Lod1ExitDistance * 0.5625f) return true;
			return alignmentKnown && alignment < BehindReleaseAlignment;
		}

		/// <summary>Queued tier switches still waiting for a frame slice (perf diagnostics).</summary>
		public static int PendingTierChangeCount => _pendingTierChanges.Count;

		/// <summary>Drops queued switches (e.g. the owner toggled automatic LOD off): applying
		/// an old target after a deliberate freeze would switch fakes behind the owner's back.</summary>
		public static void CancelPendingTierChanges()
		{
			_pendingTierChanges.Clear();
			_pendingTierChangesByFake.Clear();
			_tierScanCooldown = 0f;
		}

		/// <summary>Adds/updates a queued switch. Callers still run the scan's budget logic;
		/// this only deduplicates the fake and keeps the queue order (demotions first).</summary>
		private static void EnqueueTierChange(FakeAgent fake, FakeAgent.FakeAgentTier target)
		{
			if (fake == null || target == fake._tier) return;
			if (_pendingTierChangesByFake.TryGetValue(fake, out PendingTierChange pending))
			{
				pending.Target = target;
				return;
			}
			pending = new PendingTierChange { Fake = fake, Target = target };
			_pendingTierChangesByFake[fake] = pending;
			_pendingTierChanges.Enqueue(pending);
		}

		/// <summary>Applies queued switches for at most <see cref="TierApplyBudgetMs"/> per
		/// frame. Called every frame, including frames where no new scan is due.</summary>
		private static void ApplyPendingTierChanges()
		{
			if (_pendingTierChanges.Count == 0) return;
			_tierApplyWatch.Restart();
			while (_pendingTierChanges.Count > 0)
			{
				if (_tierApplyWatch.Elapsed.TotalMilliseconds >= TierApplyBudgetMs) break;
				PendingTierChange pending = _pendingTierChanges.Dequeue();
				_pendingTierChangesByFake.Remove(pending.Fake);
				FakeAgent fake = pending.Fake;
				// The owner may have despawned/frozen the fake while it sat in the queue.
				if (fake == null || !fake.IsValid || fake._character == null || !fake.AutoTier)
				{
					if (fake != null) _lod0RefusalCooldown.Remove(fake);
					continue;
				}
				if (fake._tier == pending.Target) continue;
				if (!IsSwitchStillRelevant(fake, pending.Target)) continue;
				fake.SetTier(pending.Target);
				// Record a refused Lod0 (SetTier degraded to Lod1) so the next scans stop
				// chasing it (see Lod0RefusalCooldownScans).
				if (pending.Target == FakeAgent.FakeAgentTier.Lod0FullVisuals && fake._tier != FakeAgent.FakeAgentTier.Lod0FullVisuals)
					_lod0RefusalCooldown[fake] = Lod0RefusalCooldownScans;
			}
		}

		/// <summary>Distance-based automatic tier selection for fakes that opted in
		/// (<see cref="AutoTier"/>). An explicit list confines the update to those fakes
		/// (benchmark / external owners); the global registry is used when null. Scans are
		/// throttled; the resulting switches are applied a little each frame under a small time
		/// budget, so callers may invoke it every frame and expensive skeleton swaps never bunch
		/// into one visible frame drop. <paramref name="cameraForward"/> enables view priority:
		/// fakes in front of the camera are promoted first.</summary>
		public static void UpdateTiers(float dt, Vec3? cameraOrigin, IReadOnlyList<FakeAgent> fakes = null, Vec3? cameraForward = null)
		{
#if SERVER
			// No rendering tiers server-side - the manager would churn Lod2->Lod1 rebuilds.
			return;
#else
			if (!cameraOrigin.HasValue) return;
			_lastCameraOrigin = cameraOrigin.Value;
			_lastViewPriority = cameraForward.HasValue && cameraForward.Value.LengthSquared > 0.001f;
			if (_lastViewPriority)
			{
				_lastCameraForward = cameraForward.Value;
				_lastCameraForward.z = 0f;
				_lastCameraForward = _lastCameraForward.NormalizedCopy();
			}
			_tierScanCooldown -= dt;
			// Draining and scanning run concurrently: a fresh scan only UPDATES the pending
			// targets (EnqueueTierChange rewrites them), which keeps the queue in sync with
			// the camera instead of applying stale far-away decisions.
			ApplyPendingTierChanges();
			if (_tierScanCooldown > 0f) return;
			_tierScanCooldown = TierScanInterval;

			// Drop cooldown entries for fakes that no longer exist or left automatic LOD.
			if (_lod0RefusalCooldown.Count > 0)
			{
				List<FakeAgent> staleCooldowns = null;
				foreach (KeyValuePair<FakeAgent, int> entry in _lod0RefusalCooldown)
				{
					FakeAgent fake = entry.Key;
					if (fake == null || !fake.IsValid || !fake.AutoTier)
						(staleCooldowns ?? (staleCooldowns = new List<FakeAgent>())).Add(fake);
				}
				if (staleCooldowns != null)
					foreach (FakeAgent fake in staleCooldowns) _lod0RefusalCooldown.Remove(fake);
			}

			if (!_autoTierDiagnosticLogged)
			{
				_autoTierDiagnosticLogged = true;
				Log($"[FakeAgent] automatic LOD active: Lod0 < {Lod0EnterDistance:0}m ({(AutoLod0Enabled ? "enabled" : "disabled - FaceGen unstable")}), Lod1 < {Lod1EnterDistance:0}m (max {MaxLod1Fakes}), rest Lod2.", LogLevel.Warning);
			}

			// Collect the fakes close enough to matter (plus any already-promoted fake that
			// must be demoted when it leaves the bubble), nearest first. The list is reused:
			// allocating ~10k tuples every scan was a periodic GC/alloc spike of its own.
			Vec3 forward = Vec3.Zero;
			bool viewPriority = cameraForward.HasValue && cameraForward.Value.LengthSquared > 0.001f;
			if (viewPriority)
			{
				forward = cameraForward.Value;
				forward.z = 0f;
				forward = forward.NormalizedCopy();
			}
			List<(float DistanceSq, FakeAgent Fake)> candidates = _tierCandidates;
			candidates.Clear();
			_lod1SwappedOut.Clear();
			IReadOnlyList<FakeAgent> source = fakes ?? FakeAgent._activeAgents;
			for (int i = 0; i < source.Count; i++)
			{
				FakeAgent fake = source[i];
				if (fake == null || fake._character == null || !fake.IsValid) continue;
				// Opt-in only: explicit tier choices (cinematic extras, UI previews, the
				// benchmark's A/B lines) must never be switched behind their owner's back.
				if (!fake.AutoTier) continue;
				Vec3 delta = fake._frame.origin - cameraOrigin.Value;
				float distanceSq = delta.LengthSquared;
				if (distanceSq > Lod1ExitDistance * Lod1ExitDistance && fake._tier == FakeAgent.FakeAgentTier.Lod2Impostor) continue;
				candidates.Add((distanceSq, fake));
			}
			candidates.Sort((a, b) => a.DistanceSq.CompareTo(b.DistanceSq));

			// Demote Lod1 fakes that left their exit radius. Fakes BEHIND the camera are NOT
			// proactively demoted: they donate their slot on demand (see the swap donors
			// below), so the churn stops once the player stops. Pinned fakes never demote.
			int demotions = 0;
			for (int i = candidates.Count - 1; i >= 0 && demotions < MaxLod1DemotionsPerScan; i--)
			{
				FakeAgent fake = candidates[i].Fake;
				if (fake._tier != FakeAgent.FakeAgentTier.Lod1SimpleSkeleton) continue;
				if (IsPinnedToLod1(fake)) continue;
				if (candidates[i].DistanceSq <= Lod1ExitDistance * Lod1ExitDistance) continue;
				EnqueueTierChange(fake, FakeAgent.FakeAgentTier.Lod2Impostor);
				demotions++;
			}

			int lod0Budget = AutoLod0Enabled ? FakeAgent.MaxLod0Fakes : 0;
			// Promotions only: the budget accounts for the current Lod1 population and
			// promotions stop once exhausted (demotions are radius-driven only, see above).
			int lod1Count = 0;
			for (int i = 0; i < candidates.Count; i++)
				if (candidates[i].Fake._tier == FakeAgent.FakeAgentTier.Lod1SimpleSkeleton && !IsPinnedToLod1(candidates[i].Fake)) lod1Count++;
			// Fakes still LOD2 in tier but already queued for promotion consume budget too,
			// otherwise a rescan while the queue drains would over-enqueue past the cap.
			foreach (PendingTierChange pending in _pendingTierChangesByFake.Values)
				if (pending.Target == FakeAgent.FakeAgentTier.Lod1SimpleSkeleton
					&& pending.Fake._tier == FakeAgent.FakeAgentTier.Lod2Impostor
					&& !IsPinnedToLod1(pending.Fake))
					lod1Count++;
			int lod1Budget = Math.Max(0, MaxLod1Fakes - lod1Count);
			// Budget-exhausted exchanges: in-radius Lod1 fakes BEHIND the camera donate their
			// slot to a promotion (one demotion per promotion - the only way the ring follows
			// the camera once the budget is full).
			_lod1SwapDonors.Clear();
			if (lod1Budget == 0)
			{
				for (int i = candidates.Count - 1; i >= 0; i--)
				{
					FakeAgent fake = candidates[i].Fake;
					if (fake._tier != FakeAgent.FakeAgentTier.Lod1SimpleSkeleton) continue;
					if (IsPinnedToLod1(fake)) continue;
					if (_pendingTierChangesByFake.ContainsKey(fake)) continue;
					if (viewPriority)
					{
						Vec3 delta = fake._frame.origin - cameraOrigin.Value;
						delta.z = 0f;
						float horizontalDist = delta.Length;
						float alignment = horizontalDist > 0.001f
							? (delta.x * forward.x + delta.y * forward.y) / horizontalDist
							: 1f;
						if (alignment >= BehindReleaseAlignment) continue;
					}
					_lod1SwapDonors.Add(fake);
				}
			}
			int swaps = 0;
			int promotions = 0;
			for (int i = 0; i < candidates.Count; i++)
			{
				FakeAgent fake = candidates[i].Fake;
				if (_lod1SwappedOut.Remove(fake)) continue;
				float distance = (float)Math.Sqrt(candidates[i].DistanceSq);
				FakeAgent.FakeAgentTier current = fake._tier;
				float lod0Radius = current == FakeAgent.FakeAgentTier.Lod0FullVisuals ? Lod0ExitDistance : Lod0EnterDistance;
				float lod1Radius = current == FakeAgent.FakeAgentTier.Lod1SimpleSkeleton ? Lod1ExitDistance : Lod1EnterDistance;
				// View gate: billboards only promote inside the camera cone. Skeletons are
				// unaffected (hysteresis keeps them until their exit radius).
				bool inFront = true;
				if (viewPriority && current == FakeAgent.FakeAgentTier.Lod2Impostor)
				{
					Vec3 horizontal = fake._frame.origin - cameraOrigin.Value;
					horizontal.z = 0f;
					float horizontalDist = horizontal.Length;
					float alignment = horizontalDist > 0.001f
						? (horizontal.x * forward.x + horizontal.y * forward.y) / horizontalDist
						: 1f;
					inFront = alignment >= MinPromoteAlignment;
				}
				FakeAgent.FakeAgentTier target;
				if (IsPinnedToLod1(fake))
				{
					// Heroes/banner bearers are skeletons at any distance: they never become
					// impostors (no baked atlas) and stay out of the Lod1 budget.
					target = FakeAgent.FakeAgentTier.Lod1SimpleSkeleton;
				}
				else if (lod0Budget > 0 && distance <= lod0Radius)
				{
					target = FakeAgent.FakeAgentTier.Lod0FullVisuals;
					lod0Budget--;
				}
				// An in-radius Lod1 keeps its tier even with an exhausted budget - demoting it
				// to hold the cap ping-pongs boundary fakes (next scan re-promotes them).
				else if (distance <= lod1Radius && (current == FakeAgent.FakeAgentTier.Lod1SimpleSkeleton || (inFront && lod1Budget > 0)))
				{
					target = FakeAgent.FakeAgentTier.Lod1SimpleSkeleton;
					if (current != FakeAgent.FakeAgentTier.Lod1SimpleSkeleton) lod1Budget--;
				}
				else if (inFront
					&& current == FakeAgent.FakeAgentTier.Lod2Impostor
					&& distance <= Lod1EnterDistance
					&& swaps < MaxLod1SwapsPerScan
					&& _lod1SwapDonors.Count > 0)
				{
					// One-for-one exchange with a far donor: the near billboard becomes the
					// skeleton, the donor is queued back to Lod2.
					FakeAgent donor = _lod1SwapDonors[_lod1SwapDonors.Count - 1];
					_lod1SwapDonors.RemoveAt(_lod1SwapDonors.Count - 1);
					_lod1SwappedOut.Add(donor);
					EnqueueTierChange(donor, FakeAgent.FakeAgentTier.Lod2Impostor);
					target = FakeAgent.FakeAgentTier.Lod1SimpleSkeleton;
					swaps++;
				}
				else
				{
					target = FakeAgent.FakeAgentTier.Lod2Impostor;
				}
				if (target == current) continue;
				// A fake whose Lod0 was recently refused stays at its degraded tier: skip the
				// re-enqueue and count the cooldown down (one unit per scan).
				if (target == FakeAgent.FakeAgentTier.Lod0FullVisuals && _lod0RefusalCooldown.TryGetValue(fake, out int cooldown))
				{
					if (cooldown > 1) { _lod0RefusalCooldown[fake] = cooldown - 1; continue; }
					// Cooldown expired: clear it and try Lod0 again.
					_lod0RefusalCooldown.Remove(fake);
				}
				if (promotions >= MaxTierPromotionsPerScan) break;
				EnqueueTierChange(fake, target);
				promotions++;
			}
#endif
		}
	}
}
