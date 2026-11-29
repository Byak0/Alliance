using System.Collections.Generic;
using System.Linq;
using TaleWorlds.Core;
using TaleWorlds.ObjectSystem;

namespace Alliance.Common.Core.Utils
{
	/// <summary>
	/// Utility class to iterate over the available cultures.
	/// </summary>
	public class Factions
	{
		public Dictionary<string, BasicCultureObject> AvailableCultures;
		public List<string> OrderedCultureKeys;

		private static readonly Factions instance = new Factions();
		public static Factions Instance => instance;

		static Factions()
		{
			instance.RefreshAvailablecultures();
		}

		public void RefreshAvailablecultures()
		{
			// Manually load cultures if MBObjectManager is not initialized
			if (MBObjectManager.Instance == null)
			{
				MBObjectManager.Init();
			}
			if (!MBObjectManager.Instance.HasType(typeof(BasicCultureObject)))
			{
				// No game registered a culture list yet (outside of a game): create the MP one and load the module cultures into it.
				MBObjectManager.Instance.RegisterType<BasicCultureObject>("Culture", "BasicCultures", 17U, true, false);
				MBObjectManager.Instance.LoadXML("BasicCultures", true, "", false);
			}
			else if (!MBObjectManager.Instance.GetObjectTypeList<BasicCultureObject>().Any())
			{
				// BasicCultureObject record exists but is empty, so try manually loading the BasicCultures XML.
				MBObjectManager.Instance.LoadXML("BasicCultures", true, "", false);
				if (!MBObjectManager.Instance.GetObjectTypeList<BasicCultureObject>().Any())
				{
					// If still empty, try loading BasicCultures as SPCultures.
					// (workaround for the kit's limitation of only loading SP roots, see docs/native_limitations.md#managed-xml-loading)
					AllianceData.LoadMergedXmlAs("BasicCultures", "SPCultures");
				}
			}

			// Refresh the list of available cultures
			AvailableCultures = (from x in MBObjectManager.Instance.GetObjectTypeList<BasicCultureObject>().ToArray()
								 where x.IsMainCulture
								 select x).ToDictionary(x => x.StringId);
			OrderedCultureKeys = AvailableCultures.Keys.ToList();
		}

		public BasicCultureObject GetNextCulture(BasicCultureObject currentCulture)
		{
			int currentIndex = OrderedCultureKeys.IndexOf(currentCulture.StringId);
			int nextIndex = (currentIndex + 1) % OrderedCultureKeys.Count;
			return AvailableCultures[OrderedCultureKeys[nextIndex]];
		}

		public BasicCultureObject GetPreviousCulture(BasicCultureObject currentCulture)
		{
			int currentIndex = OrderedCultureKeys.IndexOf(currentCulture.StringId);
			int previousIndex = (currentIndex - 1 + OrderedCultureKeys.Count) % OrderedCultureKeys.Count;
			return AvailableCultures[OrderedCultureKeys[previousIndex]];
		}
	}
}
