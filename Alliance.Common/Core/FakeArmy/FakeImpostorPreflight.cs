#if !SERVER
using System;
using System.Collections.Generic;
using TaleWorlds.Core;
using Alliance.Common.Core.Utils;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>
	/// Enumerates the impostor keys to bake: every troop-class multiplayer character of the
	/// active modules, expanded by equipment roster seed (mounted variants come from mounted
	/// rosters, swapColors off - several seeds collapse to the same key). A key is "present"
	/// by the same test the runtime lazy path uses: a complete atlas PNG AND a readable
	/// .frame sidecar - the missing ones are what the bake mission cooks.
	/// </summary>
	public static class FakeImpostorPreflight
	{
		/// <summary>One impostor key to bake. Mirrors FakeImpostorCache.Request.</summary>
		public sealed class BakeRequest
		{
			public AllianceData.CharacterDefinition Character;
			public string CultureId;
			public bool SwapColors;
			public int EquipmentSeed;
			public bool Mounted;
			public string Key;
		}

		private static List<BakeRequest> _expected;
		private static List<BakeRequest> _missing;
		private static bool _enumerationFailed;

		/// <summary>True when the atlas of at least one expected key is missing from disk.
		/// False also covers "enumeration unavailable" (see EnumerationFailed).</summary>
		public static bool HasMissingTextures => GetMissingKeys().Count > 0;

		/// <summary>The character sweep could not be enumerated (e.g. AllianceData not usable
		/// at this point of startup) - the bake mission re-enumerates after the game loads.</summary>
		public static bool EnumerationFailed => _enumerationFailed;

		public static int MissingCount => GetMissingKeys().Count;

		/// <summary>Expected keys with a missing persisted atlas. Computed once per session;
		/// Refresh rebuilds it from disk (after a bake session, for instance).</summary>
		public static List<BakeRequest> GetMissingKeys()
		{
			if (_expected == null && !_enumerationFailed) Enumerate();
			return _missing ?? new List<BakeRequest>();
		}

		/// <summary>Rebuilds the expected + missing lists from disk.</summary>
		public static void Refresh() => Enumerate();

		private static void Enumerate()
		{
			_enumerationFailed = false;
			try
			{
				List<AllianceData.CharacterDefinition> characters = AllianceData.Instance.GetMultiplayerCharacters();
				if (characters == null || characters.Count == 0)
				{
					Log("[FakeImpostorPreflight] no multiplayer characters found - nothing to bake.", LogLevel.Warning);
					_expected = new List<BakeRequest>();
					_missing = new List<BakeRequest>();
					return;
				}
				// Heroes/banner bearers are never impostor crowds: troops only.
				characters = characters.FindAll(c => c.HasClassType(AgentExtensions.ClassType.Troop));
				if (characters.Count == 0)
					Log("[FakeImpostorPreflight] no troop-class multiplayer character found - nothing to bake.", LogLevel.Warning);
				_expected = new List<BakeRequest>();
				HashSet<string> expectedKeys = new HashSet<string>(StringComparer.Ordinal);
				foreach (AllianceData.CharacterDefinition character in characters)
				{
					if (character?.EquipmentRosters == null || character.EquipmentRosters.Count == 0) continue;
					if (string.IsNullOrEmpty(character.CultureId)) continue;
					for (int seed = 0; seed < character.EquipmentRosters.Count; seed++)
					{
						bool mounted = FakeAgentImpostor.IsMountedRoster(null, character, seed);
						string key = FakeImpostorCache.KeyOf(character, character.CultureId, false, mounted);
						// One atlas per unique key covers every seed that collapses onto it.
						if (!expectedKeys.Add(key)) continue;
						_expected.Add(new BakeRequest
						{
							Character = character,
							CultureId = character.CultureId,
							SwapColors = false,
							EquipmentSeed = seed,
							Mounted = mounted,
							Key = key
						});
					}
				}
				_missing = _expected.FindAll(IsMissing);
				Log($"[FakeImpostorPreflight] {characters.Count} multiplayer character(s) -> {_expected.Count} unique expected impostor key(s), {_missing.Count} missing from disk.", LogLevel.Debug);
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorPreflight] character sweep enumeration failed ({ex.Message}) - the bake mission will re-check after the game loads.", LogLevel.Warning);
				_expected = null;
				_missing = null;
				_enumerationFailed = true;
			}
		}

		/// <summary>The same completeness test as FakeImpostorCache.TryServeFromPersistedAlpha.</summary>
		private static bool IsMissing(BakeRequest request)
		{
			string alphaPath = FakeImpostorFiles.AlphaPath(request.Key);
			return !FakeImpostorFiles.IsCompletePng(alphaPath) || !FakeImpostorFiles.TryLoadFrameHeight(request.Key, out _);
		}
	}
}
#endif
