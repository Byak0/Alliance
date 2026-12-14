using System;
using System.Collections.Generic;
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
		private const float Lod1EnterDistance = 55f;
		private const float Lod1ExitDistance = 70f;
		private const int MaxLod1Fakes = 256;
		/// <summary>How often the candidate set is re-scanned. The actual tier switches are
		/// spread over frames by a small time budget (see <see cref="TierApplyBudgetMs"/>), so a
		/// scan enqueues work instead of creating 32 skeletons in one frame.</summary>
		private const float TierScanInterval = 0.25f;
		/// <summary>Promotions/demotions a single scan may enqueue. The queue drains at a
		/// frame-paced budget, so these are burst limits, not per-frame costs.</summary>
		private const int MaxTierPromotionsPerScan = 32;
		/// <summary>Over-budget/out-of-range Lod1 demotions are processed BEFORE promotions,
		/// with their own cap. Without this, the single promotion cap was spent promoting new
		/// near fakes first and the Lod1 population ballooned far past its budget, churning
		/// skeletons for many seconds.</summary>
		private const int MaxLod1DemotionsPerScan = 64;
		/// <summary>Per-frame time allowed for applying queued tier switches (skeleton creation
		/// costs a fraction of a millisecond each): keeps switches off one frame instead of a
		/// periodic burst.</summary>
		private const float TierApplyBudgetMs = 0.35f;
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
		private static readonly System.Diagnostics.Stopwatch _tierApplyWatch = new System.Diagnostics.Stopwatch();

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
		/// into one visible frame drop.</summary>
		public static void UpdateTiers(float dt, Vec3? cameraOrigin, IReadOnlyList<FakeAgent> fakes = null)
		{
#if SERVER
			// No rendering tiers server-side - the manager would churn Lod2->Lod1 rebuilds.
			return;
#else
			if (!cameraOrigin.HasValue) return;
			_tierScanCooldown -= dt;
			// Spread the previously scanned switches over frames. While the queue still has
			// work, do not rescan: targets would chase a moving camera and the queue would
			// never settle.
			ApplyPendingTierChanges();
			if (_pendingTierChanges.Count > 0) return;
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
			List<(float DistanceSq, FakeAgent Fake)> candidates = _tierCandidates;
			candidates.Clear();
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
				if (distanceSq <= Lod1ExitDistance * Lod1ExitDistance || fake._tier != FakeAgent.FakeAgentTier.Lod2Impostor)
					candidates.Add((distanceSq, fake));
			}
			candidates.Sort((a, b) => a.DistanceSq.CompareTo(b.DistanceSq));

			// Demote first: any Lod1 outside its exit radius, plus the farthest Lod1 fakes
			// above the budget. The candidates are sorted nearest first, so walking backward
			// removes the worst offenders before promotions can consume the change budget.
			int lod1Count = 0;
			for (int i = 0; i < candidates.Count; i++)
				if (candidates[i].Fake._tier == FakeAgent.FakeAgentTier.Lod1SimpleSkeleton) lod1Count++;
			int excessLod1 = lod1Count - MaxLod1Fakes;
			int demotions = 0;
			for (int i = candidates.Count - 1; i >= 0 && demotions < MaxLod1DemotionsPerScan; i--)
			{
				FakeAgent fake = candidates[i].Fake;
				if (fake._tier != FakeAgent.FakeAgentTier.Lod1SimpleSkeleton) continue;
				bool tooFar = candidates[i].DistanceSq > Lod1ExitDistance * Lod1ExitDistance;
				if (excessLod1 <= 0 && !tooFar) continue;
				EnqueueTierChange(fake, FakeAgent.FakeAgentTier.Lod2Impostor);
				if (excessLod1 > 0) excessLod1--;
				demotions++;
			}

			int lod0Budget = AutoLod0Enabled ? FakeAgent.MaxLod0Fakes : 0;
			int lod1Budget = MaxLod1Fakes;
			int promotions = 0;
			for (int i = 0; i < candidates.Count; i++)
			{
				FakeAgent fake = candidates[i].Fake;
				float distance = (float)Math.Sqrt(candidates[i].DistanceSq);
				FakeAgent.FakeAgentTier current = fake._tier;
				float lod0Radius = current == FakeAgent.FakeAgentTier.Lod0FullVisuals ? Lod0ExitDistance : Lod0EnterDistance;
				float lod1Radius = current == FakeAgent.FakeAgentTier.Lod1SimpleSkeleton ? Lod1ExitDistance : Lod1EnterDistance;
				FakeAgent.FakeAgentTier target;
				if (lod0Budget > 0 && distance <= lod0Radius)
				{
					target = FakeAgent.FakeAgentTier.Lod0FullVisuals;
					lod0Budget--;
				}
				else if (lod1Budget > 0 && distance <= lod1Radius)
				{
					target = FakeAgent.FakeAgentTier.Lod1SimpleSkeleton;
					lod1Budget--;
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
