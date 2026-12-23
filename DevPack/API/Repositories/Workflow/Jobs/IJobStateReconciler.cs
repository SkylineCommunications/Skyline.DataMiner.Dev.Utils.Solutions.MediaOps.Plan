namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;

	/// <summary>
	/// Provides recovery of the lifecycle state of jobs after a reservation event was missed.
	/// </summary>
	public interface IJobStateReconciler
	{
		/// <summary>
		/// Brings the lifecycle state of jobs in line with their core reservation without executing orchestration.
		/// </summary>
		/// <param name="jobIds">The identifiers of the jobs to reconcile. Duplicates are ignored.</param>
		/// <returns>The stored jobs after reconciliation, in the order of <paramref name="jobIds"/>.</returns>
		/// <remarks>
		/// An interrupted reservation is interpreted using its own start and stop times. This does not change
		/// the reservation or indicate that any orchestration has succeeded. Missing or ambiguous reservations
		/// and inconsistent reservation states are reported as errors. Each job is reconciled under its own lock, so
		/// a job that fails does not prevent the others from being reconciled.
		/// </remarks>
		/// <exception cref="ArgumentNullException"><paramref name="jobIds"/> is <see langword="null"/>.</exception>
		/// <exception cref="ArgumentException"><paramref name="jobIds"/> contains <see cref="Guid.Empty"/>.</exception>
		/// <exception cref="JobStateSynchronizationException">
		/// One or more jobs do not exist or could not be reconciled. Thrown after all jobs were handled. Jobs that are
		/// not Confirmed or Running are not locked, so for those the exception reports the state that was read before.
		/// </exception>
		IReadOnlyCollection<Job> SynchronizeState(IEnumerable<Guid> jobIds);
	}

	/// <summary>
	/// Provides state reconciliation with the state observed under the job lock.
	/// </summary>
	public interface IJobStateReconciliationReporter
	{
		/// <summary>Reconciles jobs and reports their state before and after the operation.</summary>
		/// <param name="jobIds">The identifiers of the jobs to reconcile. Duplicates are ignored.</param>
		/// <returns>The observed states and the reconciled job for each job, in the order of <paramref name="jobIds"/>.</returns>
		/// <remarks>Each job is reconciled under its own lock, so a job that fails does not prevent the others from being reconciled.</remarks>
		/// <exception cref="ArgumentNullException"><paramref name="jobIds"/> is <see langword="null"/>.</exception>
		/// <exception cref="ArgumentException"><paramref name="jobIds"/> contains <see cref="Guid.Empty"/>.</exception>
		/// <exception cref="JobStateSynchronizationException">One or more jobs do not exist or could not be reconciled. Thrown after all jobs were handled.</exception>
		IReadOnlyCollection<JobStateSynchronizationResult> SynchronizeStateWithResult(IEnumerable<Guid> jobIds);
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
		/// <exception cref="ArgumentNullException"><paramref name="jobs"/> is <see langword="null"/>.</exception>
		/// <exception cref="ArgumentException"><paramref name="jobId"/> is <see cref="Guid.Empty"/>.</exception>
		/// <exception cref="MediaOpsException">The job does not exist or could not be reconciled.</exception>
		/// <exception cref="NotSupportedException">The repository does not support state reconciliation.</exception>
		public static Job SynchronizeState(this IJobsRepository jobs, Guid jobId)
		{
			return SynchronizeSingle(GetReconciler(jobs).SynchronizeState, jobId);
		}

		/// <summary>
		/// Brings the lifecycle state of jobs in line with their core reservation without executing orchestration.
		/// </summary>
		/// <param name="jobs">The jobs repository.</param>
		/// <param name="jobIds">The identifiers of the jobs to reconcile. Duplicates are ignored.</param>
		/// <returns>The stored jobs after reconciliation, in the order of <paramref name="jobIds"/>.</returns>
		/// <exception cref="ArgumentNullException"><paramref name="jobs"/> or <paramref name="jobIds"/> is <see langword="null"/>.</exception>
		/// <exception cref="ArgumentException"><paramref name="jobIds"/> contains <see cref="Guid.Empty"/>.</exception>
		/// <exception cref="JobStateSynchronizationException">One or more jobs do not exist or could not be reconciled. Thrown after all jobs were handled.</exception>
		/// <exception cref="NotSupportedException">The repository does not support state reconciliation.</exception>
		public static IReadOnlyCollection<Job> SynchronizeState(this IJobsRepository jobs, IEnumerable<Guid> jobIds)
		{
			return GetReconciler(jobs).SynchronizeState(jobIds);
		}

		/// <summary>Reconciles a job and reports its state before and after the operation.</summary>
		/// <param name="jobs">The jobs repository.</param>
		/// <param name="jobId">The identifier of the job to reconcile.</param>
		/// <returns>The observed states and the reconciled job.</returns>
		/// <exception cref="ArgumentNullException"><paramref name="jobs"/> is <see langword="null"/>.</exception>
		/// <exception cref="ArgumentException"><paramref name="jobId"/> is <see cref="Guid.Empty"/>.</exception>
		/// <exception cref="MediaOpsException">The job does not exist or could not be reconciled.</exception>
		/// <exception cref="NotSupportedException">The repository does not support detailed reconciliation.</exception>
		public static JobStateSynchronizationResult SynchronizeStateWithResult(this IJobsRepository jobs, Guid jobId)
		{
			return SynchronizeSingle(GetReporter(jobs).SynchronizeStateWithResult, jobId);
		}

		/// <summary>Reconciles jobs and reports their state before and after the operation.</summary>
		/// <param name="jobs">The jobs repository.</param>
		/// <param name="jobIds">The identifiers of the jobs to reconcile. Duplicates are ignored.</param>
		/// <returns>The observed states and the reconciled job for each job, in the order of <paramref name="jobIds"/>.</returns>
		/// <exception cref="ArgumentNullException"><paramref name="jobs"/> or <paramref name="jobIds"/> is <see langword="null"/>.</exception>
		/// <exception cref="ArgumentException"><paramref name="jobIds"/> contains <see cref="Guid.Empty"/>.</exception>
		/// <exception cref="JobStateSynchronizationException">One or more jobs do not exist or could not be reconciled. Thrown after all jobs were handled.</exception>
		/// <exception cref="NotSupportedException">The repository does not support detailed reconciliation.</exception>
		public static IReadOnlyCollection<JobStateSynchronizationResult> SynchronizeStateWithResult(this IJobsRepository jobs, IEnumerable<Guid> jobIds)
		{
			return GetReporter(jobs).SynchronizeStateWithResult(jobIds);
		}

		private static IJobStateReconciler GetReconciler(IJobsRepository jobs)
		{
			if (jobs == null)
			{
				throw new ArgumentNullException(nameof(jobs));
			}

			return jobs as IJobStateReconciler
				?? throw new NotSupportedException("The jobs repository does not support state reconciliation.");
		}

		private static IJobStateReconciliationReporter GetReporter(IJobsRepository jobs)
		{
			if (jobs == null)
			{
				throw new ArgumentNullException(nameof(jobs));
			}

			return jobs as IJobStateReconciliationReporter
				?? throw new NotSupportedException("The jobs repository does not support detailed state reconciliation.");
		}

		private static T SynchronizeSingle<T>(Func<IEnumerable<Guid>, IReadOnlyCollection<T>> synchronize, Guid jobId)
		{
			if (jobId == Guid.Empty)
			{
				throw new ArgumentException("The job ID cannot be empty.", nameof(jobId));
			}

			try
			{
				return synchronize([jobId]).Single();
			}
			catch (MediaOpsBulkException<Guid> ex)
			{
				throw ex.Result.CreateSingleException(jobId);
			}
		}
	}
}
