#if !SERVER
using System;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy.Bake
{
	/// <summary>Lifecycle + progress of an impostor-bake session shared by both host paths (kit bake mission and MP lobby bake); Completed only moves forward since the capture pipeline legitimately re-queues keys.</summary>
	public static class ImpostorBakeController
	{
		private enum Phase { Idle, Running, Finished }

		private static Phase _phase;
		private static int _total;
		private static int _completed;
		private static float _drainSeconds;
		private static float _elapsed;
		private static float _timeoutSeconds;

		private const float DrainGraceSeconds = 1.5f;
		/// <summary>Session timeout = floor + budget per expected key (stall guard, not a progress estimate).</summary>
		public const float DefaultTimeoutSeconds = 300f;
		public const float PerKeyTimeoutSeconds = 20f;

		// Polled by ImpostorBakeVM.
		public static bool Active => _phase == Phase.Running;
		public static bool IsMultiplayer => IsMpSession;
		/// <summary>MP sessions cannot be skipped; kit sessions can (End key, see the mission behavior).</summary>
		public static bool IsMpSession { get; private set; }
		public static int Total => _total;
		public static int Completed => _completed;
		public static string CurrentKey { get; private set; } = "";
		public static bool Finished => _phase == Phase.Finished;
		public static string FinishReason { get; private set; } = "";

		public static void MarkMultiplayerSession() => IsMpSession = true;

		public static void Start(int total, float timeoutSeconds = -1f)
		{
			_phase = Phase.Running;
			// Runtime captures are allowed ONLY inside a bake session.
			FakeImpostorCache.RuntimeGenerationEnabled = true;
			_total = total;
			_completed = 0;
			_drainSeconds = 0;
			_elapsed = 0;
			_timeoutSeconds = timeoutSeconds < 0
				? Math.Max(DefaultTimeoutSeconds, total * PerKeyTimeoutSeconds)
				: timeoutSeconds;
			CurrentKey = "";
			FinishReason = "";
		}

		public static void Tick(float dt)
		{
			if (_phase != Phase.Running) return;
			_elapsed += dt;
			int outstanding = FakeImpostorCache.OutstandingGenerationCount;
			int computed = Math.Max(0, Math.Min(_total, _total - outstanding));
			if (computed > _completed)
			{
				_completed = computed;
				_drainSeconds = 0;
			}
			CurrentKey = FakeImpostorCache.CurrentCaptureKey ?? "";
			bool drained = _total > 0 && _completed >= _total;
			bool timeout = _elapsed >= _timeoutSeconds;
			if (drained || timeout)
			{
				_drainSeconds += dt;
				if (_drainSeconds >= DrainGraceSeconds || timeout)
				{
					string reason = timeout && !drained ? "timeout" : "complete";
					Log($"[ImpostorBake] session {reason}: {_completed}/{_total} atlas(es) baked.", LogLevel.Warning);
					End(reason);
				}
			}
		}

		public static void End(string reason)
		{
			if (_phase == Phase.Finished && FinishReason == reason) return;
			_phase = Phase.Finished;
			FinishReason = reason ?? "";
			FakeImpostorCache.RuntimeGenerationEnabled = false;
		}
	}
}
#endif
