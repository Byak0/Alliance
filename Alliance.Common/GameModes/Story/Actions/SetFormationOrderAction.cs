using Alliance.Common.Core.Configuration.Models;
using Alliance.Common.Core.Utils;
using Alliance.Common.GameModes.Story.Attributes;
using Alliance.Common.GameModes.Story.Conditions;
using Alliance.Common.GameModes.Story.Models;
using Alliance.Common.GameModes.Story.Utilities;
using System;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using static Alliance.Common.Utilities.Logger;
using static TaleWorlds.MountAndBlade.ArrangementOrder;

namespace Alliance.Common.GameModes.Story.Actions
{
	/// <summary>
	/// Changes the movement order of a side's formation (e.g. release bots held in place during an intro cinematic). Side = NumSides -> applies the order to both teams.
	/// </summary>
	[Serializable]
	[PhrasePreview("{Side}: {MoveOrder} {Formation}{?Disposition!=Line: in {Disposition}}")]
	[PhraseTemplate("{Side}: {MoveOrder} {Formation}", "They take a {Disposition} arrangement")]
	public class SetFormationOrderAction : ActionBase
	{
		[ConfigProperty(label: "Side", tooltip: "Which team's formation receives the order. NumSides = both teams.")]
		public BattleSideEnum Side = BattleSideEnum.Attacker;

		[ConfigProperty(label: "Formation", tooltip: "Formation class receiving the order.")]
		public FormationClass Formation = FormationClass.Infantry;

		[ConfigProperty(label: "Order", tooltip: "Movement order given to the formation.")]
		public Condition.MoveOrderType MoveOrder = Condition.MoveOrderType.Charge;

		[ConfigProperty(label: "Disposition", tooltip: "Arrangement applied to the formation (Line, ShieldWall, Circle...).")]
		public ArrangementOrderEnum Disposition = ArrangementOrderEnum.Line;

		[ConfigProperty(label: "Direction", tooltip: "Destination of the move order (only when using an order to move).")]
		public ValueSource<Zone> Direction;

		public SetFormationOrderAction() { }

		public override ActionTask Execute(VariableStore context)
		{
			if (!GameNetwork.IsServer) return ActionTask.CompletedTask;

			switch (Side)
			{
				case BattleSideEnum.Attacker:
					ApplyOrder(Mission.Current?.AttackerTeam, context);
					break;
				case BattleSideEnum.Defender:
					ApplyOrder(Mission.Current?.DefenderTeam, context);
					break;
				case BattleSideEnum.NumSides:
					ApplyOrder(Mission.Current?.AttackerTeam, context);
					ApplyOrder(Mission.Current?.DefenderTeam, context);
					break;
				case BattleSideEnum.None:
				default:
					break;
			}

			return ActionTask.CompletedTask;
		}

		private void ApplyOrder(Team team, VariableStore context)
		{
			if (team == null) return;

			Formation formation = team.GetFormation(Formation);
			if (formation == null || formation.CountOfUnits == 0)
			{
				Log($"SetFormationOrderAction: no {Formation} formation with units on team {team.Side}, skipped.", LogLevel.Debug);
				return;
			}

			switch (MoveOrder)
			{
				case Condition.MoveOrderType.Charge:
					formation.SetMovementOrder(MovementOrder.MovementOrderCharge);
					break;
				case Condition.MoveOrderType.Stop:
					formation.SetMovementOrder(MovementOrder.MovementOrderStop);
					break;
				case Condition.MoveOrderType.Advance:
					formation.SetMovementOrder(MovementOrder.MovementOrderAdvance);
					break;
				case Condition.MoveOrderType.FallBack:
					formation.SetMovementOrder(MovementOrder.MovementOrderFallBack);
					break;
				case Condition.MoveOrderType.Retreat:
					formation.SetMovementOrder(MovementOrder.MovementOrderRetreat);
					break;
				case Condition.MoveOrderType.Move:
					Zone dirZoneObj = Direction?.Resolve(context);
					Vec3 dirCenter = dirZoneObj != null ? dirZoneObj.ResolveCenter(context) : Vec3.Zero;
					float dirRadius = dirZoneObj?.Radius ?? 0f;
					Vec3 randomTargetPosition = CoreUtils.GetRandomPositionWithinRadius(dirCenter, dirRadius, true);
					WorldPosition target = randomTargetPosition.ToWorldPosition(Mission.Current.Scene);
					formation.SetMovementOrder(MovementOrder.MovementOrderMove(target));
					break;
			}

			switch (Disposition)
			{
				case ArrangementOrderEnum.Line:
					formation.SetArrangementOrder(ArrangementOrderLine);
					break;
				case ArrangementOrderEnum.Loose:
					formation.SetArrangementOrder(ArrangementOrderLoose);
					break;
				case ArrangementOrderEnum.ShieldWall:
					formation.SetArrangementOrder(ArrangementOrderShieldWall);
					break;
				case ArrangementOrderEnum.Square:
					formation.SetArrangementOrder(ArrangementOrderSquare);
					break;
				case ArrangementOrderEnum.Scatter:
					formation.SetArrangementOrder(ArrangementOrderScatter);
					break;
				case ArrangementOrderEnum.Circle:
					formation.SetArrangementOrder(ArrangementOrderCircle);
					break;
				case ArrangementOrderEnum.Column:
					formation.SetArrangementOrder(ArrangementOrderColumn);
					break;
				case ArrangementOrderEnum.Skein:
					formation.SetArrangementOrder(ArrangementOrderSkein);
					break;
			}
		}
	}
}
