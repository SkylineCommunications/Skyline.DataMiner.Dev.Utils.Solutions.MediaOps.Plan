namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;

	/// <summary>
	/// Provides recovery of a job's lifecycle state after a reservation event was missed.
	/// </summary>
	public interface IJobStateReconciler
	{
		/// <summary>
		/// Brings a job's lifecycle state in line with its core reservation without executing orchestration.
		/// </summary>
		/// <param name="jobId">The identifier of the job to reconcile.</param>
		/// <returns>The stored job after reconciliation.</returns>
		/// <remarks>
		/// An interrupted reservation is interpreted using its own start and stop times. This does not change
		/// the reservation or indicate that any orchestration has succeeded. Missing or ambiguous reservations
		/// and inconsistent reservation states are reported as errors.
		/// </remarks>
		Job SynchronizeState(Guid jobId);
	}

	/// <summary>
	/// Provides state reconciliation with the state observed under the job lock.
	/// </summary>
	public interface IJobStateReconciliationReporter
	{
		/// <summary>Reconciles a job and reports its state before and after the operation.</summary>
		/// <param name="jobId">The identifier of the job to reconcile.</param>
		/// <returns>The observed states and the reconciled job.</returns>
		JobStateSynchronizationResult SynchronizeStateWithResult(Guid jobId);
	}

	/// <summary>Reports a successful reconciliation's state before and after the operation.</summary>
	public sealed class JobStateSynchronizationResult
	{
		/// <summary>Initializes a new instance of the <see cref="JobStateSynchronizationResult"/> class.</summary>
		/// <param name="previousState">The state observed while holding the job lock.</param>
		/// <param name="job">The reconciled job.</param>
		public JobStateSynchronizationResult(JobState previousState, Job job)
		{
			PreviousState = previousState;
			Job = job ?? throw new ArgumentNullException(nameof(job));
			Changed = previousState != job.State;
		}

		/// <summary>Gets the state observed while holding the job lock.</summary>
		public JobState PreviousState { get; }

		/// <summary>Gets the reconciled job.</summary>
		public Job Job { get; }

		/// <summary>Gets a value indicating whether the observed state changed.</summary>
		public bool Changed { get; }
	}

	/// <summary>
	/// Extensions for reconciling jobs on repositories that support recovery.
	/// </summary>
	public static class JobStateReconcilerExtensions
	{
		/// <summary>
		/// Brings a job's lifecycle state in line with its core reservation without executing orchestration.
		/// </summary>
		/// <param name="jobs">The jobs repository.</param>
		/// <param name="jobId">The identifier of the job to reconcile.</param>
		/// <returns>The stored job after reconciliation.</returns>
		/// <exception cref="NotSupportedException">The repository does not support state reconciliation.</exception>
		public static Job SynchronizeState(this IJobsRepository jobs, Guid jobId)
		{
			if (jobs == null)
			{
				throw new ArgumentNullException(nameof(jobs));
			}

			if (jobs is not IJobStateReconciler reconciler)
			{
				throw new NotSupportedException("The jobs repository does not support state reconciliation.");
			}

			return reconciler.SynchronizeState(jobId);
		}

		/// <summary>Reconciles a job and reports its state before and after the operation.</summary>
		/// <param name="jobs">The jobs repository.</param>
		/// <param name="jobId">The identifier of the job to reconcile.</param>
		/// <returns>The observed states and the reconciled job.</returns>
		/// <exception cref="NotSupportedException">The repository does not support detailed reconciliation.</exception>
		public static JobStateSynchronizationResult SynchronizeStateWithResult(this IJobsRepository jobs, Guid jobId)
		{
			if (jobs == null)
			{
				throw new ArgumentNullException(nameof(jobs));
			}

			if (jobs is not IJobStateReconciliationReporter reporter)
			{
				throw new NotSupportedException("The jobs repository does not support detailed state reconciliation.");
			}

			return reporter.SynchronizeStateWithResult(jobId);
		}
	}
}
