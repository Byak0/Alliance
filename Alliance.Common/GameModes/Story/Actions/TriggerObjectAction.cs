using Alliance.Common.Core.Configuration.Models;
using Alliance.Common.Extensions.CustomScripts.Scripts;
using Alliance.Common.GameModes.Story.Attributes;
using Alliance.Common.GameModes.Story.Utilities;
using System;
using System.Linq;
using TaleWorlds.MountAndBlade;
using static Alliance.Common.Utilities.Logger;

namespace Alliance.Common.GameModes.Story.Actions
{
	/// <summary>
	/// Programmatically triggers a usable object (CS_UsableObject) on the map, without a player agent.
	/// Lets scenarios drive map devices (fireworks, ...) on a timer or condition.
	/// </summary>
	[Serializable]
	[PhrasePreview("Trigger object {ObjectId}")]
	[PhraseTemplate("Trigger object {ObjectId}")]
	public class TriggerObjectAction : ActionBase
	{
		[ConfigProperty(label: "Object ID", tooltip: "ObjectId of the usable object (CS_UsableObject) to trigger.")]
		public string ObjectId = "";

		public TriggerObjectAction() { }

		public override ActionTask Execute(VariableStore context)
		{
			if (!GameNetwork.IsServer) return ActionTask.CompletedTask;
			if (string.IsNullOrEmpty(ObjectId)) return ActionTask.CompletedTask;

			CS_UsableObject usableObject = Mission.Current?.MissionObjects.FindAllWithType<CS_UsableObject>()
				.FirstOrDefault(usable => usable.ObjectId == ObjectId);
			if (usableObject == null)
			{
				Log($"TriggerObjectAction: no usable object with ObjectId \"{ObjectId}\" found.", LogLevel.Warning);
				return ActionTask.CompletedTask;
			}

			usableObject.Trigger();
			return ActionTask.CompletedTask;
		}
	}
}
