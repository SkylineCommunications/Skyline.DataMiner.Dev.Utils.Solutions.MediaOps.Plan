namespace DevPack.ScaleTests.Reporting
{
	using Skyline.DataMiner.Net.Exceptions;
	using Skyline.DataMiner.Net.ManagerStore;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;

	/// <summary>
	/// Formats server diagnostics ahead of the stack trace so they appear in QAOps results.
	/// </summary>
	internal static class FailureDetails
	{
		internal static string Describe(Exception exception)
		{
			return DescribeServerError(exception) ?? $"{exception.GetType().Name}: {exception.Message}";
		}

		internal static string? DescribeServerError(Exception exception)
		{
			var details = new List<string>();
			CollectServerErrors(exception, details);
			return details.Count == 0 ? null : String.Join(Environment.NewLine, details);
		}

		private static void CollectServerErrors(Exception exception, List<string> diagnostics)
		{
			string? details = exception switch
			{
				CrudFailedException crud => crud.TraceData?.ToString() ?? crud.Message,
				ManagerStoreException store => store.TraceData?.ToString() ?? store.Message,
				ClusterCrudFailedException cluster => cluster.ClusterTraceData is { Count: > 0 } traces
					? String.Join(Environment.NewLine, traces.Select(item => $"Agent {item.Key}: {item.Value}"))
					: cluster.Message,
				DataMinerException dataMiner => $"ErrorCode={dataMiner.ErrorCode}, SubErrorCode={dataMiner.SubErrorCode}: {dataMiner.Message}",
				MediaOpsException mediaOps => mediaOps.TraceData.ToString(),
				MediaOpsBulkException bulk => bulk.Message,
				_ => null,
			};

			if (details != null)
			{
				diagnostics.Add($"{exception.GetType().Name}: {details}");
			}

			if (exception is AggregateException aggregate)
			{
				foreach (var inner in aggregate.InnerExceptions)
				{
					CollectServerErrors(inner, diagnostics);
				}
			}
			else if (exception.InnerException != null)
			{
				CollectServerErrors(exception.InnerException, diagnostics);
			}
		}
	}
}
