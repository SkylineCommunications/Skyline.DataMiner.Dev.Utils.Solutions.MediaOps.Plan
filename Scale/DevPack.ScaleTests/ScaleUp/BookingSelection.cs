namespace DevPack.ScaleTests.ScaleUp
{
	using DevPack.ScaleTests.Configuration;

	/// <summary>
	/// Pairs a completed workflow with its pool, assigned resources and measured time slot.
	/// </summary>
	internal sealed class BookingSelection
	{
		internal BookingSelection(Guid workflowId, Guid poolId, Guid[] resourceIds, DateTime start)
		{
			WorkflowId = workflowId;
			PoolId = poolId;
			ResourceIds = resourceIds;
			Start = start;
			End = start.AddMinutes(ScaleLevel.SlotMinutes);
		}

		internal Guid WorkflowId { get; }

		internal Guid PoolId { get; }

		internal Guid[] ResourceIds { get; }

		internal DateTime Start { get; }

		internal DateTime End { get; }
	}
}
