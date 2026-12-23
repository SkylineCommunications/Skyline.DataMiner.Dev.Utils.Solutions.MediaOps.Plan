namespace Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions
{
	using System;
	using System.Linq;

	internal static class BulkOperationResultExtensions
	{
		/// <summary>
		/// Creates the exception that reports the failure of a single item of a bulk operation.
		/// </summary>
		internal static MediaOpsException CreateSingleException(this IBulkOperationResult<Guid> result, Guid key)
		{
			if (result.TraceDataPerItem.TryGetValue(key, out var traceData))
			{
				return new MediaOpsException(traceData);
			}

			// No trace data was reported for the requested item, fall back to the trace data of the other items so the original failure reason is not lost.
			var fallbackTraceData = new MediaOpsTraceData();
			foreach (var error in result.TraceDataPerItem.Values.SelectMany(x => x.ErrorData))
			{
				fallbackTraceData.Add(error);
			}

			if (fallbackTraceData.ErrorData.Count == 0)
			{
				fallbackTraceData.Add(new MediaOpsErrorData { ErrorMessage = $"The operation failed for the item with ID '{key}'." });
			}

			return new MediaOpsException(fallbackTraceData);
		}
	}
}