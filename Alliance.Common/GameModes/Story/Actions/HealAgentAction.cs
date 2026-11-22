using Alliance.Common.Core.Configuration.Models;
using Alliance.Common.GameModes.Story.Attributes;
using Alliance.Common.GameModes.Story.Models;
using Alliance.Common.GameModes.Story.Utilities;
using System;
using System.Collections.Generic;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using static Alliance.Common.Utilities.Logger;
using MathF = TaleWorlds.Library.MathF;

namespace Alliance.Common.GameModes.Story.Actions
{
	/// <summary>
	/// Restore the health of agents: fully, or by a flat amount of health points.
	/// </summary>
	[Serializable]
	[PhrasePreview("Heal {Who}")]
	[PhraseTemplate("Heal {Who}{?Type==Amount: by {Amount} health points}")]
	public class HealAgentAction : ActionBase
	{
		public enum HealType
		{
			Full,
			Amount
		}

		public ValueSource<List<Agent>> Who = new VariableValue<List<Agent>>();

		[ConfigProperty(label: "Heal type", tooltip: "Full = restore to max health. Amount = restore a flat number of health points.")]
		public HealType Type = HealType.Full;

		[ConfigProperty(label: "Amount", tooltip: "Health points restored (when Heal type = Amount). The health is capped at the agent's max health.", dependency: "?Type=Amount")]
		public int Amount = 50;

		public HealAgentAction() { }

		public override ActionTask Execute(VariableStore context)
		{
			if (!GameNetwork.IsServer) return ActionTask.CompletedTask;
			if (Who == null) return ActionTask.CompletedTask;

			List<Agent> agents = Who.Resolve(context);
			if (agents == null) return ActionTask.CompletedTask;
			foreach (Agent agent in agents)
			{
				if (agent == null || !agent.IsActive()) continue;
				switch (Type)
				{
					case HealType.Full:
						agent.Health = agent.HealthLimit;
						break;
					case HealType.Amount:
						agent.Health = MathF.Min(agent.HealthLimit, agent.Health + Amount);
						break;
					default: break;
				}
			}
			return ActionTask.CompletedTask;
		}
	}
}
