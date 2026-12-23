namespace Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Thrown when the state of one or more jobs could not be synchronized. The other jobs of the same call were still
	/// synchronized; their results are available in <see cref="SuccessfulResults"/>.
	/// </summary>
	public sealed class JobStateSynchronizationException : MediaOpsBulkException<Guid>
	{
		/// <summary>
		/// Initializes a new instance of the <see cref="JobStateSynchronizationException"/> class.
		/// </summary>
		/// <param name="successfulResults">The results of the jobs that were synchronized.</param>
		/// <param name="failures">The errors of the jobs that could not be synchronized, by job ID.</param>
		/// <exception cref="ArgumentNullException"><paramref name="successfulResults"/> or <paramref name="failures"/> is <see langword="null"/>.</exception>
		public JobStateSynchronizationException(IReadOnlyCollection<JobStateSynchronizationResult> successfulResults, IReadOnlyDictionary<Guid, MediaOpsTraceData> failures)
			: base(new SynchronizationBulkResult(successfulResults, failures))
		{
			SuccessfulResults = successfulResults;
		}

		/// <summary>
		/// Gets the results of the jobs that were synchronized.
		/// </summary>
		public IReadOnlyCollection<JobStateSynchronizationResult> SuccessfulResults { get; }

		private sealed class SynchronizationBulkResult : IBulkOperationResult<Guid>
		{
			public SynchronizationBulkResult(IReadOnlyCollection<JobStateSynchronizationResult> successfulResults, IReadOnlyDictionary<Guid, MediaOpsTraceData> failures)
			{
				if (successfulResults == null)
				{
					throw new ArgumentNullException(nameof(successfulResults));
				}

				TraceDataPerItem = failures ?? throw new ArgumentNullException(nameof(failures));
				SuccessfulIds = successfulResults.Select(x => x.Job.Id).ToList();
				UnsuccessfulIds = failures.Keys.ToList();
			}

			public IReadOnlyCollection<Guid> SuccessfulIds { get; }

			public IReadOnlyDictionary<Guid, MediaOpsTraceData> TraceDataPerItem { get; }

			public IReadOnlyCollection<Guid> UnsuccessfulIds { get; }
		}
	}
}