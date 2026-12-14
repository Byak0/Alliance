using System.Collections.Generic;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>
	/// Tracks fake agents owned by persistent staged-extras groups, keyed by group.
	/// Cleared on scenario (re)start / mission end.
	/// </summary>
	public static class FakeAgentStore
	{
		private static readonly Dictionary<string, List<FakeAgent>> _byKey = new Dictionary<string, List<FakeAgent>>();

		public static bool Has(string key) => !string.IsNullOrEmpty(key) && _byKey.ContainsKey(key);

		public static void Track(string key, List<FakeAgent> fakes)
		{
			if (string.IsNullOrEmpty(key)) return;
			_byKey[key] = fakes;
		}

		public static void Clear() => _byKey.Clear();
	}
}
