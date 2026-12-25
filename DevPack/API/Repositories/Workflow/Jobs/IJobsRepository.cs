namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;

	using Skyline.DataMiner.SDM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;

	/// <summary>
	/// Defines methods for managing <see cref="Job"/> objects, including state transitions.
	/// </summary>
	/// <remarks>
	/// Partial reads (<see cref="IPartialReadableRepository{T}.ReadPartial(IPartialQuery{T})"/>) support every
	/// field of <see cref="JobExposers"/> and return the same values as a full read. Fields that hold a value per node,
	/// error, orchestration setting or property setting (e.g. <see cref="JobExposers.Resources"/> or
	/// <see cref="JobExposers.Errors.Code"/>) are read with
	/// <see cref="PartialObject{T}.GetValues{TField}(Net.Messages.SLDataGateway.DynamicListExposer{T, TField})"/>. Values are looked up by
	/// exposer instance, so read them with the exposers that were included in the query. The identifier is only returned
	/// when <see cref="JobExposers.Id"/> is included.
	/// Selecting orchestration or property settings fields reads the instances they are stored in once per batch of jobs.
	/// <see cref="IPartialPageableRepository{T}.ReadPartialPaged(IPartialQuery{T})"/> returns the same objects in pages of 200.
	/// </remarks>
	public interface IJobsRepository : IRepository<Job>, IPartialPageableRepository<Job>
	{
		/// <summary>
		/// Gets the identifiers for predefined job types.
		/// </summary>
		public JobTypes JobTypes { get; }

		/// <summary>
		/// Validates jobs using shared bulk reads for all referenced objects.
		/// </summary>
		/// <param name="jobs">The jobs to validate.</param>
		/// <returns>A read-only collection containing one validation result per job.</returns>
		IReadOnlyCollection<JobValidationResult> Validate(IEnumerable<Job> jobs);

		/// <summary>
		/// Moves the specified <see cref="Job"/> from draft to tentative state.
		/// </summary>
		/// <param name="job">The job to move.</param>
		/// <returns>The tentative job.</returns>
		Job SaveAsTentative(Job job);

		/// <summary>
		/// Moves the specified job from draft to tentative state.
		/// </summary>
		/// <param name="jobId">The unique identifier of the job to move.</param>
		/// <returns>The tentative job.</returns>
		Job SaveAsTentative(Guid jobId);

		/// <summary>
		/// Moves the specified jobs from draft to tentative state.
		/// </summary>
		/// <param name="jobs">The jobs to move.</param>
		/// <returns>A read-only collection containing the tentative jobs.</returns>
		IReadOnlyCollection<Job> SaveAsTentative(IEnumerable<Job> jobs);

		/// <summary>
		/// Moves the specified jobs from draft to tentative state.
		/// </summary>
		/// <param name="jobIds">The unique identifiers of the jobs to move.</param>
		/// <returns>A read-only collection containing the tentative jobs.</returns>
		IReadOnlyCollection<Job> SaveAsTentative(IEnumerable<Guid> jobIds);

		/// <summary>
		/// Moves the specified <see cref="Job"/> from tentative to confirmed state.
		/// </summary>
		/// <param name="job">The job to confirm.</param>
		/// <returns>The confirmed job.</returns>
		/// <remarks>The job as stored is validated and confirmed; unsaved changes on a passed job are ignored. A job whose core reservation is already running or has ended is moved along with it to running or completed.</remarks>
		Job Confirm(Job job);

		/// <summary>
		/// Moves the specified job from tentative to confirmed state.
		/// </summary>
		/// <param name="jobId">The unique identifier of the job to confirm.</param>
		/// <returns>The confirmed job.</returns>
		/// <remarks>The job as stored is validated and confirmed; unsaved changes on a passed job are ignored. A job whose core reservation is already running or has ended is moved along with it to running or completed.</remarks>
		Job Confirm(Guid jobId);

		/// <summary>
		/// Moves the specified jobs from tentative to confirmed state.
		/// </summary>
		/// <param name="jobs">The jobs to confirm.</param>
		/// <returns>A read-only collection containing the confirmed jobs.</returns>
		/// <remarks>The job as stored is validated and confirmed; unsaved changes on a passed job are ignored. A job whose core reservation is already running or has ended is moved along with it to running or completed.</remarks>
		IReadOnlyCollection<Job> Confirm(IEnumerable<Job> jobs);

		/// <summary>
		/// Moves the specified jobs from tentative to confirmed state.
		/// </summary>
		/// <param name="jobIds">The unique identifiers of the jobs to confirm.</param>
		/// <returns>A read-only collection containing the confirmed jobs.</returns>
		/// <remarks>The job as stored is validated and confirmed; unsaved changes on a passed job are ignored. A job whose core reservation is already running or has ended is moved along with it to running or completed.</remarks>
		IReadOnlyCollection<Job> Confirm(IEnumerable<Guid> jobIds);

		/// <summary>
		/// Moves the specified <see cref="Job"/> from confirmed to running state. The job's pre-roll start time must have
		/// passed and its core reservation must be running.
		/// </summary>
		/// <param name="job">The job to transition to running.</param>
		/// <returns>The running job.</returns>
		Job TransitionToRunning(Job job);

		/// <summary>
		/// Moves the specified job from confirmed to running state. The job's pre-roll start time must have passed and its
		/// core reservation must be running.
		/// </summary>
		/// <param name="jobId">The unique identifier of the job to transition to running.</param>
		/// <returns>The running job.</returns>
		Job TransitionToRunning(Guid jobId);

		/// <summary>
		/// Moves the specified jobs from confirmed to running state. Each job's pre-roll start time must have passed and its
		/// core reservation must be running.
		/// </summary>
		/// <param name="jobs">The jobs to transition to running.</param>
		/// <returns>A read-only collection containing the running jobs.</returns>
		IReadOnlyCollection<Job> TransitionToRunning(IEnumerable<Job> jobs);

		/// <summary>
		/// Moves the specified jobs from confirmed to running state. Each job's pre-roll start time must have passed and its
		/// core reservation must be running.
		/// </summary>
		/// <param name="jobIds">The unique identifiers of the jobs to transition to running.</param>
		/// <returns>A read-only collection containing the running jobs.</returns>
		IReadOnlyCollection<Job> TransitionToRunning(IEnumerable<Guid> jobIds);

		/// <summary>
		/// Moves the specified <see cref="Job"/> from running to completed state. The job's core reservation must have
		/// ended; its status is authoritative even if the job's persisted post-roll end has not yet been updated. A core
		/// reservation that is still running but has reached its end time also counts as ended.
		/// </summary>
		/// <param name="job">The job to transition to completed.</param>
		/// <returns>The completed job.</returns>
		/// <remarks>A confirmed job whose core reservation already ended (because the reservation events were missed) is moved to running and then completed.</remarks>
		Job TransitionToCompleted(Job job);

		/// <summary>
		/// Moves the specified job from running to completed state. The job's core reservation must have ended, which
		/// also means its post-roll end time has passed. A core reservation that is still running but has reached its end
		/// time also counts as ended.
		/// </summary>
		/// <param name="jobId">The unique identifier of the job to transition to completed.</param>
		/// <returns>The completed job.</returns>
		/// <remarks>A confirmed job whose core reservation already ended (because the reservation events were missed) is moved to running and then completed.</remarks>
		Job TransitionToCompleted(Guid jobId);

		/// <summary>
		/// Moves the specified jobs from running to completed state. Each job's core reservation must have ended; its status
		/// is authoritative even if the job's persisted post-roll end has not yet been updated. A core reservation that is
		/// still running but has reached its end time also counts as ended.
		/// </summary>
		/// <param name="jobs">The jobs to transition to completed.</param>
		/// <returns>A read-only collection containing the completed jobs.</returns>
		/// <remarks>A confirmed job whose core reservation already ended (because the reservation events were missed) is moved to running and then completed.</remarks>
		IReadOnlyCollection<Job> TransitionToCompleted(IEnumerable<Job> jobs);

		/// <summary>
		/// Moves the specified jobs from running to completed state. Each job's core reservation must have ended, which
		/// also means its post-roll end time has passed. A core reservation that is still running but has reached its end
		/// time also counts as ended.
		/// </summary>
		/// <param name="jobIds">The unique identifiers of the jobs to transition to completed.</param>
		/// <returns>A read-only collection containing the completed jobs.</returns>
		/// <remarks>A confirmed job whose core reservation already ended (because the reservation events were missed) is moved to running and then completed.</remarks>
		IReadOnlyCollection<Job> TransitionToCompleted(IEnumerable<Guid> jobIds);

		/// <summary>
		/// Cancels the specified <see cref="Job"/>, which must be in the tentative or confirmed state.
		/// </summary>
		/// <param name="job">The job to cancel.</param>
		/// <returns>The canceled job.</returns>
		/// <remarks>Canceling is rejected once the job's core reservation is running or has ended; the job is then moved along with its reservation instead. Canceling a confirmed job is also rejected when its core reservation starts within the next 5 seconds.</remarks>
		Job Cancel(Job job);

		/// <summary>
		/// Cancels the specified job, which must be in the tentative or confirmed state.
		/// </summary>
		/// <param name="jobId">The unique identifier of the job to cancel.</param>
		/// <returns>The canceled job.</returns>
		/// <remarks>Canceling is rejected once the job's core reservation is running or has ended; the job is then moved along with its reservation instead. Canceling a confirmed job is also rejected when its core reservation starts within the next 5 seconds.</remarks>
		Job Cancel(Guid jobId);

		/// <summary>
		/// Cancels the specified jobs, which must be in the tentative or confirmed state.
		/// </summary>
		/// <param name="jobs">The jobs to cancel.</param>
		/// <returns>A read-only collection containing the canceled jobs.</returns>
		/// <remarks>Canceling is rejected once the job's core reservation is running or has ended; the job is then moved along with its reservation instead. Canceling a confirmed job is also rejected when its core reservation starts within the next 5 seconds.</remarks>
		IReadOnlyCollection<Job> Cancel(IEnumerable<Job> jobs);

		/// <summary>
		/// Cancels the specified jobs, which must be in the tentative or confirmed state.
		/// </summary>
		/// <param name="jobIds">The unique identifiers of the jobs to cancel.</param>
		/// <returns>A read-only collection containing the canceled jobs.</returns>
		/// <remarks>Canceling is rejected once the job's core reservation is running or has ended; the job is then moved along with its reservation instead. Canceling a confirmed job is also rejected when its core reservation starts within the next 5 seconds.</remarks>
		IReadOnlyCollection<Job> Cancel(IEnumerable<Guid> jobIds);

		/// <summary>
		/// Returns the specified <see cref="Job"/> from confirmed back to tentative state.
		/// </summary>
		/// <param name="job">The job to return to tentative state.</param>
		/// <returns>The job that was returned to tentative state.</returns>
		/// <remarks>Returning to tentative is rejected once the job's core reservation is running or has ended; the job is then moved along with its reservation instead. It is also rejected when the core reservation starts within the next 5 seconds.</remarks>
		Job ReturnToTentative(Job job);

		/// <summary>
		/// Returns the specified job from confirmed back to tentative state.
		/// </summary>
		/// <param name="jobId">The unique identifier of the job to return to tentative state.</param>
		/// <returns>The job that was returned to tentative state.</returns>
		/// <remarks>Returning to tentative is rejected once the job's core reservation is running or has ended; the job is then moved along with its reservation instead. It is also rejected when the core reservation starts within the next 5 seconds.</remarks>
		Job ReturnToTentative(Guid jobId);

		/// <summary>
		/// Returns the specified jobs from confirmed back to tentative state.
		/// </summary>
		/// <param name="jobs">The jobs to return to tentative state.</param>
		/// <returns>A read-only collection containing the jobs that were returned to tentative state.</returns>
		/// <remarks>Returning to tentative is rejected once the job's core reservation is running or has ended; the job is then moved along with its reservation instead. It is also rejected when the core reservation starts within the next 5 seconds.</remarks>
		IReadOnlyCollection<Job> ReturnToTentative(IEnumerable<Job> jobs);

		/// <summary>
		/// Returns the specified jobs from confirmed back to tentative state.
		/// </summary>
		/// <param name="jobIds">The unique identifiers of the jobs to return to tentative state.</param>
		/// <returns>A read-only collection containing the jobs that were returned to tentative state.</returns>
		/// <remarks>Returning to tentative is rejected once the job's core reservation is running or has ended; the job is then moved along with its reservation instead. It is also rejected when the core reservation starts within the next 5 seconds.</remarks>
		IReadOnlyCollection<Job> ReturnToTentative(IEnumerable<Guid> jobIds);

		/// <summary>
		/// Marks the specified <see cref="Job"/> as completed. The job must be in the draft or tentative state and its end time must lie in the past.
		/// </summary>
		/// <param name="job">The job to mark as completed.</param>
		/// <returns>The completed job.</returns>
		Job MarkAsCompleted(Job job);

		/// <summary>
		/// Marks the specified job as completed. The job must be in the draft or tentative state and its end time must lie in the past.
		/// </summary>
		/// <param name="jobId">The unique identifier of the job to mark as completed.</param>
		/// <returns>The completed job.</returns>
		Job MarkAsCompleted(Guid jobId);

		/// <summary>
		/// Marks the specified jobs as completed. Each job must be in the draft or tentative state and its end time must lie in the past.
		/// </summary>
		/// <param name="jobs">The jobs to mark as completed.</param>
		/// <returns>A read-only collection containing the completed jobs.</returns>
		IReadOnlyCollection<Job> MarkAsCompleted(IEnumerable<Job> jobs);

		/// <summary>
		/// Marks the specified jobs as completed. Each job must be in the draft or tentative state and its end time must lie in the past.
		/// </summary>
		/// <param name="jobIds">The unique identifiers of the jobs to mark as completed.</param>
		/// <returns>A read-only collection containing the completed jobs.</returns>
		IReadOnlyCollection<Job> MarkAsCompleted(IEnumerable<Guid> jobIds);

		/// <summary>
		/// Manually starts the specified <see cref="Job"/>. The job must be in the confirmed state. The pre-roll start (and all node starts) are moved to the current time; the job start is kept when a pre-roll is configured, otherwise it is aligned with the pre-roll start.
		/// </summary>
		/// <param name="job">The job to start.</param>
		/// <returns>The started job.</returns>
		Job Start(Job job);

		/// <summary>
		/// Manually starts the specified job. The job must be in the confirmed state. The pre-roll start (and all node starts) are moved to the current time; the job start is kept when a pre-roll is configured, otherwise it is aligned with the pre-roll start.
		/// </summary>
		/// <param name="jobId">The unique identifier of the job to start.</param>
		/// <returns>The started job.</returns>
		Job Start(Guid jobId);

		/// <summary>
		/// Manually starts the specified jobs. Each job must be in the confirmed state. The pre-roll start (and all node starts) are moved to the current time; the job start is kept when a pre-roll is configured, otherwise it is aligned with the pre-roll start.
		/// </summary>
		/// <param name="jobs">The jobs to start.</param>
		/// <returns>A read-only collection containing the started jobs.</returns>
		IReadOnlyCollection<Job> Start(IEnumerable<Job> jobs);

		/// <summary>
		/// Manually starts the specified jobs. Each job must be in the confirmed state. The pre-roll start (and all node starts) are moved to the current time; the job start is kept when a pre-roll is configured, otherwise it is aligned with the pre-roll start.
		/// </summary>
		/// <param name="jobIds">The unique identifiers of the jobs to start.</param>
		/// <returns>A read-only collection containing the started jobs.</returns>
		IReadOnlyCollection<Job> Start(IEnumerable<Guid> jobIds);

		/// <summary>
		/// Manually starts the specified <see cref="Job"/>. The job must be in the confirmed state. Use <paramref name="options"/> to provide a new start time; it must lie in the future and cannot be later than the job's end time.
		/// </summary>
		/// <param name="job">The job to start.</param>
		/// <param name="options">The options that control how the job is started.</param>
		/// <returns>The started job.</returns>
		Job Start(Job job, JobStartOptions options);

		/// <summary>
		/// Manually starts the specified job. The job must be in the confirmed state. Use <paramref name="options"/> to provide a new start time; it must lie in the future and cannot be later than the job's end time.
		/// </summary>
		/// <param name="jobId">The unique identifier of the job to start.</param>
		/// <param name="options">The options that control how the job is started.</param>
		/// <returns>The started job.</returns>
		Job Start(Guid jobId, JobStartOptions options);

		/// <summary>
		/// Manually starts the specified jobs. Each job must be in the confirmed state. Use <paramref name="options"/> to provide a new start time; it must lie in the future and cannot be later than each job's end time.
		/// </summary>
		/// <param name="jobs">The jobs to start.</param>
		/// <param name="options">The options that control how the jobs are started.</param>
		/// <returns>A read-only collection containing the started jobs.</returns>
		IReadOnlyCollection<Job> Start(IEnumerable<Job> jobs, JobStartOptions options);

		/// <summary>
		/// Manually starts the specified jobs. Each job must be in the confirmed state. Use <paramref name="options"/> to provide a new start time; it must lie in the future and cannot be later than each job's end time.
		/// </summary>
		/// <param name="jobIds">The unique identifiers of the jobs to start.</param>
		/// <param name="options">The options that control how the jobs are started.</param>
		/// <returns>A read-only collection containing the started jobs.</returns>
		IReadOnlyCollection<Job> Start(IEnumerable<Guid> jobIds, JobStartOptions options);

		/// Stops the specified running <see cref="Job"/> early. The job must be in the running state and must not be running in its pre-roll or post-roll. The end time is set to the current time. If a post-roll is configured, its end time is kept; otherwise the post-roll end is aligned with the new end time.
		/// <param name="job">The job to stop.</param>
		/// <returns>The stopped job.</returns>
		Job Stop(Job job);

		/// Stops the specified running job early. The job must be in the running state and must not be running in its pre-roll or post-roll. The end time is set to the current time. If a post-roll is configured, its end time is kept; otherwise the post-roll end is aligned with the new end time.
		/// <param name="jobId">The unique identifier of the job to stop.</param>
		/// <returns>The stopped job.</returns>
		Job Stop(Guid jobId);

		/// Stops the specified running jobs early. Each job must be in the running state and must not be running in its pre-roll or post-roll. The end time is set to the current time. If a post-roll is configured, its end time is kept; otherwise the post-roll end is aligned with the new end time.
		/// <param name="jobs">The jobs to stop.</param>
		/// <returns>A read-only collection containing the stopped jobs.</returns>
		IReadOnlyCollection<Job> Stop(IEnumerable<Job> jobs);

		/// Stops the specified running jobs early. Each job must be in the running state and must not be running in its pre-roll or post-roll. The end time is set to the current time. If a post-roll is configured, its end time is kept; otherwise the post-roll end is aligned with the new end time.
		/// <param name="jobIds">The unique identifiers of the jobs to stop.</param>
		/// <returns>A read-only collection containing the stopped jobs.</returns>
		IReadOnlyCollection<Job> Stop(IEnumerable<Guid> jobIds);

		/// <summary>
		/// Stops the specified running <see cref="Job"/> early. The job must be in the running state and must not be running in its pre-roll or post-roll. The end time is set to the current time. Use <paramref name="options"/> to provide a new post-roll end time; it must lie sufficiently in the future.
		/// </summary>
		/// <param name="job">The job to stop.</param>
		/// <param name="options">The options that control how the job is stopped.</param>
		/// <returns>The stopped job.</returns>
		Job Stop(Job job, JobStopOptions options);

		/// <summary>
		/// Stops the specified running job early. The job must be in the running state and must not be running in its pre-roll or post-roll. The end time is set to the current time. Use <paramref name="options"/> to provide a new post-roll end time; it must lie sufficiently in the future.
		/// </summary>
		/// <param name="jobId">The unique identifier of the job to stop.</param>
		/// <param name="options">The options that control how the job is stopped.</param>
		/// <returns>The stopped job.</returns>
		Job Stop(Guid jobId, JobStopOptions options);

		/// <summary>
		/// Stops the specified running jobs early. Each job must be in the running state and must not be running in its pre-roll or post-roll. The end time is set to the current time. Use <paramref name="options"/> to provide a new post-roll end time; it must lie sufficiently in the future.
		/// </summary>
		/// <param name="jobs">The jobs to stop.</param>
		/// <param name="options">The options that control how the jobs are stopped.</param>
		/// <returns>A read-only collection containing the stopped jobs.</returns>
		IReadOnlyCollection<Job> Stop(IEnumerable<Job> jobs, JobStopOptions options);

		/// <summary>
		/// Stops the specified running jobs early. Each job must be in the running state and must not be running in its pre-roll or post-roll. The end time is set to the current time. Use <paramref name="options"/> to provide a new post-roll end time; it must lie sufficiently in the future.
		/// </summary>
		/// <param name="jobIds">The unique identifiers of the jobs to stop.</param>
		/// <param name="options">The options that control how the jobs are stopped.</param>
		/// <returns>A read-only collection containing the stopped jobs.</returns>
		IReadOnlyCollection<Job> Stop(IEnumerable<Guid> jobIds, JobStopOptions options);

		/// <summary>
		/// Set the state of a specific orchestration event for a job. A failed event adds or updates its LIV10x error on the job, also when the job is completed or canceled; a succeeded event is ignored.
		/// </summary>
		/// <param name="id">The unique identifier of the job.</param>
		/// <param name="updateDetails">An object containing the new state information and any associated metadata. Cannot be null.</param>
		void SetOrchestrationState(Guid id, OrchestrationUpdateDetails updateDetails);

		/// <summary>
		/// Reports that the Resource Manager could not run the start actions of the job's reservation, for example because
		/// the element of a resource was not active. Adds or updates the <see cref="StartActionsFailedJobValidationError"/>
		/// (<c>J107</c>) on the job and flags the resource nodes of the failing resources (<see cref="JobResourceNode.HasError"/>).
		/// The job state is not changed. A job update keeps the error; <see cref="JobValidationResult.SyncToJob"/> removes it
		/// once every resource of the job is available again, and the transition of the job to running removes it as well.
		/// </summary>
		/// <param name="jobId">The unique identifier of the job.</param>
		/// <param name="failures">The failures reported by the Resource Manager. Must contain at least one failure.</param>
		/// <exception cref="ArgumentException">Thrown when <paramref name="jobId"/> is <see cref="Guid.Empty"/> or <paramref name="failures"/> is empty or contains <see langword="null"/>.</exception>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="failures"/> is <see langword="null"/>.</exception>
		/// <exception cref="MediaOpsException">Thrown when the job does not exist or could not be saved.</exception>
		void ReportStartActionsFailure(Guid jobId, IEnumerable<StartActionsFailure> failures);

		/// <summary>
		/// Deletes the specified <see cref="Job"/> using the provided <see cref="JobDeleteOptions"/>.
		/// </summary>
		/// <param name="job">The job to delete.</param>
		/// <param name="options">Options specifying how the job should be deleted.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="job"/> or <paramref name="options"/> is <c>null</c>.</exception>
		/// <exception cref="MediaOpsException">Thrown when the deletion operation fails for the specified job.</exception>
		void Delete(Job job, JobDeleteOptions options);

		/// <summary>
		/// Deletes the job with the specified identifier using the provided <see cref="JobDeleteOptions"/>.
		/// </summary>
		/// <param name="jobId">The unique identifier of the job to delete.</param>
		/// <param name="options">Options specifying how the job should be deleted.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <c>null</c>.</exception>
		/// <exception cref="MediaOpsException">Thrown when the deletion operation fails for the specified job.</exception>
		void Delete(Guid jobId, JobDeleteOptions options);

		/// <summary>
		/// Deletes the specified jobs using the provided <see cref="JobDeleteOptions"/>.
		/// </summary>
		/// <param name="jobs">The jobs to delete.</param>
		/// <param name="options">Options specifying how the jobs should be deleted.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="jobs"/> or <paramref name="options"/> is <c>null</c>.</exception>
		/// <exception cref="MediaOpsBulkException{Guid}">Thrown when the bulk deletion operation fails for one or more jobs.</exception>
		void Delete(IEnumerable<Job> jobs, JobDeleteOptions options);

		/// <summary>
		/// Deletes the jobs with the specified identifiers using the provided <see cref="JobDeleteOptions"/>.
		/// </summary>
		/// <param name="jobIds">The unique identifiers of the jobs to delete.</param>
		/// <param name="options">Options specifying how the jobs should be deleted.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="jobIds"/> or <paramref name="options"/> is <c>null</c>.</exception>
		/// <exception cref="MediaOpsBulkException{Guid}">Thrown when the bulk deletion operation fails for one or more jobs.</exception>
		void Delete(IEnumerable<Guid> jobIds, JobDeleteOptions options);
	}
}
