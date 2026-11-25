#if !SERVER
using System;
using System.Collections.Generic;
using System.Linq;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.Extensions.PlayerSpawn.Widgets.CharacterPreview
{
	/// <summary>
	/// Serializable data passed between View Model and FormationTableau, containing characters, anims, etc.
	///
	/// Why a string: the data travels from the view model to the widget through a GauntletUI XML binding ("CharactersData=@..."), 
	/// which only supports primitives - hence a serialized string is required. 
	/// This class is the single place that formats or parses it; build rows with
	/// <see cref="Build"/> and read them with <see cref="Parse"/>, never by hand.
	///
	/// Entry format: "characterId[@equipmentCode]@positionX[|depth[|animation]]", entries ';'-separated.
	/// The equipment code is optional (empty = keep the catalog outfit) and may itself contain '@'
	/// ("+0-item-@null+1-..."), so positionX is whatever follows the LAST '@' and the optional fields are '|' separated.
	/// </summary>
	public class AL_FormationTableauData
	{
		public const char EntrySeparator = ';';
		public const char OptionalFieldSeparator = '|';

		/// <summary>Catalog or native character id.</summary>
		public string CharacterId;
		/// <summary>Native equipment code overriding the catalog outfit, or null to keep it.</summary>
		public string EquipmentCode;
		/// <summary>Row position: 0 = left, 0.5 = center, 1 = right.</summary>
		public float X;
		/// <summary>Meters toward the camera (0 = base row; positive = front, e.g. a leader).</summary>
		public float Depth;
		/// <summary>Action name played instead of the default idle, or null.</summary>
		public string Animation;

		public AL_FormationTableauData(string characterId, float positionX, float depth = 0f, string animation = null)
			: this(characterId, null, positionX, depth, animation)
		{
		}

		public AL_FormationTableauData(string characterId, string equipmentCode, float positionX, float depth = 0f, string animation = null)
		{
			CharacterId = characterId;
			EquipmentCode = string.IsNullOrEmpty(equipmentCode) ? null : equipmentCode;
			X = positionX;
			Depth = depth;
			Animation = string.IsNullOrEmpty(animation) ? null : animation;
		}

		/// <summary>Serializes a row: "id[@code]@positionX[|depth[|animation]]".</summary>
		public static string Build(IEnumerable<AL_FormationTableauData> entries)
		{
			if (entries == null) return string.Empty;
			List<string> parts = new List<string>();
			foreach (AL_FormationTableauData entry in entries)
			{
				if (entry == null || string.IsNullOrEmpty(entry.CharacterId)) continue;
				string tail = Format(entry.X);
				if (entry.Depth != 0f || entry.Animation != null)
				{
					tail += OptionalFieldSeparator + Format(entry.Depth);
					if (entry.Animation != null) tail += OptionalFieldSeparator + entry.Animation;
				}
				parts.Add(entry.EquipmentCode != null
					? $"{entry.CharacterId}@{entry.EquipmentCode}@{tail}"
					: $"{entry.CharacterId}@{tail}");
			}
			return string.Join(EntrySeparator.ToString(), parts);
		}

		/// <summary>Parses a row produced by <see cref="Build"/>. Preserves equipment codes containing '@'.</summary>
		public static List<AL_FormationTableauData> Parse(string data)
		{
			List<AL_FormationTableauData> result = new List<AL_FormationTableauData>();
			if (string.IsNullOrEmpty(data)) return result;
			foreach (string part in data.Split(EntrySeparator))
			{
				int lastAt = part.LastIndexOf('@');
				if (lastAt <= 0) continue;
				int firstAt = part.IndexOf('@');
				string id = part.Substring(0, firstAt);
				string code = firstAt == lastAt ? null : part.Substring(firstAt + 1, lastAt - firstAt - 1);
				string[] tail = part.Substring(lastAt + 1).Split(OptionalFieldSeparator);
				if (!TryParseFloat(tail[0], out float x))
				{
					Log($"FormationTableauData: entry '{part}' has no readable position - skipped.", LogLevel.Debug);
					continue;
				}
				float depth = 0f;
				if (tail.Length > 1 && !TryParseFloat(tail[1], out depth)) depth = 0f;
				string animation = tail.Length > 2 && !string.IsNullOrEmpty(tail[2]) ? tail[2] : null;
				result.Add(new AL_FormationTableauData(id, code, x, depth, animation));
			}
			return result;
		}

		private static string Format(float value)
		{
			return value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
		}

		/// <summary>Serializes per-entry animation overrides ("action;action;...", ';'-separated).
		/// An empty entry falls back to that entry's own idle. Used by callers that drive the fakes'
		/// reactions (e.g. the team select menu's hover cheers).</summary>
		public static string BuildAnimOverrides(IEnumerable<string> animations)
		{
			if (animations == null) return string.Empty;
			List<string> parts = new List<string>();
			foreach (string animation in animations)
			{
				parts.Add(string.IsNullOrEmpty(animation) ? string.Empty : animation);
			}
			return string.Join(EntrySeparator.ToString(), parts);
		}

		/// <summary>Parses overrides produced by <see cref="BuildAnimOverrides"/>; null when the row is empty.</summary>
		public static List<string> ParseAnimOverrides(string data)
		{
			return string.IsNullOrEmpty(data) ? null : data.Split(EntrySeparator).ToList();
		}

		private static bool TryParseFloat(string value, out float result)
		{
			return float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out result);
		}
	}
}
#endif
