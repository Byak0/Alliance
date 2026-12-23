using System;
using System.Collections.Generic;
using Alliance.Common.Core.Utils;
using TaleWorlds.Library;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>Distance-based automatic tier selection (Lod0/Lod1/Lod2) for AutoTier fakes, with budgets and hysteresis.</summary>
	public static class FakeAgentTierManager
	{
		// Tier radii in meters; enter/exit pairs give hysteresis.
		private const float Lod0EnterDistance = 18f;
		private const float Lod0ExitDistance = 26f;
		private const float Lod1EnterDistance = 30f;
		private const float Lod1ExitDistance = 42f;
		/// <summary>Hard Lod1 cap for unpinned fakes, enforced at apply time against the precise population counter.</summary>
		private const int MaxLod1Fakes = 400;
		/// <summary>Heroes/banner bearers keep their skeleton within this radius; beyond it they demote only with an atlas.</summary>
		private const float PinnedExitDistance = 60f;
		private const double TierSwitchCooldownSeconds = 2.0;
		/// <summary>Smoothed camera speed (m/s) above which all tier switching freezes (fly/editor cameras).</summary>
		private const float SwitchFreezeSpeed = 12f;
		private static Vec3 _speedCameraOrigin;
		private static bool _speedCameraValid;
		private static float _cameraSpeed;
		/// <summary>Scan interval in seconds; queued switches apply per frame under the apply budget.</summary>
		private const float TierScanInterval = 0.15f;
		/// <summary>Max tier changes the main loop enqueues per scan, promotions and demotions alike.</summary>
		private const int MaxTierChangesPerScan = 64;
		/// <summary>Lod1 demotions are processed before promotions, with their own cap.</summary>
		private const int MaxLod1DemotionsPerScan = 192;
		private const int MaxLod1SwapsPerScan = 64;
		/// <summary>Billboards outside this camera cone (≈ ±60°) never promote to Lod1.</summary>
		private const float MinPromoteAlignment = 0.5f;
		/// <summary>In-radius Lod1 fakes behind the camera (below this alignment) donate their slot to a promotion.</summary>
		private const float BehindReleaseAlignment = 0.25f;
		private const float TierApplyBudgetMs = 2f;
		/// <summary>Disabled: Lod0 still trips FaceGen asserts in live missions.</summary>
		internal static bool AutoLod0Enabled = false;
		/// <summary>Scans to skip Lod0 re-enqueueing after a refusal (prevents destroy/rebuild loops).</summary>
		private const int Lod0RefusalCooldownScans = 20;
		private static readonly Dictionary<FakeAgent, int> _lod0RefusalCooldown = new Dictionary<FakeAgent, int>();
		private static float _tierScanCooldown;
		private static bool _autoTierDiagnosticLogged;

		private sealed class PendingTierChange
		{
			public FakeAgent Fake;
			public FakeAgent.FakeAgentTier Target;
		}

		private static readonly Queue<PendingTierChange> _pendingTierChanges = new Queue<PendingTierChange>();
		private static readonly Dictionary<FakeAgent, PendingTierChange> _pendingTierChangesByFake = new Dictionary<FakeAgent, PendingTierChange>();
		private static readonly List<(float DistanceSq, FakeAgent Fake)> _tierCandidates = new List<(float, FakeAgent)>();
		// Reused exchange buffers: swap donors this scan, and donors already queued back to Lod2.
		private static readonly List<FakeAgent> _lod1SwapDonors = new List<FakeAgent>();
		private static readonly HashSet<FakeAgent> _lod1SwappedOut = new HashSet<FakeAgent>();
		private static readonly System.Diagnostics.Stopwatch _tierApplyWatch = new System.Diagnostics.Stopwatch();

		// Camera state of the last UpdateTiers call: pending switches are revalidated against it before applying.
		private static Vec3 _lastCameraOrigin;
		private static Vec3 _lastCameraForward;
		private static bool _lastViewPriority;

		private static bool IsPinnedToLod1(FakeAgent fake)
		{
			return fake._character.HasClassType(AgentExtensions.ClassType.Hero)
				|| fake._character.HasClassType(AgentExtensions.ClassType.BannerBearer);
		}

		/// <summary>Pinned fakes demote only beyond the pin radius AND with an impostor atlas (else they'd stay invisible).</summary>
		private static bool PinnedMayDemote(FakeAgent fake, float distanceSq)
		{
#if SERVER
			return false;
#else
			if (distanceSq <= PinnedExitDistance * PinnedExitDistance) return false;
			bool mounted = FakeAgentImpostor.IsMountedRoster(fake, fake._character, fake._equipmentSeed);
			string key = FakeImpostorCache.KeyOf(fake._character, fake._cultureId, fake._swapColors, mounted);
			return FakeImpostorCache.IsKeyAvailable(key);
#endif
		}

		private static bool InSwitchCooldown(FakeAgent fake)
		{
			return FakeAgent.TimeSeconds() - fake._lastTierSwitchTime < TierSwitchCooldownSeconds;
		}

		/// <summary>Revalidates a queued switch against the current camera; stale ones are re-decided by the next scan.</summary>
		private static bool IsSwitchStillRelevant(FakeAgent fake, FakeAgent.FakeAgentTier target)
		{
			if (IsPinnedToLod1(fake))
			{
				if (target != FakeAgent.FakeAgentTier.Lod2Impostor) return true;
				return PinnedMayDemote(fake, (fake._frame.origin - _lastCameraOrigin).LengthSquared);
			}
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

		/// <summary>Drops queued switches (e.g. the owner toggled automatic LOD off).</summary>
		public static void CancelPendingTierChanges()
		{
			_pendingTierChanges.Clear();
			_pendingTierChangesByFake.Clear();
			_tierScanCooldown = 0f;
		}

		/// <summary>Invalidates the smoothed camera-speed tracking (call on mission teardown).</summary>
		public static void ResetCameraSpeedTracking()
		{
			_speedCameraValid = false;
			_cameraSpeed = 0f;
		}

		/// <summary>Adds or updates a queued switch, deduplicated per fake.</summary>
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
				// Respect the cooldown at apply time too (the fake may have switched while queued).
				if (InSwitchCooldown(fake)) continue;
				// Hard Lod1 budget at apply time, against the precise population counter (the scan estimate leaks).
				if (pending.Target == FakeAgent.FakeAgentTier.Lod1SimpleSkeleton
					&& !IsPinnedToLod1(fake)
					&& FakeAgent.Lod1Population >= MaxLod1Fakes)
					continue;
				if (!IsSwitchStillRelevant(fake, pending.Target)) continue;
				fake.SetTier(pending.Target);
				// Record a refused Lod0 (SetTier degraded to Lod1); see Lod0RefusalCooldownScans.
				if (pending.Target == FakeAgent.FakeAgentTier.Lod0FullVisuals && fake._tier != FakeAgent.FakeAgentTier.Lod0FullVisuals)
					_lod0RefusalCooldown[fake] = Lod0RefusalCooldownScans;
			}
		}

		/// <summary>Throttled tier scans; switches apply per frame under a budget. cameraForward enables view priority.</summary>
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
			// Smoothed camera speed (m/s): fast cameras freeze switching (SwitchFreezeSpeed); pending work is dropped.
			if (dt > 0.0001f)
			{
				if (_speedCameraValid)
				{
					float speed = (cameraOrigin.Value - _speedCameraOrigin).Length / dt;
					_cameraSpeed = _cameraSpeed * 0.8f + speed * 0.2f;
				}
				_speedCameraOrigin = cameraOrigin.Value;
				_speedCameraValid = true;
			}
			if (_cameraSpeed > SwitchFreezeSpeed)
			{
				if (_pendingTierChanges.Count > 0) CancelPendingTierChanges();
				return;
			}
			// Scans only rewrite pending targets, keeping the queue in sync with the camera.
			ApplyPendingTierChanges();
			if (_tierScanCooldown > 0f) return;
			_tierScanCooldown = TierScanInterval;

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

			// Collect candidates nearest first, including promoted fakes that must demote once out of the bubble.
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
				// Opt-in only: explicit tier choices must never be switched behind their owner's back.
				if (!fake.AutoTier) continue;
				Vec3 delta = fake._frame.origin - cameraOrigin.Value;
				float distanceSq = delta.LengthSquared;
				if (distanceSq > Lod1ExitDistance * Lod1ExitDistance && fake._tier == FakeAgent.FakeAgentTier.Lod2Impostor) continue;
				candidates.Add((distanceSq, fake));
			}
			candidates.Sort((a, b) => a.DistanceSq.CompareTo(b.DistanceSq));

			// Behind-camera Lod1 fakes are not demoted here: they donate their slot on demand (swap donors below).
			// Pinned fakes demote through the main decision loop only (PinnedMayDemote checks atlas availability).
			int demotions = 0;
			for (int i = candidates.Count - 1; i >= 0 && demotions < MaxLod1DemotionsPerScan; i--)
			{
				FakeAgent fake = candidates[i].Fake;
				if (fake._tier != FakeAgent.FakeAgentTier.Lod1SimpleSkeleton) continue;
				if (IsPinnedToLod1(fake)) continue;
				if (candidates[i].DistanceSq <= Lod1ExitDistance * Lod1ExitDistance) continue;
				if (InSwitchCooldown(fake)) continue;
				EnqueueTierChange(fake, FakeAgent.FakeAgentTier.Lod2Impostor);
				demotions++;
			}

			int lod0Budget = AutoLod0Enabled ? FakeAgent.MaxLod0Fakes : 0;
			// Promotions only: budget = cap minus current Lod1 population (demotions are radius-driven only).
			int lod1Count = 0;
			for (int i = 0; i < candidates.Count; i++)
				if (candidates[i].Fake._tier == FakeAgent.FakeAgentTier.Lod1SimpleSkeleton && !IsPinnedToLod1(candidates[i].Fake)) lod1Count++;
			// Fakes queued for promotion but still Lod2 consume budget too (rescans would over-enqueue).
			foreach (PendingTierChange pending in _pendingTierChangesByFake.Values)
				if (pending.Target == FakeAgent.FakeAgentTier.Lod1SimpleSkeleton
					&& pending.Fake._tier == FakeAgent.FakeAgentTier.Lod2Impostor
					&& !IsPinnedToLod1(pending.Fake))
					lod1Count++;
			int lod1Budget = Math.Max(0, MaxLod1Fakes - lod1Count);
			// Budget exhausted: in-radius Lod1 fakes behind the camera donate their slot, one demotion per promotion.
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
			int enqueuedChanges = 0;
			for (int i = 0; i < candidates.Count; i++)
			{
				FakeAgent fake = candidates[i].Fake;
				if (_lod1SwappedOut.Remove(fake)) continue;
				// Cooldown: a fake that just switched is left alone this scan (both directions).
				if (InSwitchCooldown(fake)) continue;
				float distance = (float)Math.Sqrt(candidates[i].DistanceSq);
				FakeAgent.FakeAgentTier current = fake._tier;
				float lod0Radius = current == FakeAgent.FakeAgentTier.Lod0FullVisuals ? Lod0ExitDistance : Lod0EnterDistance;
				float lod1Radius = current == FakeAgent.FakeAgentTier.Lod1SimpleSkeleton ? Lod1ExitDistance : Lod1EnterDistance;
				// View gate: billboards promote only inside the camera cone; skeletons keep hysteresis.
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
					// Pinned fakes demote only once their atlas exists - an invisible hero is never acceptable.
					target = PinnedMayDemote(fake, candidates[i].DistanceSq)
						? FakeAgent.FakeAgentTier.Lod2Impostor
						: FakeAgent.FakeAgentTier.Lod1SimpleSkeleton;
				}
				else if (lod0Budget > 0 && distance <= lod0Radius)
				{
					target = FakeAgent.FakeAgentTier.Lod0FullVisuals;
					lod0Budget--;
				}
				// An in-radius Lod1 keeps its tier even with an exhausted budget (demoting would ping-pong).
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
					// One-for-one exchange with a far donor: the near billboard becomes the skeleton.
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
				// Recently refused Lod0: skip the re-enqueue and count the cooldown down.
				if (target == FakeAgent.FakeAgentTier.Lod0FullVisuals && _lod0RefusalCooldown.TryGetValue(fake, out int cooldown))
				{
					if (cooldown > 1) { _lod0RefusalCooldown[fake] = cooldown - 1; continue; }
					_lod0RefusalCooldown.Remove(fake);
				}
				if (enqueuedChanges >= MaxTierChangesPerScan) break;
				EnqueueTierChange(fake, target);
				enqueuedChanges++;
			}
#endif
		}
	}
}
