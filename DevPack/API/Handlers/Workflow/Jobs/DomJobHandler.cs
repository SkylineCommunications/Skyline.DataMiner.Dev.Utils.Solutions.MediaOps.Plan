namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Solutions.Categories.API;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Extensions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM;
	using Skyline.DataMiner.Utils.DOM.Extensions;

	using DomConfiguration = Storage.DOM.SlcWorkflow.ConfigurationInstance;
	using DomJob = Storage.DOM.SlcWorkflow.JobsInstance;
	using DomResource = Storage.DOM.SlcResource_Studio.ResourceInstance;

	internal class DomJobHandler : DomInstanceApiObjectValidator<DomJob>
	{
		// Stopping and completing a job follow shortly after it started running, and that transition can hold the job
		// lock for longer than the default lock attempts take.
		private static readonly TimeSpan ReservationEndLockMaxWait = TimeSpan.FromSeconds(15);

		private readonly MediaOpsPlanApi planApi;
		private readonly DateTimeOffset currentTime;

		// Definition cache scoped to this handler's operation. Created fresh for every create/update so it never
		// outlives a single operation and cannot become stale, while still being shared by every resolver built
		// during the operation so the definitions are read at most once.
		private readonly ReferenceDefinitionCache referenceDefinitions;

		private readonly HashSet<Guid> jobIdsWithCoreChanges = new HashSet<Guid>();
		private JobState synchronizationPreviousState;

		// Set for a state synchronization, which must let the exceptions that end the calling script through.
		private bool rethrowScriptTermination;

		// The jobs this call moved to Running because their reservation was Ongoing, with their Running instance.
		private readonly Dictionary<Guid, DomJob> domJobsMovedToRunningById = new Dictionary<Guid, DomJob>();

		private readonly Dictionary<Guid, ResolvedReferenceCache> resolvedReferencesByJobId = new Dictionary<Guid, ResolvedReferenceCache>();

		private readonly Dictionary<Guid, List<OrchestrationSettings>> orchestrationSettingsByJobId = new Dictionary<Guid, List<OrchestrationSettings>>();

		private readonly OrchestrationSettingsReferences settingsReferences = new OrchestrationSettingsReferences();

		private Dictionary<Guid, Resource> resourcesById = new Dictionary<Guid, Resource>();

		private Dictionary<Guid, ResourcePool> resourcePoolsById = new Dictionary<Guid, ResourcePool>();

		private DomJobHandler(MediaOpsPlanApi planApi)
			: this(planApi, DateTimeOffset.UtcNow)
		{
		}

		private DomJobHandler(MediaOpsPlanApi planApi, DateTimeOffset currentTime)
		{
			this.planApi = planApi ?? throw new ArgumentNullException(nameof(planApi));
			this.currentTime = currentTime;
			this.referenceDefinitions = new ReferenceDefinitionCache(planApi);
		}

		internal static bool TryCreateOrUpdate(MediaOpsPlanApi planApi, ICollection<Job> apiJobs, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new DomJobHandler(planApi);
			handler.CreateOrUpdate(apiJobs);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryDelete(MediaOpsPlanApi planApi, ICollection<Job> apiJobs, out DomInstanceBulkOperationResult<DomJob> result, JobDeleteOptions options = null)
		{
			var handler = new DomJobHandler(planApi);
			handler.Delete(apiJobs, options ?? new JobDeleteOptions());

			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TrySaveAsTentative(MediaOpsPlanApi planApi, ICollection<Job> apiJobs, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new DomJobHandler(planApi);
			handler.SaveAsTentative(apiJobs);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryConfirm(MediaOpsPlanApi planApi, ICollection<Job> apiJobs, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new DomJobHandler(planApi);
			handler.Confirm(apiJobs);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryCancel(MediaOpsPlanApi planApi, ICollection<Job> apiJobs, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new DomJobHandler(planApi);
			handler.Cancel(apiJobs);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryReturnToTentative(MediaOpsPlanApi planApi, ICollection<Job> apiJobs, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new DomJobHandler(planApi);
			handler.ReturnToTentative(apiJobs);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryMarkAsCompleted(MediaOpsPlanApi planApi, ICollection<Job> apiJobs, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new DomJobHandler(planApi);
			handler.MarkAsCompleted(apiJobs);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryStart(MediaOpsPlanApi planApi, ICollection<Job> apiJobs, out DomInstanceBulkOperationResult<DomJob> result, JobStartOptions options = null)
		{
			var handler = new DomJobHandler(planApi);
			handler.Start(apiJobs, options ?? new JobStartOptions());

			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryTransitionToRunning(MediaOpsPlanApi planApi, ICollection<Job> apiJobs, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new DomJobHandler(planApi);
			handler.TransitionToRunning(apiJobs);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryTransitionToCompleted(MediaOpsPlanApi planApi, ICollection<Job> apiJobs, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new DomJobHandler(planApi);
			handler.TransitionToCompleted(apiJobs);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TrySynchronizeState(MediaOpsPlanApi planApi, Guid jobId, out JobState previousState, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new DomJobHandler(planApi) { rethrowScriptTermination = true };
			handler.SynchronizeState(jobId);
			previousState = handler.synchronizationPreviousState;
			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);
			return !result.HasFailures;
		}

		private void SynchronizeState(Guid jobId)
		{
			// The job is only needed for its lock, so it isn't read here; the stored job is read under the lock.
			var lockResult = planApi.LockManager.LockAndExecute([new Job(jobId)], SynchronizeStateLocked);
			ReportError(lockResult);
		}

		private void SynchronizeStateLocked(ICollection<Job> jobs)
		{
			var job = jobs.Single();
			var stored = planApi.DomHelpers.SlcWorkflowHelper.GetJobs([job.Id]).FirstOrDefault();
			if (stored == null)
			{
				ReportError(job.Id, new JobNotFoundError { Id = job.Id, ErrorMessage = $"Job with ID '{job.Id}' no longer exists." });
				return;
			}

			var state = stored.Status;
			synchronizationPreviousState = EnumExtensions.MapEnum<Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum, JobState>(state);
			var confirmed = Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Confirmed;
			var running = Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Running;
			var completed = Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Completed;
			if (state != confirmed && state != running)
			{
				ReportSuccess(stored);
				return;
			}

			var reservations = JobReservationLookup.GetReservationsByJobId(planApi, [job.Id]);
			if (!reservations.TryGetValue(job.Id, out var matches) || matches.Count != 1)
			{
				ReportError(job.Id, new JobReservationNotFoundError
				{
					Id = job.Id,
					ErrorMessage = $"Expected exactly one core reservation for job '{job.Id}', but found {(matches?.Count ?? 0)}.",
				});
				return;
			}

			var reservation = matches[0];
			var now = DateTime.UtcNow;
			if ((reservation.Status == Net.Messages.ReservationStatus.Confirmed && state != confirmed)
				|| (reservation.Status != Net.Messages.ReservationStatus.Confirmed
					&& reservation.Status != Net.Messages.ReservationStatus.Ongoing
					&& reservation.Status != Net.Messages.ReservationStatus.Ended
					&& reservation.Status != Net.Messages.ReservationStatus.Interrupted)
				|| (reservation.Status == Net.Messages.ReservationStatus.Interrupted && state == running && reservation.TimeRange.Start > now))
			{
				ReportError(job.Id, new JobInvalidStateError
				{
					Id = job.Id,
					ErrorMessage = $"Cannot reconcile job '{job.Id}' in state '{state}' with reservation state '{reservation.Status}'.",
				});
				return;
			}

			var ended = reservation.Status == Net.Messages.ReservationStatus.Ended
				|| (reservation.Status == Net.Messages.ReservationStatus.Ongoing && reservation.TimeRange.Stop <= now + CoreJobHandler.ReservationEndTolerance)
				|| (reservation.Status == Net.Messages.ReservationStatus.Interrupted && reservation.TimeRange.Stop <= now);
			var started = ended || reservation.Status == Net.Messages.ReservationStatus.Ongoing
				|| (reservation.Status == Net.Messages.ReservationStatus.Interrupted && reservation.TimeRange.Start <= now);

			if (state == confirmed && started)
			{
				if (!TryTransitionDomJob(stored, Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Confirmed_To_Running, [running, completed], out stored, out var error))
				{
					ReportError(job.Id, new JobInvalidStateError { Id = job.Id, ErrorMessage = $"Failed to synchronize job to Running: {error}" });
					return;
				}

				// The reservation did start, so a start actions failure that was reported for it no longer applies.
				stored = RemoveStartActionsFailureError(stored);
			}

			if (stored.Status == running && ended)
			{
				if (!TryTransitionDomJob(stored, Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Running_To_Completed, [completed], out stored, out var error))
				{
					ReportError(job.Id, new JobInvalidStateError { Id = job.Id, ErrorMessage = $"Failed to synchronize job to Completed: {error}" });
					return;
				}
			}

			ReportSuccess(stored);
		}

		internal static bool TryStop(MediaOpsPlanApi planApi, ICollection<Job> apiJobs, out DomInstanceBulkOperationResult<DomJob> result, JobStopOptions options = null)
		{
			var handler = new DomJobHandler(planApi);
			handler.Stop(apiJobs, options ?? new JobStopOptions());

			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		// Bypasses update validation, reservation and Live sync so it also works on completed/canceled or otherwise invalid jobs.
		internal static bool TrySetError(MediaOpsPlanApi planApi, Guid jobId, JobError error, out bool changed, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new DomJobHandler(planApi);
			changed = handler.SetError(jobId, error);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		private bool SetError(Guid jobId, JobError error)
		{
			if (jobId == Guid.Empty)
			{
				throw new ArgumentException("The job ID cannot be empty.", nameof(jobId));
			}

			if (error == null)
			{
				throw new ArgumentNullException(nameof(error));
			}

			// The job is only needed for its lock, so it isn't read here; the stored job is read under the lock.
			var changed = false;
			var lockResult = planApi.LockManager.LockAndExecute([new Job(jobId)], jobs => changed = SetErrorLocked(jobs.Single(), error));
			ReportError(lockResult);

			return changed;
		}

		private bool SetErrorLocked(Job apiJob, JobError error)
		{
			return WriteStoredJobLocked(apiJob.Id, storedJob => ApplyErrorSection(storedJob, error));
		}

		// Re-reads the stored job under the lock, lets applyChanges change it and writes it, so only what applyChanges
		// changed is written on the latest stored job. applyChanges is called again on the re-read job after a retry, so it
		// must derive its changes from the job it gets only, and returns false when nothing changed (nothing is written).
		// Returns whether the job was written.
		private bool WriteStoredJobLocked(Guid jobId, Func<DomJob, bool> applyChanges)
		{
			// A status transition can only land between the re-read and the write when it doesn't wait for the job lock, so
			// a few quick attempts are enough and keep the lock short.
			const int maxAttempts = 3;
			const int retryDelayMs = 100;

			for (int attempt = 1; ; attempt++)
			{
				var storedJob = planApi.DomHelpers.SlcWorkflowHelper.GetJobs([jobId]).FirstOrDefault();
				if (storedJob == null)
				{
					ReportError(jobId, new JobNotFoundError { ErrorMessage = $"Job with ID '{jobId}' no longer exists.", Id = jobId });
					return false;
				}

				if (!applyChanges(storedJob))
				{
					ReportSuccess(storedJob);
					return false;
				}

				planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.TryCreateOrUpdateInBatches([storedJob.ToInstance()], out var domResult);

				// A status transition that lands between the re-read and the write rejects the write, so re-read and retry.
				if (attempt < maxAttempts && HasOnlyStatusChangeFailures(domResult))
				{
					System.Threading.Thread.Sleep(retryDelayMs);
					continue;
				}

				foreach (var id in domResult.UnsuccessfulIds)
				{
					ReportError(id.Id);

					if (domResult.TraceDataPerItem.TryGetValue(id, out var traceData))
					{
						var mediaOpsTraceData = new MediaOpsTraceData();
						mediaOpsTraceData.Add(new MediaOpsErrorData() { ErrorMessage = traceData.ToString() });

						PassTraceData(id.Id, mediaOpsTraceData);
					}
				}

				ReportSuccess(domResult.SuccessfulItems.Select(x => new DomJob(x)).ToArray());
				return domResult.SuccessfulItems.Count > 0;
			}
		}

		// Adds or updates the error section of the error's code (removing duplicate sections of that code) and returns
		// whether the job changed.
		private static bool ApplyErrorSection(DomJob storedJob, JobError error)
		{
			var existingSections = storedJob.Errors.Where(x => x.ErrorCode == error.Code).ToList();
			if (existingSections.Count == 1 && existingSections[0].ErrorMessage == error.Message)
			{
				return false;
			}

			if (existingSections.Count == 0)
			{
				storedJob.Errors.Add(new Storage.DOM.SlcWorkflow.ErrorsSection
				{
					ErrorCode = error.Code,
					ErrorMessage = error.Message,
				});
			}
			else
			{
				existingSections[0].ErrorMessage = error.Message;
				foreach (var duplicate in existingSections.Skip(1))
				{
					storedJob.Errors.Remove(duplicate);
				}
			}

			return true;
		}

		// Bypasses update validation, reservation and Live sync, like TrySetError, so only the start actions failure error and
		// the error state of the resource nodes are written.
		internal static bool TryReportStartActionsFailure(MediaOpsPlanApi planApi, Guid jobId, ICollection<StartActionsFailure> failures, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new DomJobHandler(planApi);
			handler.ReportStartActionsFailure(jobId, failures);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		private void ReportStartActionsFailure(Guid jobId, ICollection<StartActionsFailure> failures)
		{
			if (jobId == Guid.Empty)
			{
				throw new ArgumentException("The job ID cannot be empty.", nameof(jobId));
			}

			if (failures == null)
			{
				throw new ArgumentNullException(nameof(failures));
			}

			// The job is only needed for its lock, so it isn't read here; the stored job is read under the lock.
			var lockResult = planApi.LockManager.LockAndExecute([new Job(jobId)], jobs => WriteStoredJobLocked(jobs.Single().Id, storedJob => ApplyStartActionsFailure(storedJob, failures)));
			ReportError(lockResult);
		}

		// The failures are mapped onto the resource nodes and ActionRequired is recalculated on a Job built from the stored
		// job, after which only the start actions failure error, the node error states and the action needed flag are copied
		// onto the stored job, like SetError only writes the error section.
		private bool ApplyStartActionsFailure(DomJob storedJob, ICollection<StartActionsFailure> failures)
		{
			// SRM runs the failure script asynchronously, so the job can already have been started, stopped or canceled
			// by the time it arrives; the failed start no longer applies then.
			if (storedJob.Status != Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Confirmed)
			{
				planApi.Logger.Information(this, $"Ignored the start actions failure of job {storedJob.ID.Id}, because the job is {storedJob.Status} instead of Confirmed.");
				return false;
			}

			var job = new Job(planApi, storedJob);
			StartActionsFailureReport.Apply(planApi, job, failures);
			job.ActionRequired = RequiresAction(new ConfigurationStateCalculator(planApi, planApi.LiveApi, [job]), job);

			var changed = ApplyErrorSection(storedJob, job.Errors.Single(x => x.Code == StartActionsFailedJobValidationError.ErrorCode));

			var hasErrorByNodeId = job.NodeGraph.Nodes.OfType<JobResourceNode>()
				.Where(node => node.Id != null)
				.GroupBy(node => node.Id)
				.ToDictionary(group => group.Key, group => group.First().HasError);
			foreach (var section in storedJob.Nodes)
			{
				if (section.NodeID == null || !hasErrorByNodeId.TryGetValue(section.NodeID, out var hasError))
				{
					continue;
				}

				var expected = JobResourceNode.ToResourceSelectState(hasError);
				if (section.ResourceSelectState != expected)
				{
					section.ResourceSelectState = expected;
					changed = true;
				}
			}

			if (storedJob.JobInfo.ActionNeeded != job.ActionRequired)
			{
				storedJob.JobInfo.ActionNeeded = job.ActionRequired;
				changed = true;
			}

			return changed;
		}

		// A job that starts after all no longer has a failed start. The job is revalidated like an update, so the node errors
		// that were only kept for the failure are cleared too. This is best effort: the job did transition, so a failed write
		// is only logged and the next validation (SyncToJob) removes the error instead.
		private DomJob RemoveStartActionsFailureError(DomJob domJob)
		{
			if (!domJob.Errors.Any(x => x.ErrorCode == StartActionsFailedJobValidationError.ErrorCode))
			{
				return domJob;
			}

			try
			{
				var job = new Job(planApi, domJob);
				job.RemoveError(StartActionsFailedJobValidationError.ErrorCode);
				ClearResolvedValidationErrors([job]);

				planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.TryCreateOrUpdateInBatches([job.GetInstanceWithChanges().ToInstance()], out var domResult);
				if (domResult.SuccessfulItems.Count > 0)
				{
					return new DomJob(domResult.SuccessfulItems.Single());
				}

				planApi.Logger.Warning(this, $"Failed to remove the start actions failure error from job {domJob.ID.Id}.");
			}
			catch (Exception ex) when (!rethrowScriptTermination || !ex.IsScriptTermination())
			{
				planApi.Logger.Warning(this, $"Failed to remove the start actions failure error from job {domJob.ID.Id}: {ex}");
			}

			return domJob;
		}

		private void CreateOrUpdate(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			// The validations below and the default job equality used to split the jobs touch the orchestration settings
			// of every job and node, so they are read up front in a single batch.
			Job.LoadOrchestrationSettings(apiJobs);

			var toCreate = apiJobs.Where(x => x.IsNew).ToList();
			var toUpdate = apiJobs.Except(toCreate).ToList();

			ValidateIdsNotInUse(toCreate);
			ValidateKeys(toCreate);
			AssignKeys(toCreate);
			AssignNames(toCreate);
			ValidateStateForUpdateAction(toUpdate);

			ValidateNames(apiJobs);
			ValidateCategories(apiJobs);
			ValidateRecurringJobIds(apiJobs);
			ValidateTimings(apiJobs);
			ValidatePreRoll(apiJobs);
			ValidatePostRoll(apiJobs);
			ValidateStateTimings(apiJobs);

			// This runs before ApplyNodeTimings because that call restores swapped-out nodes into the graph, which
			// would hide the very changes this validation reports.
			ValidateNoNodeGraphChangesInPostRoll(apiJobs);

			// Apply the node timings before validating the node graph so that restored/added/changed nodes are part of
			// the whole-graph validation, and before the lock's GetJobsWithChanges so the DOM snapshots capture them.
			// Only valid jobs are touched so invalid job-level timings are not propagated onto the nodes. The application
			// is idempotent, so a job whose timings did not change produces no node-timing diff (and no spurious conflict).
			ApplyNodeTimings(apiJobs.Where(IsValid).ToList());

			ValidateNodeGraph(apiJobs);
			ValidateNodeResourceRequirements(apiJobs);
			ValidateNoResourcePoolNodeForLiveJob(apiJobs);
			ValidateReferences(apiJobs);
			ValidateDescription(apiJobs);
			ValidateNotes(apiJobs);
			ValidateRelationshipEndpoints(apiJobs);

			// The configuration state of the nodes and the action needed flag of the job are stored on the DOM instance so
			// they can be queried without recalculating them. They are refreshed here, before the instances with changes are
			// built, so every create or update persists the state of the orchestration settings that is being saved.
			ApplyConfigurationStates(apiJobs.Where(IsValid).ToList());

			var lockResult = planApi.LockManager.LockAndExecute(apiJobs.Where(IsValid).ToList(), CreateOrUpdateLocked);
			ReportError(lockResult);
		}

		private void ApplyConfigurationStates(ICollection<Job> apiJobs)
		{
			// A single calculator is used for all jobs so the parameter definitions and orchestration scripts that are
			// referenced by the jobs are read in one batch and are shared between them.
			var calculator = new ConfigurationStateCalculator(planApi, planApi.LiveApi, apiJobs);

			foreach (var job in apiJobs)
			{
				foreach (var node in job.NodeGraph.Nodes)
				{
					node.ConfigurationState = calculator.GetNodeConfigurationState(node);
				}

				job.ConfigurationState = calculator.GetJobConfigurationState(job);
				job.ActionRequired = RequiresAction(calculator, job);
			}
		}

		// A node that is still linked to a resource pool has no resource assigned yet and a resource node that is flagged
		// with an error (a quarantined resource) has to be swapped, so both require a manual action, just like a job or
		// node that is missing mandatory values.
		private static bool RequiresAction(ConfigurationStateCalculator calculator, Job job)
		{
			return calculator.HasMissingMandatoryValues(job)
				|| job.NodeGraph.Nodes.OfType<IResourcePoolNode>().Any()
				|| job.NodeGraph.Nodes.OfType<JobResourceNode>().Any(node => node.HasError);
		}

		private void CreateOrUpdateLocked(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			var toCreate = apiJobs.Where(x => x.IsNew).ToList();

			var storedJobsById = ValidateStoredStateForUpdateAction(apiJobs.Except(toCreate).ToList());
			var toUpdate = apiJobs.Except(toCreate).Where(IsValid).ToList();

			// The change handling merges into the stored jobs, so the settings they reference are remembered first.
			foreach (var storedJob in storedJobsById.Values)
			{
				settingsReferences.CaptureStored(storedJob.ID.Id, OrchestrationSettingsReferences.GetIds(storedJob));
			}

			var changeResults = GetJobsWithChanges(toUpdate, storedJobsById);

			// A single wrapper per merged instance, shared by the timing re-validation and the error re-validation
			// below. Wrapping the same DOM instance a second time re-parses all of its sections without yielding an
			// independent copy, so both steps operate on the same object anyway.
			var mergedDomJobsById = changeResults
				.Where(IsValid)
				.ToDictionary(x => x.Id, x => new DomJob(x.Instance));

			ValidateNoLongerReferencedOrchestrationSettings(toUpdate, mergedDomJobsById);

			// Re-validate the timing chain on the merged result while holding the lock. The pre-lock validation ran
			// against this user's own snapshot, but a concurrent user may have changed a different timing field that
			// only became visible after the merge. This check is baseline-independent: it asserts the absolute
			// ordering invariants (PreRollStart <= Start <= End <= PostRollEnd) of the merged window and is only run
			// when this user actually changed a timing field.
			ValidateMergedTimings(toUpdate, changeResults, mergedDomJobsById);

			// A reservation only mirrors the job's name, timings, nodes and the capabilities and capacities of the node
			// configurations; all other fields are metadata that have no impact on the core reservation. Only mark jobs
			// where one of these actually changed so the CoreJobHandler is not invoked for metadata-only updates.
			var jobsWithReservationChanges = toUpdate.Where(x =>
				IsValid(x)
				&& (changeResults.Any(y => y.Id == x.Id && HasReservationImpactingChanges(y)) || HasOrchestrationChanges(x)));

			foreach (var job in jobsWithReservationChanges)
			{
				MarkAsJobWithCoreChanges(job);
			}

			// Determined before anything is persisted: saving refreshes the baselines this comparison relies on.
			var linkOnlyJobIds = new HashSet<Guid>(toUpdate
				.Where(x => IsValid(x) && HasOnlyLinkChanges(x, changeResults))
				.Select(x => x.Id));

			// Validated but not yet written: the settings are persisted only after the core reservation accepted the
			// change, so a refused reservation leaves no changed settings behind on the nodes.
			var orchestrationSettingsByJob = ValidateOrchestrationSettings(apiJobs.Where(IsValid).ToList());

			CreateOrUpdatePropertySettingCollections(apiJobs.Where(IsValid).ToList());
			CreateOrUpdateJobRelationships(apiJobs.Where(IsValid).ToList());

			var toCreateDomInstances = toCreate
				.Where(IsValid)
				.Select(x => x.GetInstanceWithChanges())
				.ToList();

			// Re-validate against the lock-merged DOM jobs so resolved validation errors are cleared from the exact
			// instance that will be persisted, without requiring a second DOM update afterwards.
			var mergedDomJobs = changeResults
				.Where(IsValid)
				.Select(x => mergedDomJobsById[x.Id])
				.ToList();

			// The orchestration settings are not in storage yet, so they are seeded into the parse path. Without this
			// the rehydrated jobs would fall back to the stored (or, for a node that was just added, a missing)
			// configuration and would be persisted pointing at settings that do not match what is being saved. The
			// scope is closed again before anything is written, so the settings handler still compares against storage.
			// The settings are read lazily, so they are loaded while the seeded scope is still open.
			List<Job> changedJobs;
			using (planApi.DomHelpers.SlcWorkflowHelper.BeginConfigurationScope(
				configurationsToSeed: CollectConfigurationInstances(orchestrationSettingsByJob)))
			{
				changedJobs = mergedDomJobs
					.Select(x => new Job(planApi, x))
					.ToList();

				Job.LoadOrchestrationSettings(changedJobs);
			}

			// The core reservations are updated before the re-validation, because that validation reads the reservation
			// of every job. A change that resolves a reservation error (for example a swapped resource that lifts a
			// quarantine) is only visible on the reservation once it is synchronized, so validating first would keep
			// reporting the error that this update just resolved.
			var failedJobIds = UpdateCoreReservations(toCreateDomInstances
				.Concat(changedJobs.Select(x => x.GetInstanceWithChanges()))
				.ToList());

			// A job whose settings could not be written must not have its instance persisted either, otherwise it would
			// point at settings that do not exist or that still hold the previous configuration. Jobs rejected earlier in
			// the save (for example by the settings validation) are not persisted, so neither are their settings.
			var jobIdsToSkip = new HashSet<Guid>(failedJobIds.Concat(TraceDataPerItem.Keys));
			failedJobIds.UnionWith(PersistOrchestrationSettings(orchestrationSettingsByJob, jobIdsToSkip));

			ClearResolvedValidationErrors(changedJobs.Where(x => !failedJobIds.Contains(x.Id)).ToList());

			// GetInstanceWithChanges is called again so the errors and the action-needed flag that the re-validation
			// just updated are applied to the instances that are about to be persisted.
			var domJobsToPersist = toCreateDomInstances
				.Concat(changedJobs.Select(x => x.GetInstanceWithChanges()))
				.Where(x => !failedJobIds.Contains(x.ID.Id))
				.ToList();

			CreateOrUpdateDomJobs(domJobsToPersist);

			RemoveUnreferencedOrchestrationSettings(domJobsToPersist);

			// Register the category items only after the job DOM instances are persisted so the Categories app is not
			// left with items pointing to jobs that failed to be created or updated.
			CreateOrUpdateCategoryItems(apiJobs.Where(IsValid).ToList());

			// Synchronize MediaOps Live from the persisted instances so Live reflects the merged result rather than this
			// user's in-memory snapshot, which may miss a concurrent edit that the lock-merge preserved.
			SyncLiveOrchestration(SuccessfulItems
				.Where(x => !linkOnlyJobIds.Contains(x.ID.Id))
				.Select(x => new Job(planApi, x))
				.ToList());
		}

		// Runs after the jobs are written, so settings are only removed once nothing references them anymore. A node that
		// was removed from or swapped out of a running job is kept in its graph as history, so it keeps its settings.
		private void RemoveUnreferencedOrchestrationSettings(ICollection<DomJob> savedDomJobs)
		{
			var idsToRemove = savedDomJobs
				.Where(x => SuccessfulIds.Contains(x.ID.Id))
				.SelectMany(x => settingsReferences.GetNoLongerReferenced(x.ID.Id, OrchestrationSettingsReferences.GetIds(x)))
				.Concat(settingsReferences.GetCreatedForOwnersNotSaved(SuccessfulIds.Contains))
				.ToList();

			DomWorkflowOrchestrationSettingsHandler.RemoveUnreferenced(planApi, idsToRemove);
		}

		// Checked on the merged jobs before anything is written, because the removal that follows the save would
		// otherwise silently discard a change someone else saved to those settings after this caller read them.
		private void ValidateNoLongerReferencedOrchestrationSettings(ICollection<Job> apiJobs, IReadOnlyDictionary<Guid, DomJob> mergedDomJobsById)
		{
			var jobsById = apiJobs.ToDictionary(x => x.Id);

			var changed = settingsReferences.GetNoLongerReferencedAndChangedSinceRead(
				mergedDomJobsById.Select(x => (x.Key, OrchestrationSettingsReferences.GetIds(x.Value))),
				(jobId, settingsId) => jobsById[jobId].GetReadOrchestrationSettings(settingsId),
				ids => planApi.DomHelpers.SlcWorkflowHelper.GetConfigurations(ids));

			foreach (var (jobId, settingsId) in changed)
			{
				ReportError(jobId, OrchestrationSettingsReferences.CreateChangedSinceReadError(settingsId));
			}
		}

		private void ClearResolvedValidationErrors(ICollection<Job> jobs)
		{
			if (jobs.Count == 0)
			{
				return;
			}

			var jobsWithChangedNodeStates = new List<Job>();
			// Element states are only rechecked for nodes flagged by an earlier validation, so ordinary saves don't read them.
			foreach (var result in new JobValidator(planApi, recheckRaisedElementErrorsOnly: true).Validate(jobs))
			{
				if (result.ClearResolvedErrorsFromUpdate())
				{
					jobsWithChangedNodeStates.Add(result.Job);
				}
			}

			if (jobsWithChangedNodeStates.Count == 0)
			{
				return;
			}

			// The error state of the resource nodes is only known after this revalidation, so the action needed flag of
			// the merged jobs is refreshed here to keep it in sync with the node states that are about to be persisted.
			var calculator = new ConfigurationStateCalculator(planApi, planApi.LiveApi, jobsWithChangedNodeStates);
			foreach (var job in jobsWithChangedNodeStates)
			{
				job.ActionRequired = RequiresAction(calculator, job);
			}
		}

		private ISet<Guid> UpdateCoreReservations(ICollection<DomJob> domJobs)
		{
			var failedJobIds = new HashSet<Guid>();
			if (jobIdsWithCoreChanges.Count == 0)
			{
				return failedJobIds;
			}

			var domJobsWithCoreChanges = domJobs.Where(x => jobIdsWithCoreChanges.Contains(x.ID.Id)).ToList();
			if (domJobsWithCoreChanges.Count == 0)
			{
				return failedJobIds;
			}

			UpdateCaches(domJobsWithCoreChanges);

			CoreJobHandler.TryCreateOrUpdate(planApi, domJobsWithCoreChanges, out var coreResult);

			foreach (var id in coreResult.UnsuccessfulIds)
			{
				ReportError(id);

				if (coreResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(id, traceData);
				}

				failedJobIds.Add(id);
			}

			return failedJobIds;
		}

		private void CreateOrUpdateDomJobs(ICollection<DomJob> domJobs)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return;
			}

			planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.TryCreateOrUpdateInBatches(domJobs.Select(x => x.ToInstance()), out var domResult);

			foreach (var id in domResult.UnsuccessfulIds)
			{
				ReportError(id.Id);

				if (domResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					var mediaOpsTraceData = new MediaOpsTraceData();
					mediaOpsTraceData.Add(new MediaOpsErrorData() { ErrorMessage = traceData.ToString() });

					PassTraceData(id.Id, mediaOpsTraceData);
				}
			}

			ReportSuccess(domResult.SuccessfulItems.Select(x => new DomJob(x)));
		}

		// Collects the orchestration settings of the supplied jobs and validates them, without writing anything. The
		// collected settings are returned so the caller can persist them once it knows which jobs survive the rest of
		// the save.
		private Dictionary<Guid, List<OrchestrationSettings>> ValidateOrchestrationSettings(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			var settingsByJobId = new Dictionary<Guid, List<OrchestrationSettings>>();
			if (apiJobs.Count == 0)
			{
				return settingsByJobId;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			var jobIdByOrchestrationSettingsId = new Dictionary<Guid, Guid>();
			var orchestrationSettings = new List<OrchestrationSettings>();
			var referenceTargets = new Dictionary<Guid, (ReferenceResolver Resolver, string OwningNodeId, bool ReportErrors)>();

			foreach (var job in apiJobs)
			{
				settingsByJobId[job.Id] = CollectOrchestrationSettingsForJob(job, jobIdByOrchestrationSettingsId, orchestrationSettings, referenceTargets);
			}

			var referenceValidationContext = referenceTargets.Count > 0
				? new OrchestrationReferenceValidationContext(referenceTargets, referenceDefinitions)
				: null;

			DomWorkflowOrchestrationSettingsHandler.TryValidate(planApi, orchestrationSettings, referenceValidationContext, out var domResult);

			ReportOrchestrationSettingsErrors(domResult, jobIdByOrchestrationSettingsId);

			return settingsByJobId;
		}

		// Persists the orchestration settings of the jobs that are still valid. Runs after the core reservations are
		// updated so a job whose reservation was refused does not leave changed settings behind. A failure here is not
		// rolled back on the reservation that was already updated; the job instance is skipped so it keeps its old settings.
		private ISet<Guid> PersistOrchestrationSettings(IReadOnlyDictionary<Guid, List<OrchestrationSettings>> settingsByJobId, ICollection<Guid> jobIdsToSkip)
		{
			var jobIdByOrchestrationSettingsId = new Dictionary<Guid, Guid>();
			var units = new List<ICollection<OrchestrationSettings>>();

			foreach (var entry in settingsByJobId.Where(x => !jobIdsToSkip.Contains(x.Key) && x.Value.Count > 0))
			{
				foreach (var settings in entry.Value)
				{
					jobIdByOrchestrationSettingsId[settings.Id] = entry.Key;
				}

				units.Add(entry.Value);
			}

			if (units.Count == 0)
			{
				return new HashSet<Guid>();
			}

			// Each job's settings form one unit, so a job never ends up with only part of its settings saved.
			DomWorkflowOrchestrationSettingsHandler.TryPersist(planApi, units, out var domResult);

			// Settings created here are removed again when their job is not saved, so they are not left behind unused.
			foreach (var settings in units.SelectMany(x => x).Where(x => x.IsNew && domResult.SuccessfulIds.Contains(x.Id)))
			{
				settingsReferences.CaptureCreated(jobIdByOrchestrationSettingsId[settings.Id], settings.Id);
			}

			return ReportOrchestrationSettingsErrors(domResult, jobIdByOrchestrationSettingsId);
		}

		private ISet<Guid> ReportOrchestrationSettingsErrors<T>(DomInstanceBulkOperationResult<T> domResult, IReadOnlyDictionary<Guid, Guid> jobIdByOrchestrationSettingsId)
			where T : Storage.DOM.DomInstanceBase
		{
			var failedJobIds = new HashSet<Guid>();

			foreach (var id in domResult.UnsuccessfulIds)
			{
				if (!jobIdByOrchestrationSettingsId.TryGetValue(id, out var jobId))
				{
					planApi.Logger.Error(this, $"Failed to find job ID for orchestration settings ID", [id]);
					continue;
				}

				ReportError(jobId);

				if (domResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(jobId, traceData);
				}

				failedJobIds.Add(jobId);
			}

			return failedJobIds;
		}

		// Collects the not-yet-persisted configuration instances of the supplied settings so they can be seeded into the
		// parse path while the job instances are rehydrated.
		private static List<DomConfiguration> CollectConfigurationInstances(IReadOnlyDictionary<Guid, List<OrchestrationSettings>> settingsByJobId)
		{
			return settingsByJobId.Values
				.SelectMany(x => x)
				.OfType<WorkflowOrchestrationSettings>()
				.Select(x => x.GetInstanceWithChanges())
				.ToList();
		}

		private List<OrchestrationSettings> CollectOrchestrationSettingsForJob(
			Job job,
			Dictionary<Guid, Guid> jobIdByOrchestrationSettingsId,
			List<OrchestrationSettings> orchestrationSettings,
			Dictionary<Guid, (ReferenceResolver Resolver, string OwningNodeId, bool ReportErrors)> referenceTargets)
		{
			// Settings that are not configured are not stored; the job or node is saved without a reference to them.
			var configuredSettings = EnumerateOrchestrationSettings(job).Where(x => x.Settings.IsConfigured).ToList();
			var jobOrchestrationSettings = configuredSettings.Select(x => x.Settings).ToList();

			foreach (var settings in jobOrchestrationSettings)
			{
				jobIdByOrchestrationSettingsId[settings.Id] = job.Id;
				orchestrationSettings.Add(settings);
			}

			orchestrationSettingsByJobId[job.Id] = jobOrchestrationSettings;

			// Only Confirmed/Running jobs report unresolved orchestration-event references. Build a single resolver
			// per job and share it across the job's own and its nodes' orchestration settings.
			if (job.State != JobState.Confirmed && job.State != JobState.Running)
			{
				return jobOrchestrationSettings;
			}

			var resolver = new JobReferenceResolver(planApi, job, referenceDefinitions);
			foreach (var (settings, owningNodeId) in configuredSettings)
			{
				referenceTargets[settings.Id] = (resolver, owningNodeId, true);
			}

			return jobOrchestrationSettings;
		}

		private void SaveAsTentative(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			ValidateStateForSaveAsTentativeFromDraftAction(apiJobs);
			ValidateEndNotInPast(apiJobs);

			var lockResult = planApi.LockManager.LockAndExecute(apiJobs.Where(IsValid).ToList(), SaveAsTentativeLocked);
			ReportError(lockResult);
		}

		private void SaveAsTentativeLocked(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			// The jobs were read before the lock was granted, so the stored jobs are validated and moved instead. A core
			// reservation is created before the transition, so a job that is no longer a Draft must be rejected first.
			apiJobs = Job.Parse(planApi, GetStoredDomJobs(
				apiJobs,
				[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Draft],
				[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Tentative],
				"Only jobs in Draft state can be moved to Tentative state."));
			ValidateEndNotInPast(apiJobs);
			apiJobs = apiJobs.Where(IsValid).ToList();
			if (apiJobs.Count == 0)
			{
				return;
			}

			// Re-read the resources referenced by the node graph so the resource cache used by the reservation sync is
			// populated, and collect (but do not persist) every job's orchestration settings so they can be cached.
			// Settings are not changed during a draft-to-tentative transition, so re-persisting them is not required.
			CollectReferencedIds(apiJobs.ToList(), out var resourceIds, out _);
			resourcesById = planApi.Resources.Read(resourceIds).ToDictionary(x => x.Id);

			Job.LoadOrchestrationSettings(apiJobs);

			foreach (var job in apiJobs.Where(IsValid))
			{
				var jobOrchestrationSettings = new List<OrchestrationSettings> { job.OrchestrationSettings };
				foreach (var node in job.NodeGraph.Nodes)
				{
					jobOrchestrationSettings.Add(node.OrchestrationSettings);
				}

				orchestrationSettingsByJobId[job.Id] = jobOrchestrationSettings;

				// A draft job skips the reference resolution on save, so the linked capabilities and capacities are resolved here.
				var resolver = new JobReferenceResolver(planApi, job, referenceDefinitions);
				resolvedReferencesByJobId[job.Id] = new JobReferenceValidator(resolver, referenceDefinitions).Resolve(job).ResolvedReferences;

				// Every job gets a core reservation when it moves to Tentative, even when it has no resource nodes yet.
				// The reservation is created (possibly without bookings) and is populated as resources are assigned.
				jobIdsWithCoreChanges.Add(job.Id);
			}

			// The transition does not modify the job, so the stored instance is used as-is; conflict detection via
			// GetJobsWithChanges adds no value when no changes are applied.
			var domJobs = apiJobs.Where(IsValid).Select(x => x.OriginalInstance).ToList();

			TransitionDomJobsToTentative(domJobs);
		}

		private void TransitionDomJobsToTentative(ICollection<DomJob> domJobs)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return;
			}

			var domJobsById = domJobs.ToDictionary(x => x.ID.Id);

			foreach (var id in UpdateCoreReservations(domJobs))
			{
				domJobsById.Remove(id);
			}

			// The transition applies no field changes, so the DOM jobs are not re-saved; DoStatusTransition persists the
			// status change on its own. Only jobs whose reservation sync succeeded are transitioned.
			foreach (var domJob in domJobsById.Values)
			{
				try
				{
					var transitionedInstance = planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.DoStatusTransition(domJob.ID, Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Draft_To_Tentative);
					var transitionedDomJob = new DomJob(transitionedInstance);
					var transitionedJob = new Job(planApi, transitionedDomJob);
					if (transitionedJob.Errors.Any(error => error.Code == TransitionToTentativeJobValidationError.ErrorCode))
					{
						transitionedJob.RemoveError(TransitionToTentativeJobValidationError.ErrorCode);
						planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.TryCreateOrUpdateInBatches([transitionedJob.GetInstanceWithChanges().ToInstance()], out var clearResult);
						if (clearResult.UnsuccessfulIds.Count > 0)
						{
							throw new InvalidOperationException($"Failed to clear error {TransitionToTentativeJobValidationError.ErrorCode} after transitioning job {domJob.ID.Id} to Tentative.");
						}

						// The saved instance replaces the transitioned one, so it is the only case that needs a new wrapper.
						transitionedDomJob = new DomJob(clearResult.SuccessfulItems.Single());
					}

					ReportSuccess(transitionedDomJob);
				}
				catch (Exception ex)
				{
					ReportError(domJob.ID.Id, new MediaOpsErrorData() { ErrorMessage = ex.ToString() });
				}
			}
		}

		private void Confirm(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			ValidateStateForConfirmFromTentativeAction(apiJobs);

			// The content validations run under the lock on the stored jobs, because that is the state that gets confirmed.
			var lockResult = planApi.LockManager.LockAndExecute(apiJobs.Where(IsValid).ToList(), ConfirmLocked);
			ReportError(lockResult);
		}

		private void ConfirmLocked(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			// The jobs were read before the lock was granted, so neither the job nor its reservation may be touched before
			// the stored state confirms the job is still Tentative.
			apiJobs = GetStoredTentativeJobs(apiJobs);
			if (apiJobs.Count == 0)
			{
				CompleteJobsMovedToRunningIfReservationEnded();
				return;
			}

			// Every Tentative job has a core reservation (created during the draft-to-tentative transition), including
			// resource-less jobs, so every job's reservation must be confirmed.
			foreach (var job in apiJobs)
			{
				jobIdsWithCoreChanges.Add(job.Id);
			}

			// Step 1: adapt the node start times to the confirm time so the resource usage reflects the actual reserved
			// window (a start in the past would otherwise make the resource look reserved from that past time) and
			// persist those changes to DOM. Only jobs whose node timings were stored successfully proceed to step 2.
			var domJobs = ApplyConfirmNodeTimingsAndSave(apiJobs);

			// Step 2: move the successfully-updated jobs to the Confirmed state.
			var confirmedDomJobs = TransitionDomJobsToConfirmed(domJobs);

			// Step 3: the reservation of a job whose start time already passed starts running the moment it is confirmed,
			// so SRM fires its reservation start event while this confirm still holds the job lock and the job has not
			// reached the Confirmed state yet. The Confirmed-to-Running transition that the event drives is rejected in
			// that window and the event never fires again, which would leave the job in Confirmed forever. The
			// transition is therefore performed here for every job whose reservation already started, and a job whose
			// reservation already ended is moved on to Completed as well.
			var reachedStateByJobId = TransitionConfirmedDomJobsAlongWithStartedReservations(confirmedDomJobs, apiJobs, out var failedJobIds);

			// A job that failed before reaching any started state is retried in step 4; one that got half-way is not.
			failedJobIds.IntersectWith(reachedStateByJobId.Keys);

			SyncLiveOrchestration(apiJobs.Where(x => !reachedStateByJobId.ContainsKey(x.Id)), JobState.Confirmed);
			SyncLiveOrchestrationPerReachedState(apiJobs, reachedStateByJobId);

			// Step 4: a reservation can also start running while this confirm is waiting for the lock or is busy
			// transitioning and synchronizing, so the reservations are re-checked as the very last step under the lock.
			// Everything that happens after this check runs without the lock again, which allows the reservation events
			// to drive the transitions themselves.
			var lateReachedStateByJobId = TransitionConfirmedDomJobsAlongWithStartedReservations(
				confirmedDomJobs.Where(x => !reachedStateByJobId.ContainsKey(x.ID.Id)).ToList(),
				apiJobs.Where(x => !reachedStateByJobId.ContainsKey(x.Id)).ToList(),
				out var lateFailedJobIds);

			// The events of these jobs were synchronized with the Confirmed state above, so they are synchronized again
			// now that the jobs follow their reservation.
			SyncLiveOrchestrationPerReachedState(apiJobs, lateReachedStateByJobId);

			foreach (var pair in lateReachedStateByJobId)
			{
				reachedStateByJobId[pair.Key] = pair.Value;
			}

			failedJobIds.UnionWith(lateFailedJobIds);

			// The reservation events were rejected while this confirm held the lock and don't fire again, so a job that
			// couldn't follow its started reservation must not be reported as successfully confirmed. TransitionToRunning
			// and TransitionToCompleted (the calls the reservation events make) bring the job in line with its reservation.
			foreach (var id in failedJobIds)
			{
				ReportError(id, new MediaOpsErrorData
				{
					ErrorMessage = $"Job {id} was confirmed, but could not follow its reservation that already started. Call TransitionToRunning (and TransitionToCompleted if the reservation already ended) for the job to bring it in line with its reservation.",
				});
			}

			ReportSuccess(confirmedDomJobs.Where(x => !reachedStateByJobId.ContainsKey(x.ID.Id) && !failedJobIds.Contains(x.ID.Id)));

			CompleteJobsMovedToRunningIfReservationEnded();
		}

		private void SyncLiveOrchestrationPerReachedState(ICollection<Job> apiJobs, IReadOnlyDictionary<Guid, JobState> reachedStateByJobId)
		{
			if (reachedStateByJobId.Count == 0)
			{
				return;
			}

			// A completed job is not synchronized (see LiveJobConfigHandler), so only the jobs that reached Running are.
			SyncLiveOrchestration(apiJobs.Where(x => reachedStateByJobId.TryGetValue(x.Id, out var state) && state == JobState.Running), JobState.Running);
		}

		// Returns the provided jobs that are still Tentative in storage and pass the confirm validations, built from the
		// stored data so everything that follows (including the Live synchronization) works on the state protected by the
		// lock. Unsaved changes on the provided jobs are therefore not confirmed. A job that already reached Confirmed or
		// Running is reported as successful (a Confirmed job is first caught up with a reservation that already started)
		// and any other state as an error, without touching the job or its reservation.
		private ICollection<Job> GetStoredTentativeJobs(ICollection<Job> apiJobs)
		{
			var storedJobsById = planApi.DomHelpers.SlcWorkflowHelper.GetJobs(apiJobs.Select(x => x.Id)).ToDictionary(x => x.ID.Id);

			var tentativeJobs = new List<Job>();
			var confirmedDomJobs = new List<DomJob>();
			foreach (var job in apiJobs)
			{
				if (!storedJobsById.TryGetValue(job.Id, out var storedJob))
				{
					ReportError(job.Id, new JobNotFoundError { ErrorMessage = $"Job with ID '{job.Id}' no longer exists.", Id = job.Id });
					continue;
				}

				switch (storedJob.Status)
				{
					case Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Tentative:
						tentativeJobs.Add(new Job(planApi, storedJob));
						break;

					case Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Confirmed:
						confirmedDomJobs.Add(storedJob);
						break;

					case Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Running:
						ReportSuccess(storedJob);
						break;

					default:
						ReportError(job.Id, new JobInvalidStateError
						{
							ErrorMessage = "Only jobs in Tentative state can be confirmed.",
							Id = job.Id,
						});
						break;
				}
			}

			var caughtUpDomJobsById = CatchUpWithStartedReservations(confirmedDomJobs, out var failedDomJobsById);
			ReportCatchUpFailures(failedDomJobsById.Values);
			foreach (var domJob in confirmedDomJobs.Where(x => !failedDomJobsById.ContainsKey(x.ID.Id)))
			{
				ReportSuccess(caughtUpDomJobsById.TryGetValue(domJob.ID.Id, out var caughtUpDomJob) ? caughtUpDomJob : domJob);
			}

			Job.LoadOrchestrationSettings(tentativeJobs);

			ValidateEndNotInPast(tentativeJobs);
			ValidateAllNodesHaveResourceAssigned(tentativeJobs);
			ValidateNoMissingMandatoryConfiguration(tentativeJobs);
			ValidateReferencesForConfirm(tentativeJobs);

			return tentativeJobs.Where(IsValid).ToList();
		}

		private ICollection<DomJob> ApplyConfirmNodeTimingsAndSave(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			// Adapt the node start times of every job to the confirm time and remember which jobs actually changed so
			// only those are re-saved to DOM. The unchanged jobs keep their stored instance.
			var changedJobs = new List<Job>();
			foreach (var job in apiJobs)
			{
				if (JobNodeTimingResolver.AdaptNodeStartTimesToConfirmTime(currentTime, job.NodeGraph))
				{
					changedJobs.Add(job);
				}
			}

			var domJobsById = apiJobs.ToDictionary(x => x.Id, x => x.OriginalInstance);

			if (changedJobs.Count == 0)
			{
				return domJobsById.Values.ToList();
			}

			var jobsToSave = changedJobs.Where(x => x.HasChanges).ToList();
			if (jobsToSave.Count == 0)
			{
				return domJobsById.Values.ToList();
			}

			// Merged onto the stored jobs so concurrent changes made since the jobs were read (e.g. Live errors) are kept.
			var updatedInstances = GetJobsWithChanges(jobsToSave)
				.Where(IsValid)
				.Select(x => x.Instance)
				.ToList();

			foreach (var job in jobsToSave.Where(x => !IsValid(x)))
			{
				domJobsById.Remove(job.Id);
			}

			if (updatedInstances.Count == 0)
			{
				return domJobsById.Values.ToList();
			}

			planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.TryCreateOrUpdateInBatches(updatedInstances, out var domResult);

			// Replace the stored instance of every successfully-updated job with its saved instance so the transition
			// operates on the latest data.
			foreach (var saved in domResult.SuccessfulItems)
			{
				domJobsById[saved.ID.Id] = new DomJob(saved);
			}

			var statusChangedIds = GetStatusChangeFailureIds(domResult);
			foreach (var id in domResult.UnsuccessfulIds)
			{
				// The job was checked to be Tentative under the lock, so a status change means it was changed without
				// holding the lock. Its new state is unknown, so the job is not confirmed and its reservation isn't touched.
				if (statusChangedIds.Contains(id.Id))
				{
					ReportError(id.Id, new JobInvalidStateError
					{
						ErrorMessage = "The state of the job changed while it was being confirmed, so it was not confirmed.",
						Id = id.Id,
					});
				}
				else
				{
					ReportError(id.Id);
				}

				if (domResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					var mediaOpsTraceData = new MediaOpsTraceData();
					mediaOpsTraceData.Add(new MediaOpsErrorData() { ErrorMessage = traceData.ToString() });

					PassTraceData(id.Id, mediaOpsTraceData);
				}

				// A job whose node-timing update failed must not be transitioned to Confirmed.
				domJobsById.Remove(id.Id);
			}

			return domJobsById.Values.ToList();
		}

		// The transitioned jobs are returned instead of being reported as successful right away, because a job whose
		// start time has been reached continues to the Running state within the same confirm and must then be reported
		// with its running instance.
		private ICollection<DomJob> TransitionDomJobsToConfirmed(ICollection<DomJob> domJobs)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return Array.Empty<DomJob>();
			}

			var domJobsById = domJobs.ToDictionary(x => x.ID.Id);

			if (jobIdsWithCoreChanges.Count != 0)
			{
				// A confirm does not change the reservation contents; the reservation was already synced while the job
				// was edited in Tentative state. Only its status is flipped to Confirmed.
				var domJobsWithCoreChanges = domJobs.Where(x => jobIdsWithCoreChanges.Contains(x.ID.Id)).ToList();

				CoreJobHandler.TryConfirm(planApi, domJobsWithCoreChanges, out var coreResult);

				foreach (var id in coreResult.UnsuccessfulIds)
				{
					ReportError(id);

					if (coreResult.TraceDataPerItem.TryGetValue(id, out var traceData))
					{
						PassTraceData(id, traceData);
					}

					domJobsById.Remove(id);
				}
			}

			// The transition applies no field changes, so the DOM jobs are not re-saved; DoStatusTransition persists the
			// status change on its own. Only jobs whose reservation confirmation succeeded are transitioned.
			var confirmedDomJobs = new List<DomJob>();
			var failedDomJobs = new List<DomJob>();
			foreach (var domJob in domJobsById.Values)
			{
				if (TryTransitionDomJobToConfirmed(domJob, out var confirmedDomJob))
				{
					confirmedDomJobs.Add(confirmedDomJob);
				}
				else
				{
					failedDomJobs.Add(domJob);
				}
			}

			RevertConfirmedReservations(failedDomJobs);

			return confirmedDomJobs;
		}

		// The reservation is already confirmed at this point, so the job must follow. A job that already reached Confirmed (or
		// Running) counts as transitioned.
		private bool TryTransitionDomJobToConfirmed(DomJob domJob, out DomJob confirmedDomJob)
		{
			if (TryTransitionDomJob(
				domJob,
				Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Tentative_To_Confirmed,
				[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Confirmed, Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Running],
				out confirmedDomJob,
				out var exception))
			{
				return true;
			}

			planApi.Logger.Error(this, $"Failed to transition job {domJob.ID.Id} to Confirmed after its reservation was confirmed: {exception}");
			ReportError(domJob.ID.Id, new MediaOpsErrorData() { ErrorMessage = exception?.ToString() });

			return false;
		}

		// The job state was verified under the lock, so the transition is not expected to fail and is not retried (a retry
		// would only keep the lock longer). A failed transition counts as done when the stored job already reached one of
		// the target statuses.
		private bool TryTransitionDomJob(
			DomJob domJob,
			string transitionId,
			ICollection<Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum> targetStatuses,
			out DomJob transitionedDomJob,
			out Exception exception)
		{
			try
			{
				var transitionedInstance = planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.DoStatusTransition(domJob.ID, transitionId);
				transitionedDomJob = new DomJob(transitionedInstance);
				exception = null;
				return true;
			}
			catch (Exception ex) when (!rethrowScriptTermination || !ex.IsScriptTermination())
			{
				exception = ex;
			}

			var storedDomJob = planApi.DomHelpers.SlcWorkflowHelper.GetJobs([domJob.ID.Id]).FirstOrDefault();
			if (storedDomJob != null && targetStatuses.Contains(storedDomJob.Status))
			{
				transitionedDomJob = storedDomJob;
				return true;
			}

			transitionedDomJob = null;
			return false;
		}

		// A job that could not follow its confirmed reservation stays Tentative, so the reservation is put back to Pending.
		// A reservation that already started running (start time in the past) can no longer go back; the status is checked
		// and changed from the same read. The start guard is not applied here: refusing a reservation that is about to
		// start would leave it Confirmed (and soon running) while its job stays Tentative, which is worse than the small
		// chance that SRM starts it between the read and the write.
		private void RevertConfirmedReservations(ICollection<DomJob> domJobs)
		{
			if (domJobs.Count == 0)
			{
				return;
			}

			CoreJobHandler.TryReturnToPendingUnlessStarted(planApi, domJobs, out var revertResult, out var startedJobIds, refuseStartingWithinGuardTime: false);

			foreach (var id in revertResult.UnsuccessfulIds)
			{
				if (startedJobIds.Contains(id))
				{
					planApi.Logger.Error(this, $"The reservation of job {id} already started, but the job could not be confirmed; the job stays Tentative while its reservation is running.");
					continue;
				}

				planApi.Logger.Error(this, $"Failed to return the reservation of job {id} to Pending after the job could not be confirmed; the reservation stays Confirmed while the job is Tentative.");

				if (revertResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(id, traceData);
				}
			}
		}

		// Moves the jobs whose reservation already started along with it: Ongoing -> Running, Ended -> Running -> Completed.
		// Just like the event-driven transitions, the reservation status is the proof that the job's start (or end) time
		// has been reached. The reservation events that would normally drive these transitions are rejected while the
		// confirm holds the lock, so the job must follow its reservation here. Returns the state reached per moved job;
		// a job that couldn't (fully) follow is in failedJobIds, and is also in the result when it got half-way.
		private Dictionary<Guid, JobState> TransitionConfirmedDomJobsAlongWithStartedReservations(ICollection<DomJob> confirmedDomJobs, ICollection<Job> apiJobs, out HashSet<Guid> failedJobIds)
		{
			failedJobIds = new HashSet<Guid>();
			var reachedStateByJobId = new Dictionary<Guid, JobState>();
			if (confirmedDomJobs.Count == 0)
			{
				return reachedStateByJobId;
			}

			foreach (var domJob in confirmedDomJobs.Where(x => x.Status == Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Running))
			{
				ReportSuccess(domJob);
				reachedStateByJobId[domJob.ID.Id] = JobState.Running;
			}

			// Only a job whose pre-roll start has passed can have a started reservation, so the reservations of the
			// other jobs are not read at all. A freshly read time is used, because the reservation of a job can start
			// running while this confirm is waiting for the lock or is busy transitioning the jobs.
			var checkTime = DateTimeOffset.UtcNow;
			var startedJobIds = apiJobs.Where(x => x.PreRollStart <= checkTime).Select(x => x.Id).ToHashSet();
			var startedDomJobs = confirmedDomJobs.Where(x => startedJobIds.Contains(x.ID.Id) && !reachedStateByJobId.ContainsKey(x.ID.Id)).ToList();
			if (startedDomJobs.Count == 0)
			{
				return reachedStateByJobId;
			}

			// The jobs whose reservation has not started (yet) are not reported as errors: their confirm succeeded and
			// the reservation start event still drives their transition to running.
			var reservationStatuses = CoreJobHandler.GetReservationStatuses(planApi, startedDomJobs);

			foreach (var domJob in startedDomJobs)
			{
				if (!reservationStatuses.TryGetValue(domJob.ID.Id, out var reservationStatus)
					|| (reservationStatus != Net.Messages.ReservationStatus.Ongoing && reservationStatus != Net.Messages.ReservationStatus.Ended))
				{
					continue;
				}

				if (!TryTransitionDomJob(
					domJob,
					Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Confirmed_To_Running,
					[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Running, Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Completed],
					out var latestDomJob,
					out var exception))
				{
					planApi.Logger.Error(this, $"Failed to transition job {domJob.ID.Id} to Running while confirming it, although its reservation is {reservationStatus}: {exception}");
					failedJobIds.Add(domJob.ID.Id);
					continue;
				}

				// A job that was returned to Tentative after a failed start keeps J107; it started now, so the failure is over.
				latestDomJob = RemoveStartActionsFailureError(latestDomJob);

				if (reservationStatus == Net.Messages.ReservationStatus.Ended
					&& latestDomJob.Status != Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Completed)
				{
					if (!TryTransitionDomJob(
						latestDomJob,
						Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Running_To_Completed,
						[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Completed],
						out var completedDomJob,
						out exception))
					{
						planApi.Logger.Error(this, $"Failed to transition job {domJob.ID.Id} to Completed while confirming it, although its reservation has ended: {exception}");
						reachedStateByJobId[domJob.ID.Id] = JobState.Running;
						failedJobIds.Add(domJob.ID.Id);
						continue;
					}

					latestDomJob = completedDomJob;
				}

				ReportSuccess(latestDomJob);
				reachedStateByJobId[domJob.ID.Id] = latestDomJob.Status == Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Completed
					? JobState.Completed
					: JobState.Running;

				if (latestDomJob.Status == Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Running)
				{
					planApi.Logger.Information(this, $"Job {domJob.ID.Id} was moved to Running while confirming it, because its reservation is already running.");
					domJobsMovedToRunningById[domJob.ID.Id] = latestDomJob;
				}
			}

			return reachedStateByJobId;
		}

		// The reservation events drive a Confirmed job to Running and Completed, but an event that can't get the job lock
		// (for example because the job is being updated at that moment) is lost and doesn't fire again. Every Confirmed job
		// whose reservation already started is therefore moved along with it: Ongoing -> Running, Ended -> Running ->
		// Completed. Must be called while holding the job lock. Returns the jobs that reached the state of their reservation
		// by ID, with their new instance. A job that couldn't (fully) follow its reservation is returned in failedDomJobsById
		// with its latest instance, and must not be reported as successful nor be processed any further by the caller.
		private Dictionary<Guid, DomJob> CatchUpWithStartedReservations(ICollection<DomJob> storedDomJobs, out Dictionary<Guid, DomJob> failedDomJobsById)
		{
			var caughtUpDomJobsById = new Dictionary<Guid, DomJob>();
			failedDomJobsById = new Dictionary<Guid, DomJob>();

			var confirmedDomJobs = storedDomJobs
				.Where(x => x.Status == Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Confirmed)
				.ToList();
			if (confirmedDomJobs.Count == 0)
			{
				return caughtUpDomJobsById;
			}

			var reservationStatuses = CoreJobHandler.GetReservationStatuses(planApi, confirmedDomJobs);
			foreach (var domJob in confirmedDomJobs)
			{
				if (!reservationStatuses.TryGetValue(domJob.ID.Id, out var reservationStatus)
					|| (reservationStatus != Net.Messages.ReservationStatus.Ongoing && reservationStatus != Net.Messages.ReservationStatus.Ended))
				{
					continue;
				}

				if (TryFollowStartedReservation(domJob, reservationStatus, out var latestDomJob))
				{
					caughtUpDomJobsById[domJob.ID.Id] = latestDomJob;
				}
				else
				{
					failedDomJobsById[domJob.ID.Id] = latestDomJob;
				}
			}

			return caughtUpDomJobsById;
		}

		// Moves a Confirmed job along with its Ongoing (-> Running) or Ended (-> Running -> Completed) reservation and
		// synchronizes Live when the job reached Running. latestDomJob is the instance after the last successful
		// step, so a job that only got half-way is still reported with its real state.
		private bool TryFollowStartedReservation(DomJob domJob, Net.Messages.ReservationStatus reservationStatus, out DomJob latestDomJob)
		{
			latestDomJob = domJob;
			var reachedState = JobState.Confirmed;
			bool followed;

			try
			{
				latestDomJob = new DomJob(planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.DoStatusTransition(domJob.ID, Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Confirmed_To_Running));
				reachedState = JobState.Running;
				latestDomJob = RemoveStartActionsFailureError(latestDomJob);

				if (reservationStatus == Net.Messages.ReservationStatus.Ended)
				{
					latestDomJob = new DomJob(planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.DoStatusTransition(domJob.ID, Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Running_To_Completed));
					reachedState = JobState.Completed;
				}

				planApi.Logger.Warning(this, $"Job {domJob.ID.Id} was still Confirmed while its reservation is {reservationStatus}, so it was moved to {reachedState}.");
				followed = true;

				if (reachedState == JobState.Running)
				{
					domJobsMovedToRunningById[domJob.ID.Id] = latestDomJob;
				}
			}
			catch (Exception ex)
			{
				planApi.Logger.Error(this, $"Failed to move job {domJob.ID.Id} along with its {reservationStatus} reservation; the job is {reachedState}: {ex}");
				followed = false;
			}

			// Synchronized before any error is reported for the job, because the synchronization skips jobs with errors.
			// A completed job is not synchronized (see LiveJobConfigHandler).
			if (reachedState == JobState.Running)
			{
				try
				{
					SyncLiveOrchestration([new Job(planApi, latestDomJob)], reachedState);
				}
				catch (Exception ex)
				{
					planApi.Logger.Error(this, $"Failed to synchronize the orchestration of job {domJob.ID.Id} after moving it to {reachedState}: {ex}");
				}
			}

			return followed;
		}

		// A job moved to Running because its reservation was Ongoing would stay Running if the reservation ended after that
		// read: the reservation end event is rejected while this call holds the job lock and doesn't fire again. The
		// reservations are therefore re-read as the very last step under the lock, and a job whose reservation ended in the
		// meantime is moved on to Completed. A reservation that ends after this read is handled by its own end event, which
		// only has to wait for the lock to be released.
		private void CompleteJobsMovedToRunningIfReservationEnded()
		{
			if (domJobsMovedToRunningById.Count == 0)
			{
				return;
			}

			var runningDomJobs = domJobsMovedToRunningById.Values.ToList();
			domJobsMovedToRunningById.Clear();

			var reservationStatuses = CoreJobHandler.GetReservationStatuses(planApi, runningDomJobs);
			foreach (var domJob in runningDomJobs)
			{
				if (!reservationStatuses.TryGetValue(domJob.ID.Id, out var reservationStatus) || reservationStatus != Net.Messages.ReservationStatus.Ended)
				{
					continue;
				}

				var wasSuccessful = SuccessfulIds.Contains(domJob.ID.Id);

				if (TryTransitionDomJob(
					domJob,
					Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Running_To_Completed,
					[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Completed],
					out var completedDomJob,
					out var exception))
				{
					planApi.Logger.Warning(this, $"The reservation of job {domJob.ID.Id} ended right after the job was moved to Running, so it was moved on to Completed.");

					if (wasSuccessful)
					{
						WithdrawSuccess(domJob.ID.Id);
						ReportSuccess(completedDomJob);
					}

					continue;
				}

				planApi.Logger.Error(this, $"Failed to move job {domJob.ID.Id} to Completed, although its reservation has ended: {exception}");

				if (wasSuccessful)
				{
					WithdrawSuccess(domJob.ID.Id);
				}

				ReportError(domJob.ID.Id, new JobInvalidStateError
				{
					ErrorMessage = $"The reservation of job {domJob.ID.Id} has ended, but the job could not be moved along with it and is still Running. Call {nameof(IJobsRepository.TransitionToCompleted)} for the job to bring it in line with its reservation.",
					Id = domJob.ID.Id,
				});
			}
		}

		private void ReportCatchUpFailures(IEnumerable<DomJob> failedDomJobs)
		{
			foreach (var domJob in failedDomJobs)
			{
				var nextCall = domJob.Status == Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Running
					? nameof(IJobsRepository.TransitionToCompleted)
					: nameof(IJobsRepository.TransitionToRunning);

				ReportError(domJob.ID.Id, new JobInvalidStateError
				{
					ErrorMessage = $"The reservation of job {domJob.ID.Id} already started, but the job could not be moved along with it and is still {domJob.Status}. Call {nextCall} for the job to bring it in line with its reservation.",
					Id = domJob.ID.Id,
				});
			}
		}

		private void Cancel(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			ValidateStateForCancelAction(apiJobs);

			var lockResult = planApi.LockManager.LockAndExecute(apiJobs.Where(IsValid).ToList(), CancelLocked);
			ReportError(lockResult);
		}

		private void CancelLocked(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			// The jobs were read before the lock was granted, so the transition is chosen from the stored state, and a job
			// that moved on in the meantime is rejected before its reservation is touched.
			var storedDomJobs = GetStoredDomJobs(
				apiJobs,
				[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Tentative, Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Confirmed],
				[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Canceled],
				"Only jobs in Tentative or Confirmed state can be canceled.");

			// A job whose reservation already started belongs in Running, which can't be canceled.
			var caughtUpDomJobsById = CatchUpWithStartedReservations(storedDomJobs, out var failedDomJobsById);
			ReportCaughtUpJobsAsRejected(caughtUpDomJobsById.Values, "canceled");
			ReportCatchUpFailures(failedDomJobsById.Values);

			var domJobs = storedDomJobs.Where(x => !caughtUpDomJobsById.ContainsKey(x.ID.Id) && !failedDomJobsById.ContainsKey(x.ID.Id)).ToList();

			// Every Tentative or Confirmed job has a core reservation, so every job's reservation must be canceled.
			foreach (var domJob in domJobs)
			{
				jobIdsWithCoreChanges.Add(domJob.ID.Id);
			}

			TransitionDomJobsToCanceled(domJobs);

			SyncLiveOrchestration(domJobs.Select(x => new Job(planApi, x)).ToList(), JobState.Canceled);

			CompleteJobsMovedToRunningIfReservationEnded();
		}

		// Re-reads the jobs while holding the lock. The jobs in one of the expected statuses are returned; a job that already
		// reached one of the target statuses is reported as successful and any other job as an error.
		private List<DomJob> GetStoredDomJobs(
			ICollection<Job> apiJobs,
			ICollection<Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum> expectedStatuses,
			ICollection<Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum> targetStatuses,
			string invalidStateMessage)
		{
			var storedJobsById = planApi.DomHelpers.SlcWorkflowHelper.GetJobs(apiJobs.Select(x => x.Id)).ToDictionary(x => x.ID.Id);

			var domJobs = new List<DomJob>();
			foreach (var job in apiJobs)
			{
				if (!storedJobsById.TryGetValue(job.Id, out var storedJob))
				{
					ReportError(job.Id, new JobNotFoundError { ErrorMessage = $"Job with ID '{job.Id}' no longer exists.", Id = job.Id });
				}
				else if (expectedStatuses.Contains(storedJob.Status))
				{
					domJobs.Add(storedJob);
				}
				else if (targetStatuses.Contains(storedJob.Status))
				{
					ReportSuccess(storedJob);
				}
				else
				{
					ReportError(job.Id, new JobInvalidStateError
					{
						ErrorMessage = invalidStateMessage,
						Id = job.Id,
					});
				}
			}

			return domJobs;
		}

		private void ReportCaughtUpJobsAsRejected(IEnumerable<DomJob> caughtUpDomJobs, string action)
		{
			foreach (var domJob in caughtUpDomJobs)
			{
				ReportError(domJob.ID.Id, new JobInvalidStateError
				{
					ErrorMessage = $"The reservation of the job already started, so the job can no longer be {action}. The job was moved along with its reservation instead.",
					Id = domJob.ID.Id,
				});
			}
		}

		private void TransitionDomJobsToCanceled(ICollection<DomJob> domJobs)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return;
			}

			var domJobsById = domJobs.ToDictionary(x => x.ID.Id);

			if (jobIdsWithCoreChanges.Count != 0)
			{
				// A cancel does not change the reservation contents; only its status is flipped to Canceled. The status is
				// re-checked in the same read: a reservation that started since it was checked is not canceled (its job
				// follows it instead), and one that starts within the guard time is refused.
				var domJobsWithCoreChanges = domJobs.Where(x => jobIdsWithCoreChanges.Contains(x.ID.Id)).ToList();

				CoreJobHandler.TryCancelUnlessStarted(planApi, domJobsWithCoreChanges, out var coreResult, out var startedJobIds);

				// Caught up before the errors are reported, so the Live synchronization of the caught-up jobs still runs.
				// The core result already reports these jobs as errors, so a job that couldn't follow is only logged.
				var startedDomJobs = domJobsWithCoreChanges.Where(x => startedJobIds.Contains(x.ID.Id)).ToList();
				CatchUpWithStartedReservations(startedDomJobs, out _);

				foreach (var id in coreResult.UnsuccessfulIds)
				{
					ReportError(id);

					if (coreResult.TraceDataPerItem.TryGetValue(id, out var traceData))
					{
						PassTraceData(id, traceData);
					}

					domJobsById.Remove(id);
				}
			}

			// The transition applies no field changes, so the DOM jobs are not re-saved; DoStatusTransition persists the
			// status change on its own. Only jobs whose reservation cancellation succeeded are transitioned, using the
			// transition that matches the job's current status.
			foreach (var domJob in domJobsById.Values)
			{
				try
				{
					var transitionId = domJob.Status == Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Tentative
						? Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Tentative_To_Canceled
						: Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Confirmed_To_Canceled;

					var transitionedInstance = planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.DoStatusTransition(domJob.ID, transitionId);
					ReportSuccess(new DomJob(transitionedInstance));
				}
				catch (Exception ex)
				{
					ReportError(domJob.ID.Id, new MediaOpsErrorData() { ErrorMessage = ex.ToString() });
				}
			}
		}

		private void ReturnToTentative(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			ValidateStateForReturnToTentativeAction(apiJobs);

			var lockResult = planApi.LockManager.LockAndExecute(apiJobs.Where(IsValid).ToList(), ReturnToTentativeLocked);
			ReportError(lockResult);
		}

		private void ReturnToTentativeLocked(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			// The jobs were read before the lock was granted, so the stored state is re-checked before the reservation is touched.
			var storedDomJobs = GetStoredDomJobs(
				apiJobs,
				[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Confirmed],
				[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Tentative],
				"Only jobs in Confirmed state can be returned to Tentative state.");

			// A reservation that already started can't go back to Pending, so its job follows the reservation instead.
			var caughtUpDomJobsById = CatchUpWithStartedReservations(storedDomJobs, out var failedDomJobsById);
			ReportCaughtUpJobsAsRejected(caughtUpDomJobsById.Values, "returned to Tentative state");
			ReportCatchUpFailures(failedDomJobsById.Values);

			var domJobs = storedDomJobs.Where(x => !caughtUpDomJobsById.ContainsKey(x.ID.Id) && !failedDomJobsById.ContainsKey(x.ID.Id)).ToList();

			// Every Confirmed job has a core reservation, so every job's reservation must be returned to pending.
			foreach (var domJob in domJobs)
			{
				jobIdsWithCoreChanges.Add(domJob.ID.Id);
			}

			TransitionDomJobsToTentativeFromConfirmed(domJobs);

			SyncLiveOrchestration(domJobs.Select(x => new Job(planApi, x)).ToList(), JobState.Tentative);

			CompleteJobsMovedToRunningIfReservationEnded();
		}

		private void TransitionDomJobsToTentativeFromConfirmed(ICollection<DomJob> domJobs)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return;
			}

			var domJobsById = domJobs.ToDictionary(x => x.ID.Id);

			if (jobIdsWithCoreChanges.Count != 0)
			{
				// Returning to tentative does not change the reservation contents; only its status is flipped to pending.
				// The status is re-checked in the same read: a reservation that started since it was checked is not pushed
				// back (its job follows it instead), and one that starts within the guard time is refused.
				var domJobsWithCoreChanges = domJobs.Where(x => jobIdsWithCoreChanges.Contains(x.ID.Id)).ToList();

				CoreJobHandler.TryReturnToPendingUnlessStarted(planApi, domJobsWithCoreChanges, out var coreResult, out var startedJobIds);

				// Caught up before the errors are reported, so the Live synchronization of the caught-up jobs still runs.
				// The core result already reports these jobs as errors, so a job that couldn't follow is only logged.
				var startedDomJobs = domJobsWithCoreChanges.Where(x => startedJobIds.Contains(x.ID.Id)).ToList();
				CatchUpWithStartedReservations(startedDomJobs, out _);

				foreach (var id in coreResult.UnsuccessfulIds)
				{
					ReportError(id);

					if (coreResult.TraceDataPerItem.TryGetValue(id, out var traceData))
					{
						PassTraceData(id, traceData);
					}

					domJobsById.Remove(id);
				}
			}

			// The transition applies no field changes, so the DOM jobs are not re-saved; DoStatusTransition persists the
			// status change on its own. Only jobs whose reservation return-to-pending succeeded are transitioned.
			foreach (var domJob in domJobsById.Values)
			{
				try
				{
					var transitionedInstance = planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.DoStatusTransition(domJob.ID, Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Confirmed_To_Tentative);
					ReportSuccess(new DomJob(transitionedInstance));
				}
				catch (Exception ex)
				{
					ReportError(domJob.ID.Id, new MediaOpsErrorData() { ErrorMessage = ex.ToString() });
				}
			}
		}

		private void MarkAsCompleted(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			ValidateStateForMarkAsCompletedAction(apiJobs);
			ValidateEndInPast(apiJobs);

			var lockResult = planApi.LockManager.LockAndExecute(apiJobs.Where(IsValid).ToList(), MarkAsCompletedLocked);
			ReportError(lockResult);
		}

		private void MarkAsCompletedLocked(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			// The jobs were read before the lock was granted. The reservation is deleted before the transition, so the
			// stored state (and end time) is validated first: a job that was confirmed in the meantime keeps its reservation.
			var storedJobs = Job.Parse(planApi, GetStoredDomJobs(
				apiJobs,
				[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Draft, Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Tentative],
				[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Completed],
				"Only jobs in Draft or Tentative state can be marked as completed."));
			ValidateEndInPast(storedJobs);
			storedJobs = storedJobs.Where(IsValid).ToList();

			// A Tentative job has a core reservation that must be removed; a Draft job has none, in which case the
			// reservation delete is a no-op. Adding every job is therefore safe.
			foreach (var job in storedJobs)
			{
				jobIdsWithCoreChanges.Add(job.Id);
			}

			var domJobs = storedJobs.Select(x => x.OriginalInstance).ToList();

			TransitionDomJobsToCompleted(domJobs);
		}

		private void TransitionDomJobsToCompleted(ICollection<DomJob> domJobs)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return;
			}

			var domJobsById = domJobs.ToDictionary(x => x.ID.Id);

			if (jobIdsWithCoreChanges.Count != 0)
			{
				// Completing a past job removes its reservation; a Draft job has no reservation, so the delete is a no-op.
				var domJobsWithCoreChanges = domJobs.Where(x => jobIdsWithCoreChanges.Contains(x.ID.Id)).ToList();

				CoreJobHandler.TryDelete(planApi, domJobsWithCoreChanges, out var coreResult);

				foreach (var id in coreResult.UnsuccessfulIds)
				{
					ReportError(id);

					if (coreResult.TraceDataPerItem.TryGetValue(id, out var traceData))
					{
						PassTraceData(id, traceData);
					}

					domJobsById.Remove(id);
				}
			}

			// The transition applies no field changes, so the DOM jobs are not re-saved; DoStatusTransition persists the
			// status change on its own. Only jobs whose reservation deletion succeeded are transitioned, using the
			// transition that matches the job's current status.
			foreach (var domJob in domJobsById.Values)
			{
				try
				{
					var transitionId = domJob.Status == Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Draft
						? Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Draft_To_Completed
						: Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Tentative_To_Completed;

					var transitionedInstance = planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.DoStatusTransition(domJob.ID, transitionId);
					ReportSuccess(new DomJob(transitionedInstance));
				}
				catch (Exception ex)
				{
					ReportError(domJob.ID.Id, new MediaOpsErrorData() { ErrorMessage = ex.ToString() });
				}
			}
		}

		private void ValidateEndNotInPast(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => IsValid(x) && x.End < currentTime))
			{
				ReportError(job.Id, new JobInvalidEndTimeError
				{
					ErrorMessage = "A job whose end time lies in the past cannot be moved to Tentative state.",
					Id = job.Id,
					End = job.End,
				});
			}
		}

		private void Start(ICollection<Job> apiJobs, JobStartOptions options)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (options == null)
			{
				throw new ArgumentNullException(nameof(options));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			ValidateStateForStartAction(apiJobs);
			ValidateNewStartTime(apiJobs, options);

			var lockResult = planApi.LockManager.LockAndExecute(apiJobs.Where(IsValid).ToList(), jobs => StartLocked(jobs, options));
			ReportError(lockResult);
		}

		private void StartLocked(ICollection<Job> apiJobs, JobStartOptions options)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			// The jobs were read before the lock was granted, so the stored jobs are validated and started instead. A job
			// that already runs has been started, unless a new start time was requested that would not be applied.
			apiJobs = Job.Parse(planApi, GetStoredDomJobs(
				apiJobs,
				[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Confirmed],
				options.NewStartTime.HasValue ? [] : [Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Running],
				"Only jobs in Confirmed state can be manually started."));
			ValidateNewStartTime(apiJobs, options);
			apiJobs = apiJobs.Where(IsValid).ToList();
			if (apiJobs.Count == 0)
			{
				return;
			}

			// Step 1: move the core reservation start to the current time and persist it BEFORE the DOM job is updated.
			// Moving the reservation start fires the reservation start event, which drives the Confirmed-to-Running
			// transition, and yields the actual persisted start that the DOM job and its nodes must reflect.
			var domJobsById = apiJobs.ToDictionary(x => x.Id, x => x.OriginalInstance);

			CoreJobHandler.TryStart(planApi, domJobsById.Values.ToList(), currentTime, out var coreResult, out var reservationStartByJobId);
			RemoveFailedReservations(coreResult, domJobsById);

			// Step 2: reflect the persisted reservation start into the DOM job's pre-roll and every node, optionally
			// replace the job's start time with the requested one, and persist the DOM job.
			var jobsById = apiJobs.ToDictionary(x => x.Id);
			var changedJobs = new List<Job>();
			foreach (var jobId in domJobsById.Keys)
			{
				if (!reservationStartByJobId.TryGetValue(jobId, out var reservationStart))
				{
					continue;
				}

				var job = jobsById[jobId];
				ApplyStart(job, reservationStart, options);
				changedJobs.Add(job);
			}

			// The orchestration events are synchronized by the Confirmed-to-Running transition that the reservation start
			// event drives afterwards, so they are not synchronized here.
			PersistChangedJobs(changedJobs);
		}

		private static void ApplyStart(Job job, DateTimeOffset reservationStart, JobStartOptions options)
		{
			// Capture whether a pre-roll was configured before the pre-roll start is overwritten below. When no
			// pre-roll was configured, the start equals the pre-roll start and both must stay aligned.
			var hasPreRoll = job.PreRollStart != job.Start;

			job.PreRollStart = reservationStart;
			foreach (var node in job.NodeGraph.Nodes)
			{
				node.Start = reservationStart;
			}

			if (options.NewStartTime.HasValue)
			{
				job.Start = options.NewStartTime.Value;
			}
			else if (!hasPreRoll)
			{
				// Without a pre-roll the start must follow the reservation start so no artificial pre-roll is introduced.
				job.Start = reservationStart;
			}
		}

		private void Stop(ICollection<Job> apiJobs, JobStopOptions options)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (options == null)
			{
				throw new ArgumentNullException(nameof(options));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			ValidateStateForStopAction(apiJobs);
			ValidateNotRunningInPreRoll(apiJobs);
			ValidateNotRunningInPostRoll(apiJobs);
			ValidateNewPostRollEnd(apiJobs, options, currentTime);

			var lockResult = planApi.LockManager.LockAndExecute(apiJobs.Where(IsValid).ToList(), jobs => StopLocked(jobs, options), ReservationEndLockMaxWait);
			ReportError(lockResult);
		}

		private void StopLocked(ICollection<Job> apiJobs, JobStopOptions options)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			// The jobs were read before the lock was granted, so the stored jobs are validated and stopped instead. A job
			// that completed in the meantime is rejected: its reservation already ended and the requested end is not applied.
			apiJobs = Job.Parse(planApi, GetStoredDomJobs(
				apiJobs,
				[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Running],
				[],
				"Only jobs in Running state can be stopped."));
			ValidateNotRunningInPreRoll(apiJobs);
			ValidateNotRunningInPostRoll(apiJobs);

			// The requested end can be reached while waiting for the lock, so it is compared with the time at this point.
			ValidateNewPostRollEnd(apiJobs, options, DateTimeOffset.UtcNow);
			apiJobs = apiJobs.Where(IsValid).ToList();
			if (apiJobs.Count == 0)
			{
				return;
			}

			// Step 1: move the core reservation end and persist it BEFORE the DOM job is updated. The reservation must
			// still cover the entire post-roll, so its end is aligned with the post-roll end. Within a single stop the
			// reservations that need to move all move to one common end: the caller's new post-roll end when provided
			// (applies to every job), otherwise the current time for jobs without a post-roll. Jobs that keep a configured
			// post-roll leave their reservation untouched.
			var jobsById = apiJobs.ToDictionary(x => x.Id);

			DateTimeOffset reservationEnd;
			List<Job> jobsToReschedule;
			if (options.NewPostRollEnd.HasValue)
			{
				reservationEnd = options.NewPostRollEnd.Value;
				jobsToReschedule = apiJobs.ToList();
			}
			else
			{
				reservationEnd = currentTime;
				jobsToReschedule = apiJobs.Where(x => x.PostRollEnd <= x.End).ToList();
			}

			var persistedReservationEndByJobId = RescheduleReservations(jobsToReschedule, reservationEnd, jobsById);

			// Step 2: reflect the new end into every remaining DOM job. Rescheduled jobs take the persisted reservation end
			// as their post-roll end; jobs that kept their post-roll retain their existing post-roll end. Clamp every node
			// so no node outlives the post-roll end, then persist the DOM job.
			var changedJobs = new List<Job>();
			foreach (var job in jobsById.Values)
			{
				ApplyStop(job, options, persistedReservationEndByJobId);
				changedJobs.Add(job);
			}

			PersistChangedJobs(changedJobs);

			// Step 3: an early stop moves the end (and possibly the post-roll end) into the past, so the end events must be
			// re-timed, the ones that are now due must be triggered immediately and the remaining ones must be rescheduled.
			// The Running-to-Completed transition that follows keeps the events as-is, so it cannot do this. Synchronize
			// with the Running state because that transition may already have landed on the persisted instances.
			// Jobs stopped in an earlier lock attempt are no longer locked and may have been changed since, so they are
			// not synchronized again.
			var jobIdsWithoutPostRoll = options.NewPostRollEnd.HasValue
				? new HashSet<Guid>()
				: jobsToReschedule.Select(x => x.Id).ToHashSet();
			SyncLiveOrchestration(
				SuccessfulItems
					.Where(x => jobsById.ContainsKey(x.ID.Id))
					.Select(x => new Job(planApi, x))
					.ToList(),
				JobState.Running,
				job => jobIdsWithoutPostRoll.Contains(job.Id) ? LiveStopOrderCorrection.PostRollStartAndStop : LiveStopOrderCorrection.PostRollStartOnly);
		}

		// Moves the core reservation end of the jobs that need rescheduling to reservationEnd, persists it BEFORE the DOM
		// job is updated, removes any job whose reservation could not be updated and returns the actual persisted end per job.
		private IReadOnlyDictionary<Guid, DateTimeOffset> RescheduleReservations(ICollection<Job> jobsToReschedule, DateTimeOffset reservationEnd, IDictionary<Guid, Job> jobsById)
		{
			if (jobsToReschedule.Count == 0)
			{
				return new Dictionary<Guid, DateTimeOffset>();
			}

			var domJobsToReschedule = jobsToReschedule.Select(x => x.OriginalInstance).ToList();

			CoreJobHandler.TryStop(planApi, domJobsToReschedule, reservationEnd, out var coreResult, out var reservationEndByJobId);
			RemoveFailedReservations(coreResult, jobsById);

			return reservationEndByJobId;
		}

		private void ApplyStop(Job job, JobStopOptions options, IReadOnlyDictionary<Guid, DateTimeOffset> persistedReservationEndByJobId)
		{
			// Capture whether a post-roll was configured before the post-roll end is overwritten below.
			var hasPostRoll = job.PostRollEnd > job.End;

			if (persistedReservationEndByJobId.TryGetValue(job.Id, out var persistedEnd))
			{
				job.PostRollEnd = persistedEnd;

				// Mirror the manual start: when there is no post-roll and no explicit end is requested, the end follows
				// the (persisted) post-roll end so both stay exactly aligned, just as Start follows the pre-roll start
				// when there is no pre-roll.
				job.End = !options.NewPostRollEnd.HasValue && !hasPostRoll ? persistedEnd : currentTime;
			}
			else
			{
				// The post-roll is kept, so only the end moves to the current time.
				job.End = currentTime;
			}

			foreach (var node in job.NodeGraph.Nodes)
			{
				if (node.End > job.PostRollEnd)
				{
					node.End = job.PostRollEnd;
				}
			}
		}

		// Reports and drops every job whose core reservation could not be updated so its DOM instance is not persisted.
		private void RemoveFailedReservations<T>(DomInstanceBulkOperationResult<DomJob> coreResult, IDictionary<Guid, T> jobsById)
		{
			foreach (var id in coreResult.UnsuccessfulIds)
			{
				ReportError(id);

				if (coreResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(id, traceData);
				}

				// A job whose reservation could not be updated must not have its DOM instance updated.
				jobsById.Remove(id);
			}
		}

		// Persists the changed DOM jobs in batches and reports the per-job success and failure results.
		private void PersistChangedJobs(ICollection<Job> changedJobs)
		{
			if (changedJobs.Count == 0)
			{
				return;
			}

			// Re-read the stored jobs and merge the timing changes onto them instead of persisting the pre-operation
			// snapshot. Step 1 moved the core reservation, which makes SRM promote it to Ongoing on a live agent and
			// drives the job's status transition (Confirmed-to-Running on start, Running-to-Completed on stop). That
			// transition is asynchronous: it can land before this re-read (the merge then keeps the new status) or in
			// the window between the re-read and the write (the merge keeps the old status, so the normal update tries
			// to change the status and is rejected with StatusChangeNotAllowedForNormalUpdate). Re-reading and writing
			// again picks up the new status, so retry as long as every remaining failure is that status-change race.
			const int maxAttempts = 10;
			const int retryDelayMs = 250;

			for (int attempt = 1; attempt <= maxAttempts; attempt++)
			{
				var updatedInstances = GetJobsWithChanges(changedJobs)
					.Where(IsValid)
					.Select(x => x.Instance)
					.ToList();

				if (updatedInstances.Count == 0)
				{
					return;
				}

				planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.TryCreateOrUpdateInBatches(updatedInstances, out var domResult);

				if (attempt < maxAttempts && HasOnlyStatusChangeFailures(domResult))
				{
					System.Threading.Thread.Sleep(retryDelayMs);
					continue;
				}

				foreach (var id in domResult.UnsuccessfulIds)
				{
					ReportError(id.Id);

					if (domResult.TraceDataPerItem.TryGetValue(id, out var traceData))
					{
						var mediaOpsTraceData = new MediaOpsTraceData();
						mediaOpsTraceData.Add(new MediaOpsErrorData() { ErrorMessage = traceData.ToString() });

						PassTraceData(id.Id, mediaOpsTraceData);
					}
				}

				ReportSuccess(domResult.SuccessfulItems.Select(x => new DomJob(x)).ToArray());
				return;
			}
		}

		private void TransitionToRunning(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			ValidateStateForTransitionToRunningAction(apiJobs);

			var lockResult = planApi.LockManager.LockAndExecute(apiJobs.Where(IsValid).ToList(), TransitionToRunningLocked);
			ReportError(lockResult);
		}

		private void TransitionToRunningLocked(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			// The jobs were read before the lock was granted, so their state can be outdated: the confirm of a job whose
			// start time already passed holds the lock while it moves that job from Tentative over Confirmed to Running.
			// Re-evaluate the stored state now that the lock is held so a job that was read too early is still
			// transitioned and a job that is already running is not rejected.
			var jobsToTransition = GetStoredConfirmedJobs(apiJobs);
			if (jobsToTransition.Count == 0)
			{
				return;
			}

			// Verify the core reservation is running while the lock is held, so no concurrent job change can alter the
			// reservation between the check and the DOM transition. Jobs whose reservation is not running are reported
			// as errors here and filtered out below.
			ValidateReservationIsRunning(jobsToTransition);

			var domJobs = jobsToTransition.Where(IsValid).Select(x => x.OriginalInstance).ToList();
			TransitionDomJobsToRunning(domJobs);

			SyncLiveOrchestration(jobsToTransition.Where(IsValid).ToList(), JobState.Running);
		}

		// Re-reads the stored jobs and returns the ones that are in the Confirmed state, built from the data that is
		// stored now instead of from the data that was read before the lock was granted. A job that is already running
		// has reached the requested end state (the confirm of a job with a start time in the past transitions it
		// straight to Running) and is reported as successful; any other state is reported as an error.
		private ICollection<Job> GetStoredConfirmedJobs(ICollection<Job> apiJobs)
		{
			var storedJobsById = planApi.DomHelpers.SlcWorkflowHelper.GetJobs(apiJobs.Select(x => x.Id)).ToDictionary(x => x.ID.Id);

			var confirmedJobs = new List<Job>();
			foreach (var job in apiJobs)
			{
				if (!storedJobsById.TryGetValue(job.Id, out var storedJob))
				{
					ReportError(job.Id, new JobNotFoundError { ErrorMessage = $"Job with ID '{job.Id}' no longer exists.", Id = job.Id });
					continue;
				}

				if (storedJob.Status == Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Running)
				{
					ReportSuccess(storedJob);
					continue;
				}

				if (storedJob.Status != Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Confirmed)
				{
					ReportError(job.Id, new JobInvalidStateError
					{
						ErrorMessage = "Only jobs in Confirmed state can be transitioned to running.",
						Id = job.Id,
					});
					continue;
				}

				confirmedJobs.Add(new Job(planApi, storedJob));
			}

			return confirmedJobs;
		}

		private void TransitionDomJobsToRunning(ICollection<DomJob> domJobs)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return;
			}

			// The transition to Running changes neither the reservation (it is already running) nor any DOM field, so the
			// jobs are not re-saved; DoStatusTransition persists the status change on its own.
			foreach (var domJob in domJobs)
			{
				try
				{
					var transitionedInstance = planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.DoStatusTransition(domJob.ID, Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Confirmed_To_Running);
					ReportSuccess(RemoveStartActionsFailureError(new DomJob(transitionedInstance)));
				}
				catch (Exception ex)
				{
					ReportError(domJob.ID.Id, new MediaOpsErrorData() { ErrorMessage = ex.ToString() });
				}
			}
		}

		private void TransitionToCompleted(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			ValidateStateForTransitionToCompletedAction(apiJobs);

			var lockResult = planApi.LockManager.LockAndExecute(apiJobs.Where(IsValid).ToList(), TransitionToCompletedLocked, ReservationEndLockMaxWait);
			ReportError(lockResult);
		}

		private void TransitionToCompletedLocked(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			// The jobs were read before the lock was granted, so the stored state is re-checked. A Confirmed job whose
			// reservation already ended missed its reservation start event and is moved over Running to Completed.
			var storedDomJobs = GetStoredDomJobs(
				apiJobs,
				[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Running, Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Confirmed],
				[Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Completed],
				"Only jobs in Running state can be transitioned to completed.");

			// A job that only got half-way (Running) is completed below like any other Running job.
			var caughtUpDomJobsById = CatchUpWithStartedReservations(storedDomJobs, out var failedDomJobsById);
			foreach (var pair in failedDomJobsById.Where(x => x.Value.Status == Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Running))
			{
				caughtUpDomJobsById[pair.Key] = pair.Value;
			}

			var stillConfirmedDomJobs = failedDomJobsById.Values.Where(x => !caughtUpDomJobsById.ContainsKey(x.ID.Id)).ToList();
			ReportCatchUpFailures(stillConfirmedDomJobs);

			var runningJobs = new List<Job>();
			foreach (var storedDomJob in storedDomJobs.Where(x => !stillConfirmedDomJobs.Any(y => y.ID.Id == x.ID.Id)))
			{
				var domJob = caughtUpDomJobsById.TryGetValue(storedDomJob.ID.Id, out var caughtUpDomJob) ? caughtUpDomJob : storedDomJob;
				switch (domJob.Status)
				{
					case Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Completed:
						ReportSuccess(domJob);
						break;

					case Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Running:
						runningJobs.Add(new Job(planApi, domJob));
						break;

					default:
						ReportError(domJob.ID.Id, new JobInvalidStateError
						{
							ErrorMessage = "Only jobs in Running state can be transitioned to completed.",
							Id = domJob.ID.Id,
						});
						break;
				}
			}

			// Verify the core reservation has ended while the lock is held, so no concurrent job change can alter the
			// reservation between the check and the DOM transition. Jobs whose reservation has not ended are reported
			// as errors here and filtered out below.
			ValidateReservationIsEnded(runningJobs);

			var domJobs = runningJobs.Where(IsValid).Select(x => x.OriginalInstance).ToList();
			TransitionDomJobsToCompletedFromRunning(domJobs);
		}

		private void TransitionDomJobsToCompletedFromRunning(ICollection<DomJob> domJobs)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return;
			}

			// The transition to Completed changes neither the reservation (it has already ended) nor any DOM field, so the
			// jobs are not re-saved; DoStatusTransition persists the status change on its own.
			foreach (var domJob in domJobs)
			{
				try
				{
					var transitionedInstance = planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.DoStatusTransition(domJob.ID, Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.Transitions.Running_To_Completed);
					ReportSuccess(new DomJob(transitionedInstance));
				}
				catch (Exception ex)
				{
					ReportError(domJob.ID.Id, new MediaOpsErrorData() { ErrorMessage = ex.ToString() });
				}
			}
		}

		private void Delete(ICollection<Job> apiJobs, JobDeleteOptions options)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (options == null)
			{
				throw new ArgumentNullException(nameof(options));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			ValidateStateForDeleteAction(apiJobs, options.ForceDelete);

			var lockResult = planApi.LockManager.LockAndExecute(apiJobs.Where(IsValid).ToList(), jobs => DeleteLocked(jobs, options.ForceDelete));
			ReportError(lockResult);
		}

		private void DeleteLocked(ICollection<Job> apiJobs, bool forceDelete)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			var jobsToDelete = GetStoredJobsForDelete(apiJobs, forceDelete);

			// A non-Draft job has a core reservation that must be removed before the job itself is deleted; a Draft job
			// has none. If a reservation deletion fails, the job is not deleted so its reservation is not orphaned.
			var jobsWithReservation = jobsToDelete.Where(x => x.State != JobState.Draft).ToList();
			if (jobsWithReservation.Count != 0)
			{
				CoreJobHandler.TryDelete(planApi, jobsWithReservation.Select(x => x.OriginalInstance).ToList(), out var coreResult);

				foreach (var id in coreResult.UnsuccessfulIds)
				{
					ReportError(id);

					if (coreResult.TraceDataPerItem.TryGetValue(id, out var traceData))
					{
						PassTraceData(id, traceData);
					}

					jobsToDelete.RemoveAll(x => x.Id == id);
				}
			}

			if (jobsToDelete.Count == 0)
			{
				return;
			}

			DeleteOrchestrationSettings(jobsToDelete);
			DeletePropertySettingCollections(jobsToDelete);
			DeleteJobRelationships(jobsToDelete);
			DeleteCategoryItems(jobsToDelete);

			var domJobsById = jobsToDelete.ToDictionary(x => x.Id, x => x.OriginalInstance);

			var instancesToDelete = domJobsById.Values.Select(x => x.ToInstance()).ToArray();
			planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.TryDeleteInBatches(instancesToDelete, out var domResult);

			foreach (var id in domResult.UnsuccessfulIds)
			{
				ReportError(id.Id);

				if (domResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					var mediaOpsTraceData = new MediaOpsTraceData();
					mediaOpsTraceData.Add(new MediaOpsErrorData() { ErrorMessage = traceData.ToString() });

					PassTraceData(id.Id, mediaOpsTraceData);
				}
			}

			ReportSuccess(domJobsById.Values.Where(x => domResult.SuccessfulIds.Contains(x.ID)).ToArray());

			// Remove the orchestration job configuration and events from MediaOps Live for the deleted jobs.
			SyncLiveOrchestrationForDelete(jobsToDelete);
		}

		// The jobs were read before the lock was granted. The stored jobs are validated and deleted instead, so the
		// reservation, orchestration settings, property settings and links that are removed along with a job are the
		// ones it has now. A job that no longer exists has already been deleted.
		private List<Job> GetStoredJobsForDelete(ICollection<Job> apiJobs, bool forceDelete)
		{
			var storedJobsById = planApi.DomHelpers.SlcWorkflowHelper.GetJobs(apiJobs.Select(x => x.Id)).ToDictionary(x => x.ID.Id);

			var storedDomJobs = new List<DomJob>();
			foreach (var job in apiJobs)
			{
				if (!storedJobsById.TryGetValue(job.Id, out var storedJob))
				{
					ReportSuccess(job.OriginalInstance);
					continue;
				}

				if (!forceDelete
					&& storedJob.Status != Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Draft
					&& storedJob.Status != Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Canceled
					&& storedJob.Status != Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Completed)
				{
					ReportError(job.Id, new JobInvalidStateError
					{
						ErrorMessage = "Not allowed to delete a job that is not in Draft, Canceled or Completed state.",
						Id = job.Id,
					});
					continue;
				}

				storedDomJobs.Add(storedJob);
			}

			return Job.Parse(planApi, storedDomJobs);
		}

		/// <summary>
		/// Pushes the orchestration job configuration and events of the successfully-persisted jobs to MediaOps Live.
		/// </summary>
		/// <param name="apiJobs">The jobs to synchronize. Only valid jobs are synchronized.</param>
		/// <param name="overrideState">When provided, the state to synchronize the jobs with instead of each job's own state.</param>
		/// <param name="getStopOrderCorrection">When the jobs are being stopped, gets which end events may be moved to keep the events of a job in a valid order.</param>
		/// <exception cref="ArgumentNullException"><paramref name="apiJobs"/> is <see langword="null"/>.</exception>
		private void SyncLiveOrchestration(IEnumerable<Job> apiJobs, JobState? overrideState = null, Func<Job, LiveStopOrderCorrection> getStopOrderCorrection = null)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (!planApi.LiveApi.IsInstalled())
			{
				// MediaOps Live is not installed, so there are no orchestration events to synchronize.
				return;
			}

			var jobsToSync = apiJobs.Where(IsValid).ToList();
			Job.LoadOrchestrationSettings(jobsToSync);

			foreach (var job in jobsToSync)
			{
				var state = overrideState ?? job.State;
				var stopOrderCorrection = getStopOrderCorrection?.Invoke(job) ?? LiveStopOrderCorrection.None;

				try
				{
					LiveJobConfigHandler.SetLiveJobConfigForJob(planApi, job, state, referenceDefinitions, currentTime, stopOrderCorrection);
				}
				catch (Exception ex)
				{
					planApi.Logger.Error(this, $"Failed to synchronize orchestration events for job {job.Id}: {ex}");
				}
			}
		}

		/// <summary>
		/// Removes the orchestration job configuration and events of the successfully-persisted jobs from MediaOps Live.
		/// </summary>
		/// <param name="apiJobs">The jobs to remove. Only valid jobs are removed.</param>
		/// <exception cref="ArgumentNullException"><paramref name="apiJobs"/> is <see langword="null"/>.</exception>
		private void SyncLiveOrchestrationForDelete(IEnumerable<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (!planApi.LiveApi.IsInstalled())
			{
				// MediaOps Live is not installed, so there are no orchestration events to remove.
				return;
			}

			foreach (var job in apiJobs.Where(IsValid))
			{
				try
				{
					LiveJobConfigHandler.DeleteLiveJobConfigForJob(planApi, job);
				}
				catch (Exception ex)
				{
					planApi.Logger.Error(this, $"Failed to remove orchestration events for job {job.Id}: {ex}");
				}
			}
		}

		private void DeleteOrchestrationSettings(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			// The orchestration settings of the nodes are stored as separate DOM instances and must be removed as well.
			Job.LoadOrchestrationSettings(apiJobs);

			var orchestrationSettings = apiJobs
				.SelectMany(x => new[] { x.OrchestrationSettings }.Concat(x.NodeGraph.Nodes.Select(node => node.OrchestrationSettings)))
				.Where(x => x != null)
				.ToList();

			DomWorkflowOrchestrationSettingsHandler.TryDelete(planApi, orchestrationSettings, out _);
		}

		private void CreateOrUpdateCategoryItems(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			DomJobCategoryHandler.CreateOrUpdate(planApi, apiJobs);
		}

		private void DeleteCategoryItems(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			DomJobCategoryHandler.Delete(planApi, apiJobs);
		}

		private void CreateOrUpdateJobRelationships(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			// Make sure every job has a links context so that scopes created before saving can resolve the job side of the link.
			foreach (var job in apiJobs)
			{
				job.EnsureRelationshipsContext();
			}

			var dirtyJobs = apiJobs.Where(x => x.JobRelationshipsScope != null && x.JobRelationshipsScope.IsDirty).ToList();
			if (dirtyJobs.Count == 0)
			{
				return;
			}

			// The reserved "Job" object type is seeded by the solution, so it is resolved once per save instead of per job.
			var jobObjectTypeId = JobRelationshipsContext.ResolveJobObjectTypeId(planApi);

			var jobIdByRelationshipId = new Dictionary<Guid, Guid>();
			var toCreateOrUpdate = new List<Relationship>();
			var toDelete = new List<Relationship>();

			foreach (var job in dirtyJobs)
			{
				var actions = job.JobRelationshipsScope.BuildPersistenceActions(jobObjectTypeId);
				if (actions == null)
				{
					continue;
				}

				if (actions.JobObjectTypeMissing)
				{
					var error = new JobRelationshipObjectTypeNotFoundError
					{
						ErrorMessage = $"Relationship object type '{RelationshipObjectType.JobObjectTypeName}' does not exist, so links cannot be configured on a job.",
						Id = job.Id,
					};

					ReportError(job.Id, error);
					continue;
				}

				foreach (var relationship in actions.ToCreateOrUpdate)
				{
					jobIdByRelationshipId[relationship.Id] = job.Id;
					toCreateOrUpdate.Add(relationship);
				}

				foreach (var relationship in actions.ToDelete)
				{
					jobIdByRelationshipId[relationship.Id] = job.Id;
					toDelete.Add(relationship);
				}
			}

			if (toCreateOrUpdate.Count > 0)
			{
				DomRelationshipHandler.TryCreateOrUpdate(planApi, toCreateOrUpdate, out var result);
				ReportJobRelationshipFailures(result, jobIdByRelationshipId);
			}

			if (toDelete.Count > 0)
			{
				DomRelationshipHandler.TryDelete(planApi, toDelete, out var result);
				ReportJobRelationshipFailures(result, jobIdByRelationshipId);
			}
		}

		private void DeleteJobRelationships(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			var jobIdByRelationshipId = new Dictionary<Guid, Guid>();
			var toDelete = new List<Relationship>();

			var jobsRequiringQuery = new Dictionary<string, Guid>();
			foreach (var job in apiJobs)
			{
				var cached = job.JobRelationshipsContext?.TryGetCachedOriginalRelationships();
				if (cached == null)
				{
					jobsRequiringQuery[job.Id.ToString()] = job.Id;
					continue;
				}

				foreach (var relationship in cached)
				{
					jobIdByRelationshipId[relationship.Id] = job.Id;
					toDelete.Add(relationship);
				}
			}

			QueryJobRelationshipsToDelete(jobsRequiringQuery, jobIdByRelationshipId, toDelete);

			if (toDelete.Count == 0)
			{
				return;
			}

			DomRelationshipHandler.TryDelete(planApi, toDelete, out var domResult);
			ReportJobRelationshipFailures(domResult, jobIdByRelationshipId);
		}

		private void QueryJobRelationshipsToDelete(Dictionary<string, Guid> jobsRequiringQuery, Dictionary<Guid, Guid> jobIdByRelationshipId, List<Relationship> toDelete)
		{
			if (jobsRequiringQuery.Count == 0)
			{
				return;
			}

			var jobObjectTypeId = JobRelationshipsContext.ResolveJobObjectTypeId(planApi);
			if (jobObjectTypeId == Guid.Empty)
			{
				return;
			}

			var filter = JobRelationshipsContext.BuildLinkedObjectFilter(jobObjectTypeId, jobsRequiringQuery.Keys);

			foreach (var relationship in planApi.Relationships.Read(filter))
			{
				var jobObjectId = relationship.Parent?.ObjectTypeId == jobObjectTypeId && jobsRequiringQuery.ContainsKey(relationship.Parent.ObjectId ?? String.Empty)
					? relationship.Parent.ObjectId
					: relationship.Child?.ObjectId;

				if (jobObjectId != null && jobsRequiringQuery.TryGetValue(jobObjectId, out var jobId))
				{
					jobIdByRelationshipId[relationship.Id] = jobId;
					toDelete.Add(relationship);
				}
			}
		}

		private void ReportJobRelationshipFailures(DomInstanceBulkOperationResult<Storage.DOM.SlcRelationships.LinksInstance> result, Dictionary<Guid, Guid> jobIdByRelationshipId)
		{
			if (result == null || !result.HasFailures)
			{
				return;
			}

			foreach (var id in result.UnsuccessfulIds)
			{
				if (!jobIdByRelationshipId.TryGetValue(id, out var jobId))
				{
					planApi.Logger.Error(this, $"Failed to find job ID for relationship ID {id}.");
					continue;
				}

				ReportError(jobId);

				if (result.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(jobId, traceData);
				}
			}
		}

		private void CreateOrUpdatePropertySettingCollections(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			// Make sure every job has a property values context so that newly created scopes
			// (owner and nodes) pick up the correct LinkedObjectId when the user added properties
			// prior to saving.
			foreach (var job in apiJobs)
			{
				job.EnsureContext();
			}

			var ownerScopes = new List<KeyValuePair<Guid, PropertySettingsScope>>();
			foreach (var job in apiJobs)
			{
				ownerScopes.Add(new KeyValuePair<Guid, PropertySettingsScope>(job.Id, job.PropertySettingsScope));

				foreach (var node in job.NodeGraph.Nodes)
				{
					ownerScopes.Add(new KeyValuePair<Guid, PropertySettingsScope>(job.Id, node.PropertySettingsScope));
				}
			}

			var (toCreateOrUpdate, toDelete, jobIdByCollectionId) = ownerScopes.BuildPersistenceActions();

			if (toCreateOrUpdate.Count > 0)
			{
				DomPropertySettingCollectionHandler.TryCreateOrUpdate(planApi, toCreateOrUpdate, out var result);
				ReportPropertySettingCollectionFailures(result, jobIdByCollectionId);
			}

			if (toDelete.Count > 0)
			{
				DomPropertySettingCollectionHandler.TryDelete(planApi, toDelete, out var result);
				ReportPropertySettingCollectionFailures(result, jobIdByCollectionId);
			}
		}

		private void DeletePropertySettingCollections(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			if (apiJobs.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided jobs are valid", nameof(apiJobs));
			}

			var jobIdByCollectionId = new Dictionary<Guid, Guid>();
			var toDelete = new List<PropertySettingCollection>();

			var jobsRequiringQuery = CollectCachedCollectionsToDelete(apiJobs, jobIdByCollectionId, toDelete);
			QueryCollectionsToDelete(jobsRequiringQuery, jobIdByCollectionId, toDelete);

			if (toDelete.Count == 0)
			{
				return;
			}

			DomPropertySettingCollectionHandler.TryDelete(planApi, toDelete, out var domResult);
			ReportPropertySettingCollectionFailures(domResult, jobIdByCollectionId);
		}

		private static Dictionary<string, Guid> CollectCachedCollectionsToDelete(ICollection<Job> apiJobs, Dictionary<Guid, Guid> jobIdByCollectionId, List<PropertySettingCollection> toDelete)
		{
			var jobsRequiringQuery = new Dictionary<string, Guid>();

			foreach (var job in apiJobs)
			{
				var cached = job.PropertySettingsContext?.TryGetCachedOriginalCollections();
				if (cached == null)
				{
					jobsRequiringQuery[job.Id.ToString()] = job.Id;
					continue;
				}

				foreach (var collection in cached)
				{
					jobIdByCollectionId[collection.Id] = job.Id;
					toDelete.Add(collection);
				}
			}

			return jobsRequiringQuery;
		}

		private void QueryCollectionsToDelete(Dictionary<string, Guid> jobsRequiringQuery, Dictionary<Guid, Guid> jobIdByCollectionId, List<PropertySettingCollection> toDelete)
		{
			if (jobsRequiringQuery.Count == 0)
			{
				return;
			}

			var linkedObjectIdFilter = new ORFilterElement<PropertySettingCollection>(
				jobsRequiringQuery.Keys.Select(id => PropertySettingCollectionExposers.LinkedObjectId.Equal(id)).ToArray());

			var filter = new ANDFilterElement<PropertySettingCollection>(
				linkedObjectIdFilter,
				PropertySettingCollectionExposers.Scope.Equal(PropertySettingsContext.MediaOpsScope));

			foreach (var collection in planApi.PropertySettingCollections.Read(filter))
			{
				if (collection.LinkedObjectId != null && jobsRequiringQuery.TryGetValue(collection.LinkedObjectId, out var jobId))
				{
					jobIdByCollectionId[collection.Id] = jobId;
					toDelete.Add(collection);
				}
			}
		}

		private void ReportPropertySettingCollectionFailures(
			DomInstanceBulkOperationResult<Storage.DOM.SlcProperties.PropertyValuesInstance> result,
			Dictionary<Guid, Guid> jobIdByCollectionId)
		{
			if (result == null || !result.HasFailures)
			{
				return;
			}

			foreach (var id in result.UnsuccessfulIds)
			{
				if (!jobIdByCollectionId.TryGetValue(id, out var jobId))
				{
					planApi.Logger.Error(this, $"Failed to find job ID for property value collection ID {id}.");
					continue;
				}

				ReportError(jobId);

				if (result.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(jobId, traceData);
				}
			}
		}

		private void UpdateCaches(ICollection<DomJob> domJobs)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return;
			}

			foreach (var domJob in domJobs)
			{
				UpdateResourceCache(domJob);
				UpdateResolvedReferenceCache(domJob);
				UpdateOrchestrationSettingsCache(domJob);
			}
		}

		private void UpdateResolvedReferenceCache(DomJob domJob)
		{
			if (resolvedReferencesByJobId.TryGetValue(domJob.ID.Id, out var resolvedReferences) && resolvedReferences.Count > 0)
			{
				domJob.ResolvedReferenceCache.Set(resolvedReferences);
			}
		}

		private void UpdateOrchestrationSettingsCache(DomJob domJob)
		{
			if (orchestrationSettingsByJobId.TryGetValue(domJob.ID.Id, out var orchestrationSettings) && orchestrationSettings.Count > 0)
			{
				domJob.OrchestrationSettingsCache.SetCache(orchestrationSettings.ToDictionary(x => x.Id));
			}
		}

		private void UpdateResourceCache(DomJob domJob)
		{
			if (resourcesById == null)
			{
				return;
			}

			var resourceIds = domJob.Nodes
				.Where(x => x.NodeType == Storage.DOM.SlcWorkflow.SlcWorkflowIds.Enums.Nodetype.Resource)
				.Select(x => x.ReferenceId)
				.Distinct()
				.ToList();

			var domResources = new List<DomResource>();
			foreach (var resourceId in resourceIds)
			{
				if (!resourcesById.TryGetValue(resourceId, out var resource))
				{
					continue;
				}

				domResources.Add(resource.OriginalInstance);
			}

			if (domResources.Count > 0)
			{
				domJob.DomInstanceCache.SetCache(domResources);
			}
		}

		private void AssignKeys(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			var toAssign = apiJobs.Where(x => x.IsNew && string.IsNullOrEmpty(x.Key)).ToList();
			if (toAssign.Count == 0)
			{
				return;
			}

			DomJobSettingHandler.TryGetNextKeys(planApi, toAssign.Count, out var keys, out var result);

			if (result.HasFailures)
			{
				var traceData = result.TraceDataPerItem.First().Value;

				foreach (var job in apiJobs)
				{
					ReportError(job.Id, traceData.ErrorData.FirstOrDefault() ?? new MediaOpsErrorData { ErrorMessage = "Failed to generate key." });
				}

				return;
			}

			for (int i = 0; i < toAssign.Count; i++)
			{
				toAssign[i].AssignKey(keys[i]);
			}
		}

		private void AssignNames(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			var toAssign = apiJobs.Where(x => x.IsNew && string.IsNullOrEmpty(x.Name)).ToList();
			if (toAssign.Count == 0)
			{
				return;
			}

			foreach (var job in toAssign)
			{
				job.Name = job.Key;
			}
		}

		private void ApplyNodeTimings(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			foreach (var job in apiJobs)
			{
				var requested = JobTimingWindow.FromJob(job);

				JobNodeTimingResolver.Apply(job.State, requested, currentTime, job.NodeGraph);
			}
		}

		private void ValidateIdsNotInUse(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			var jobsRequiringValidation = apiJobs.Where(x => x.IsNew && x.HasUserDefinedId).ToList();
			if (jobsRequiringValidation.Count == 0)
			{
				return;
			}

			var jobsWithDuplicateIds = jobsRequiringValidation
				.GroupBy(pool => pool.Id)
				.Where(g => g.Count() > 1)
				.SelectMany(x => x)
				.ToList();

			foreach (var job in jobsWithDuplicateIds)
			{
				var error = new JobDuplicateIdError
				{
					ErrorMessage = $"Job '{job.Name}' has a duplicate ID.",
					Id = job.Id,
				};

				ReportError(job.Id, error);

				jobsRequiringValidation.Remove(job);
			}

			foreach (var foundInstance in planApi.DomHelpers.SlcWorkflowHelper.GetWorkflowInstances(jobsRequiringValidation.Select(x => x.Id)))
			{
				planApi.Logger.Information(this, $"ID is already in use by a Workflow instance.", [foundInstance.ID.Id]);

				var error = new JobIdInUseError
				{
					ErrorMessage = "ID is already in use.",
					Id = foundInstance.ID.Id,
				};

				ReportError(foundInstance.ID.Id, error);
			}
		}

		private void ValidateStateForUpdateAction(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			foreach (var job in apiJobs.Where(x => x.State == JobState.Completed || x.State == JobState.Canceled))
			{
				var error = new JobInvalidStateError
				{
					ErrorMessage = "Not allowed to update a job that is completed or canceled.",
					Id = job.Id,
				};

				ReportError(job.Id, error);
			}
		}

		// The state rules, the state-dependent validations and the node timings ran against the jobs as they were read,
		// before the lock was granted. A job whose stored state changed since then is rejected, because none of these
		// checks hold for the state that would be updated. The stored jobs are returned so they are not read twice.
		private Dictionary<Guid, DomJob> ValidateStoredStateForUpdateAction(ICollection<Job> apiJobs)
		{
			if (apiJobs.Count == 0)
			{
				return new Dictionary<Guid, DomJob>();
			}

			var storedJobsById = planApi.DomHelpers.SlcWorkflowHelper.GetJobs(apiJobs.Select(x => x.Id)).ToDictionary(x => x.ID.Id);
			foreach (var job in apiJobs)
			{
				// A job that no longer exists is reported by the change detection.
				if (!storedJobsById.TryGetValue(job.Id, out var storedJob) || storedJob.Status == job.OriginalInstance.Status)
				{
					continue;
				}

				var storedState = EnumExtensions.MapEnum<Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum, JobState>(storedJob.Status);
				ReportError(job.Id, new JobInvalidStateError
				{
					ErrorMessage = $"The state of the job changed from {job.State} to {storedState} after the job was read. Read the job again and retry the update.",
					Id = job.Id,
				});
			}

			return storedJobsById;
		}

		private void ValidateStateForDeleteAction(ICollection<Job> apiJobs, bool forceDelete)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			var isNew = apiJobs.Where(x => x.IsNew).ToList();
			foreach (var job in isNew)
			{
				var error = new JobInvalidStateError
				{
					ErrorMessage = "Not allowed to delete a job that has not been created yet.",
					Id = job.Id,
				};

				ReportError(job.Id, error);
			}

			if (forceDelete)
			{
				return;
			}

			foreach (var job in apiJobs
				.Except(isNew)
				.Where(x => x.State != JobState.Draft && x.State != JobState.Canceled && x.State != JobState.Completed))
			{
				var error = new JobInvalidStateError
				{
					ErrorMessage = "Not allowed to delete a job that is not in Draft, Canceled or Completed state.",
					Id = job.Id,
				};

				ReportError(job.Id, error);
			}
		}

		private void ValidateStateForSaveAsTentativeFromDraftAction(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => x.IsNew || x.State != JobState.Draft))
			{
				ReportError(job.Id, new JobInvalidStateError
				{
					ErrorMessage = "Only jobs in Draft state can be moved to Tentative state.",
					Id = job.Id,
				});
			}
		}

		private void ValidateStateForConfirmFromTentativeAction(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => x.IsNew || x.State != JobState.Tentative))
			{
				ReportError(job.Id, new JobInvalidStateError
				{
					ErrorMessage = "Only jobs in Tentative state can be confirmed.",
					Id = job.Id,
				});
			}
		}

		private void ValidateStateForCancelAction(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => x.IsNew || (x.State != JobState.Tentative && x.State != JobState.Confirmed)))
			{
				ReportError(job.Id, new JobInvalidStateError
				{
					ErrorMessage = "Only jobs in Tentative or Confirmed state can be canceled.",
					Id = job.Id,
				});
			}
		}

		private void ValidateStateForReturnToTentativeAction(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => x.IsNew || x.State != JobState.Confirmed))
			{
				ReportError(job.Id, new JobInvalidStateError
				{
					ErrorMessage = "Only jobs in Confirmed state can be returned to Tentative state.",
					Id = job.Id,
				});
			}
		}

		private void ValidateStateForMarkAsCompletedAction(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => x.IsNew || (x.State != JobState.Draft && x.State != JobState.Tentative)))
			{
				ReportError(job.Id, new JobInvalidStateError
				{
					ErrorMessage = "Only jobs in Draft or Tentative state can be marked as completed.",
					Id = job.Id,
				});
			}
		}

		private void ValidateEndInPast(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => IsValid(x) && x.End > currentTime))
			{
				ReportError(job.Id, new JobInvalidEndTimeError
				{
					ErrorMessage = "Only jobs whose end time lies in the past can be marked as completed.",
					Id = job.Id,
					End = job.End,
				});
			}
		}

		private void ValidateStateForStartAction(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => x.IsNew || x.State != JobState.Confirmed))
			{
				ReportError(job.Id, new JobInvalidStateError
				{
					ErrorMessage = "Only jobs in Confirmed state can be manually started.",
					Id = job.Id,
				});
			}
		}

		private void ValidateNewStartTime(ICollection<Job> apiJobs, JobStartOptions options)
		{
			if (!options.NewStartTime.HasValue)
			{
				return;
			}

			var newStartTime = options.NewStartTime.Value;
			foreach (var job in apiJobs.Where(x => IsValid(x) && (newStartTime < currentTime + JobNodeTimingResolver.GuardTime || x.End - newStartTime < JobNodeTimingResolver.GuardTime)))
			{
				ReportError(job.Id, new JobInvalidStartTimeError
				{
					ErrorMessage = $"The new start time must be at least {JobNodeTimingResolver.GuardTime.TotalSeconds:0} seconds in the future and leave at least {JobNodeTimingResolver.GuardTime.TotalSeconds:0} seconds until the job's end time.",
					Id = job.Id,
					Start = newStartTime,
				});
			}
		}

		// A Tentative or Running job is not rejected here: the reservation start event that drives this transition can be
		// handled while the confirm that created the running reservation still holds the job lock, so the job can have
		// moved on by the time the lock is granted. Their stored state is re-evaluated under the lock instead.
		private void ValidateStateForTransitionToRunningAction(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => x.IsNew || (x.State != JobState.Confirmed && x.State != JobState.Tentative && x.State != JobState.Running)))
			{
				ReportError(job.Id, new JobInvalidStateError
				{
					ErrorMessage = "Only jobs in Confirmed state can be transitioned to running.",
					Id = job.Id,
				});
			}
		}

		private void ValidateStateForStopAction(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => x.IsNew || x.State != JobState.Running))
			{
				ReportError(job.Id, new JobInvalidStateError
				{
					ErrorMessage = "Only jobs in Running state can be stopped.",
					Id = job.Id,
				});
			}
		}

		private void ValidateNotRunningInPreRoll(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => IsValid(x) && x.PreRollStart < currentTime && currentTime < x.Start))
			{
				ReportError(job.Id, new JobRunningInPreRollError
				{
					ErrorMessage = "The job cannot be stopped while it is running in its pre-roll.",
					Id = job.Id,
				});
			}
		}

		private void ValidateNotRunningInPostRoll(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => IsValid(x) && x.End < currentTime && currentTime < x.PostRollEnd))
			{
				ReportError(job.Id, new JobRunningInPostRollError
				{
					ErrorMessage = "The job cannot be stopped while it is running in its post-roll.",
					Id = job.Id,
				});
			}
		}

		private void ValidateNewPostRollEnd(ICollection<Job> apiJobs, JobStopOptions options, DateTimeOffset time)
		{
			if (!options.NewPostRollEnd.HasValue)
			{
				return;
			}

			var newPostRollEnd = options.NewPostRollEnd.Value;
			if (newPostRollEnd >= time + JobNodeTimingResolver.GuardTime)
			{
				return;
			}

			foreach (var job in apiJobs.Where(IsValid))
			{
				ReportError(job.Id, new JobInvalidPostRollError
				{
					ErrorMessage = $"The new post-roll end time must be at least {JobNodeTimingResolver.GuardTime.TotalSeconds:0} seconds in the future.",
					Id = job.Id,
					PostRollEnd = newPostRollEnd,
					End = job.End,
				});
			}
		}

		// An ongoing reservation proves its start has been reached. The reservation is therefore authoritative; the DOM
		// pre-roll start is only used to explain why a reservation that is not ongoing cannot transition its job.
		private void ValidateReservationIsRunning(ICollection<Job> apiJobs)
		{
			var validJobs = apiJobs.Where(IsValid).ToList();
			if (validJobs.Count == 0)
			{
				return;
			}

			var domJobs = validJobs.Select(x => x.OriginalInstance).ToList();

			CoreJobHandler.TryVerifyOngoing(planApi, domJobs, out var coreResult);

			var jobsById = validJobs.ToDictionary(x => x.Id);
			foreach (var id in coreResult.UnsuccessfulIds)
			{
				ReportError(id);

				if (coreResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(id, traceData);
				}

				if (jobsById.TryGetValue(id, out var job) && job.PreRollStart > currentTime)
				{
					ReportError(id, new JobPreRollStartNotReachedError
					{
						ErrorMessage = "The job cannot be transitioned to running before its pre-roll start time has passed.",
						Id = id,
						PreRollStart = job.PreRollStart,
					});
				}
			}
		}

		// A Confirmed job is not rejected here: its reservation start event can have been lost (for example because the job
		// was locked at that moment), so a Confirmed job whose reservation ended is moved over Running to Completed. The
		// stored state is re-evaluated under the lock.
		private void ValidateStateForTransitionToCompletedAction(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => x.IsNew || (x.State != JobState.Running && x.State != JobState.Confirmed)))
			{
				ReportError(job.Id, new JobInvalidStateError
				{
					ErrorMessage = "Only jobs in Running state can be transitioned to completed.",
					Id = job.Id,
				});
			}
		}

		// The core reservation always covers the entire post-roll, so an ended reservation proves the post-roll is over.
		// The reservation is therefore the only source of truth for completing a job; the DOM job's post-roll end is only
		// used to explain why a job whose reservation has not ended yet cannot be completed. Relying on the DOM post-roll
		// end on its own would reject a job that was stopped early, because a stop moves and persists the reservation
		// before the DOM job, so the DOM job can still hold its original (future) post-roll end when the reservation end
		// event triggers the completion.
		private void ValidateReservationIsEnded(ICollection<Job> apiJobs)
		{
			var validJobs = apiJobs.Where(IsValid).ToList();
			if (validJobs.Count == 0)
			{
				return;
			}

			var domJobs = validJobs.Select(x => x.OriginalInstance).ToList();

			CoreJobHandler.TryVerifyEnded(planApi, domJobs, out var coreResult);

			var jobsById = validJobs.ToDictionary(x => x.Id);
			foreach (var id in coreResult.UnsuccessfulIds)
			{
				ReportError(id);

				if (coreResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(id, traceData);
				}

				if (jobsById.TryGetValue(id, out var job) && job.PostRollEnd > currentTime)
				{
					ReportError(id, new JobPostRollEndNotReachedError
					{
						ErrorMessage = "The job cannot be transitioned to completed before its post-roll end time has passed.",
						Id = id,
						PostRollEnd = job.PostRollEnd,
					});
				}
			}
		}

		private void ValidateNoResourcePoolNodeForLiveJob(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			// A Confirmed or Running job is backed by a confirmed reservation, which can only hold concrete resources.
			// A resource pool node represents an unresolved booking, so it is rejected for jobs in those states.
			foreach (var job in apiJobs.Where(x => IsValid(x) && (x.State == JobState.Confirmed || x.State == JobState.Running)))
			{
				foreach (var node in job.NodeGraph.Nodes.Where(x => x.IsResourcePoolNode(out _)))
				{
					ReportError(job.Id, new JobResourcePoolNodeNotAllowedError
					{
						ErrorMessage = "A resource pool node is not allowed on a job in the Confirmed or Running state.",
						Id = job.Id,
						NodeId = node.Id,
					});
				}
			}
		}

		private void ValidateNoNodeGraphChangesInPostRoll(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			// Once a running job reached its end time it only has its post-roll left, during which its resources are
			// being released. Changing the topology at that point has no effect on the execution, so it is rejected.
			// The check is >= and not > so a job that is stopped and edited within the same clock tick is covered too.
			foreach (var job in apiJobs.Where(x => IsValid(x) && !x.IsNew && x.State == JobState.Running && currentTime >= x.End))
			{
				foreach (var error in JobNodeGraphPostRollFreezeValidator.Validate(job.Id, job.NodeGraph, job.OriginalInstance))
				{
					ReportError(job.Id, error);
				}
			}
		}

		private void ValidateAllNodesHaveResourceAssigned(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(IsValid))
			{
				foreach (var node in job.NodeGraph.Nodes)
				{
					if (node.IsResourcePoolNode(out _) || (node.IsResourceNode(out var resourceNode) && resourceNode.ResourceId == Guid.Empty))
					{
						ReportError(job.Id, new JobResourceNotAssignedError
						{
							ErrorMessage = "A job can only be confirmed when all of its nodes have a concrete resource assigned.",
							Id = job.Id,
							NodeId = node.Id,
						});
					}
				}
			}
		}

		private void ValidateNoMissingMandatoryConfiguration(ICollection<Job> apiJobs)
		{
			var validJobs = apiJobs.Where(IsValid).ToList();
			if (validJobs.Count == 0)
			{
				return;
			}

			foreach (var job in validJobs)
			{
				if (job.ConfigurationState == ConfigurationState.MandatoryValuesMissing)
				{
					ReportError(job.Id, new JobMissingMandatoryConfigurationError
					{
						ErrorMessage = "A job can only be confirmed when all mandatory configuration values are provided.",
						Id = job.Id,
					});
				}

				foreach (var node in job.NodeGraph.Nodes.Where(x => x.ConfigurationState == ConfigurationState.MandatoryValuesMissing))
				{
					ReportError(job.Id, new JobNodeMissingMandatoryConfigurationError
					{
						ErrorMessage = "A job can only be confirmed when all mandatory configuration values are provided.",
						Id = job.Id,
						NodeId = node.Id,
					});
				}
			}
		}

		private void ValidateReferencesForConfirm(ICollection<Job> apiJobs)
		{
			var eventReferenceValidator = new OrchestrationEventReferenceValidator(planApi, referenceDefinitions);

			foreach (var job in apiJobs.Where(IsValid))
			{
				var resolver = new JobReferenceResolver(planApi, job, referenceDefinitions);
				var resolution = new JobReferenceValidator(resolver, referenceDefinitions).Resolve(job);

				ReportUnresolvedSettings(job.Id, resolver, resolution);

				// A confirmed job reports the references of its orchestration events on every update, so they have to be usable from the start.
				var eventFailures = EnumerateOrchestrationSettings(job)
					.SelectMany(x => eventReferenceValidator.GetFailures(x.Settings, resolver, x.OwningNodeId).Select(f => (x.OwningNodeId, f.Reference, f.Reason)));

				foreach (var (nodeId, reference, reason) in eventFailures)
				{
					var label = resolver.GetDisplayLabel(reference);
					ReportError(job.Id, new JobUnresolvedReferenceError
					{
						Id = job.Id,
						Reference = label,
						NodeId = nodeId,
						ErrorMessage = $"Reference '{label}' {reason}",
					});
				}
			}
		}

		private void ReportUnresolvedSettings(Guid jobId, ReferenceResolver resolver, JobReferenceResolution resolution)
		{
			foreach (var unresolved in resolution.UnresolvedSettings)
			{
				var label = resolver.GetDisplayLabel(unresolved.Reference);
				ReportError(jobId, new JobUnresolvedReferenceError
				{
					Id = jobId,
					Reference = label,
					NodeId = unresolved.NodeId,
					SettingId = unresolved.SettingId,
					ErrorMessage = $"Reference '{label}' {unresolved.Reason}",
				});
			}
		}

		private static IEnumerable<(OrchestrationSettings Settings, string OwningNodeId)> EnumerateOrchestrationSettings(Job job)
		{
			yield return (job.OrchestrationSettings, null);

			foreach (var node in job.NodeGraph.Nodes)
			{
				yield return (node.OrchestrationSettings, node.Id);
			}
		}

		private void ValidateKeys(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			var requiringValidation = apiJobs.Where(x => !string.IsNullOrEmpty(x.Key)).ToList();

			foreach (var job in requiringValidation.Where(x => !InputValidator.IsNonEmptyText(x.Key)).ToArray())
			{
				var error = new JobInvalidKeyError
				{
					ErrorMessage = $"Key cannot be empty.",
					Id = job.Id,
				};

				ReportError(job.Id, error);
				requiringValidation.Remove(job);
			}

			foreach (var job in requiringValidation.Where(x => !InputValidator.HasValidTextLength(x.Key)).ToArray())
			{
				var error = new JobInvalidKeyError
				{
					ErrorMessage = $"Key exceeds maximum length of {InputValidator.DefaultMaxTextLength} characters.",
					Key = job.Key,
					Id = job.Id,
				};

				ReportError(job.Id, error);
			}
		}

		private void ValidateNames(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			var requiringValidation = apiJobs.Where(x => !string.IsNullOrEmpty(x.Name)).ToList();

			foreach (var job in requiringValidation.Where(x => !InputValidator.IsNonEmptyText(x.Name)).ToArray())
			{
				var error = new JobInvalidNameError
				{
					ErrorMessage = $"Name cannot be empty.",
					Id = job.Id,
				};

				ReportError(job.Id, error);
				requiringValidation.Remove(job);
			}

			foreach (var job in requiringValidation.Where(x => !InputValidator.HasValidTextLength(x.Name)).ToArray())
			{
				var error = new JobInvalidNameError
				{
					ErrorMessage = $"Name exceeds maximum length of {InputValidator.DefaultMaxTextLength} characters.",
					Name = job.Name,
					Id = job.Id,
				};

				ReportError(job.Id, error);
			}
		}

		private void ValidateCategories(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}
			if (apiJobs.Count == 0)
			{
				return;
			}

			var toValidate = apiJobs.Where(x => !string.IsNullOrEmpty(x.JobTypeCategoryId)).ToList();
			if (toValidate.Count == 0)
			{
				return;
			}

			var scope = planApi.Categories.Scopes.Read(ScopeExposers.Name.Equal(CategoryScopes.JobTypes)).FirstOrDefault();
			if (scope == null)
			{
				foreach (var job in toValidate)
				{
					// The 'Scheduled' category has a fixed, well-known id, so it must not raise a scope-not-found error.
					if (IsScheduledCategory(job.JobTypeCategoryId))
					{
						job.JobTypeCategoryId = Convert.ToString(JobTypes.Scheduled);
						continue;
					}

					var error = new JobCategoryScopeNotFoundError
					{
						ErrorMessage = $"Category with scope '{CategoryScopes.JobTypes}' not found.",
						Id = job.Id,
					};

					ReportError(job.Id, error);
				}

				return;
			}

			var categories = planApi.Categories.Categories.GetByScope(scope).ToList();
			var categoryIds = categories.Select(x => x.ID.ToString()).ToHashSet();

			foreach (var job in toValidate)
			{
				if (!categoryIds.Contains(job.JobTypeCategoryId))
				{
					if (IsScheduledCategory(job.JobTypeCategoryId))
					{
						// Translate previous fixed source to new fixed category id.
						job.JobTypeCategoryId = Convert.ToString(JobTypes.Scheduled);
						continue;
					}

					var error = new JobCategoryNotFoundError
					{
						ErrorMessage = $"Category with ID '{job.JobTypeCategoryId}' not found in Scope '{CategoryScopes.JobTypes}'.",
						CategoryId = job.JobTypeCategoryId,
						Id = job.Id,
					};

					ReportError(job.Id, error);
				}
			}
		}

		private void ValidateRecurringJobIds(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			var toValidate = apiJobs.Where(x => x.RecurringJobId != Guid.Empty).ToList();
			if (toValidate.Count == 0)
			{
				return;
			}

			// Cache existence results per unique recurring job id so we hit the backend at most once per id
			// for the whole batch, even if many jobs in the batch reference the same recurring job.
			var existsByRecurringJobId = new Dictionary<Guid, bool>();

			foreach (var job in toValidate)
			{
				if (!existsByRecurringJobId.TryGetValue(job.RecurringJobId, out var exists))
				{
					exists = planApi.RecurringJobs.Count(RecurringJobExposers.Id.Equal(job.RecurringJobId)) > 0;
					existsByRecurringJobId[job.RecurringJobId] = exists;
				}

				if (!exists)
				{
					var error = new JobRecurringJobNotFoundError
					{
						ErrorMessage = $"Recurring job with ID '{job.RecurringJobId}' referenced by job '{job.Id}' was not found.",
						RecurringJobId = job.RecurringJobId,
						Id = job.Id,
					};

					ReportError(job.Id, error);
				}
			}
		}

		private static bool IsScheduledCategory(string categoryId)
		{
			// The 'Scheduled' category is identified by its fixed id, or by the legacy fixed source value "Scheduling".
			return String.Equals(categoryId, Convert.ToString(JobTypes.Scheduled), StringComparison.InvariantCultureIgnoreCase)
				|| String.Equals(categoryId, "Scheduling", StringComparison.InvariantCultureIgnoreCase);
		}

		/// <summary>
		/// Determines which timing boundaries this operation changes compared to the stored job.
		/// </summary>
		/// <remarks>
		/// The timing validations are only applied to the boundaries that are actually being changed. A stored boundary
		/// that no longer satisfies the current rules (for example a pre-roll start that reflects the sub-second core
		/// reservation start of a manually started job) must not block an update that only touches other fields such as
		/// the description. Every boundary of a new job is considered changed so a created job is fully validated.
		/// </remarks>
		private static JobTimingFieldChanges GetTimingChanges(Job job)
		{
			if (job.IsNew)
			{
				return new JobTimingFieldChanges(true, true, true, true);
			}

			return JobTimingWindow.FromJob(job).GetChanges(JobTimingWindow.FromInstance(job.OriginalInstance));
		}

		private void ValidateRelationshipEndpoints(ICollection<Job> apiJobs)
		{
			foreach (var job in apiJobs.Where(x => x.JobRelationshipsScope != null))
			{
				foreach (var endpoint in job.JobRelationshipsScope.GetChangedDuplicates())
				{
					ReportError(job.Id, new JobDuplicateRelationshipEndpointError
					{
						ErrorMessage = $"More than one link of job '{job.Name}' points at object '{endpoint.ObjectId}'.",
						Id = job.Id,
						ObjectTypeId = endpoint.ObjectTypeId,
						ObjectId = endpoint.ObjectId,
					});
				}
			}
		}

		private void ValidateDescription(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			foreach (var job in apiJobs.Where(x => InputValidator.IsNonEmptyText(x.Description) && !InputValidator.HasValidTextSize(x.Description)))
			{
				var error = new JobInvalidDescriptionError
				{
					ErrorMessage = $"Description exceeds maximum size of {InputValidator.DefaultMaxTextSize} bytes.",
					Description = job.Description,
					Id = job.Id,
				};

				ReportError(job.Id, error);
			}
		}

		private void ValidateNotes(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			foreach (var job in apiJobs.Where(x => InputValidator.IsNonEmptyText(x.Notes) && !InputValidator.HasValidTextSize(x.Notes)))
			{
				var error = new JobInvalidNotesError
				{
					ErrorMessage = $"Notes exceeds maximum size of {InputValidator.DefaultMaxTextSize} bytes.",
					Notes = job.Notes,
					Id = job.Id,
				};

				ReportError(job.Id, error);
			}
		}

		private void ValidateTimings(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			// The timing changes are determined once per job so the comparison with the stored job is not repeated for every rule.
			var toValidate = apiJobs.Select(x => new { Job = x, Changes = GetTimingChanges(x) }).ToList();

			foreach (var candidate in toValidate.Where(x => x.Job.Start == default).ToArray())
			{
				var error = new JobInvalidStartTimeError
				{
					ErrorMessage = "Start time is required.",
					Id = candidate.Job.Id,
					Start = candidate.Job.Start,
				};

				ReportError(candidate.Job.Id, error);
				toValidate.Remove(candidate);
			}

			foreach (var candidate in toValidate.Where(x => x.Job.End == default).ToArray())
			{
				var error = new JobInvalidEndTimeError
				{
					ErrorMessage = "End time is required.",
					Id = candidate.Job.Id,
					End = candidate.Job.End,
				};

				ReportError(candidate.Job.Id, error);
				toValidate.Remove(candidate);
			}

			foreach (var candidate in toValidate.Where(x => x.Changes.StartChanged && x.Job.Start.Ticks % TimeSpan.TicksPerSecond != 0))
			{
				var error = new JobInvalidStartTimeError
				{
					ErrorMessage = "Start time must not have sub-second precision.",
					Id = candidate.Job.Id,
					Start = candidate.Job.Start,
				};

				ReportError(candidate.Job.Id, error);
			}

			foreach (var candidate in toValidate.Where(x => x.Changes.EndChanged && x.Job.End.Ticks % TimeSpan.TicksPerSecond != 0))
			{
				var error = new JobInvalidEndTimeError
				{
					ErrorMessage = "End time must not have sub-second precision.",
					Id = candidate.Job.Id,
					End = candidate.Job.End,
				};

				ReportError(candidate.Job.Id, error);
			}

			foreach (var candidate in toValidate.Where(x => x.Changes.AnyStartOrEndChanged && x.Job.End - x.Job.Start < JobNodeTimingResolver.GuardTime))
			{
				var error = new JobInvalidTimingError
				{
					ErrorMessage = $"The duration between the start and end time must be at least {JobNodeTimingResolver.GuardTime.TotalSeconds:0} seconds.",
					Id = candidate.Job.Id,
					Start = candidate.Job.Start,
					End = candidate.Job.End,
				};

				ReportError(candidate.Job.Id, error);
			}
		}

		private void ValidatePreRoll(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			// The timing changes are determined once per job so the comparison with the stored job is not repeated for every rule.
			var toValidate = apiJobs.Select(x => new { Job = x, Changes = GetTimingChanges(x) }).ToList();

			foreach (var candidate in toValidate.Where(x => x.Job.PreRollStart == default).ToArray())
			{
				var error = new JobInvalidPreRollError
				{
					ErrorMessage = "Pre-roll start time is required.",
					Id = candidate.Job.Id,
					PreRollStart = candidate.Job.PreRollStart,
					Start = candidate.Job.Start,
				};

				ReportError(candidate.Job.Id, error);
				toValidate.Remove(candidate);
			}

			foreach (var candidate in toValidate.Where(x => x.Changes.PreRollStartChanged && x.Job.PreRollStart.Ticks % TimeSpan.TicksPerSecond != 0).ToArray())
			{
				var error = new JobInvalidPreRollError
				{
					ErrorMessage = "Pre-roll start time must not have sub-second precision.",
					Id = candidate.Job.Id,
					PreRollStart = candidate.Job.PreRollStart,
					Start = candidate.Job.Start,
				};

				ReportError(candidate.Job.Id, error);
				toValidate.Remove(candidate);
			}

			foreach (var candidate in toValidate.Where(x => x.Changes.AnyStartTimingChanged && x.Job.PreRollStart > x.Job.Start))
			{
				var error = new JobInvalidPreRollError
				{
					ErrorMessage = "Pre-roll start cannot be after the job start time.",
					Id = candidate.Job.Id,
					PreRollStart = candidate.Job.PreRollStart,
					Start = candidate.Job.Start,
				};

				ReportError(candidate.Job.Id, error);
			}

			foreach (var candidate in toValidate.Where(x => x.Changes.AnyStartTimingChanged && x.Job.PreRollStart < x.Job.Start && x.Job.Start - x.Job.PreRollStart < JobNodeTimingResolver.GuardTime))
			{
				var error = new JobInvalidPreRollError
				{
					ErrorMessage = $"The pre-roll duration must be at least {JobNodeTimingResolver.GuardTime.TotalSeconds:0} seconds.",
					Id = candidate.Job.Id,
					PreRollStart = candidate.Job.PreRollStart,
					Start = candidate.Job.Start,
				};

				ReportError(candidate.Job.Id, error);
			}
		}

		private void ValidatePostRoll(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			// The timing changes are determined once per job so the comparison with the stored job is not repeated for every rule.
			var toValidate = apiJobs.Select(x => new { Job = x, Changes = GetTimingChanges(x) }).ToList();

			foreach (var candidate in toValidate.Where(x => x.Job.PostRollEnd == default).ToArray())
			{
				var error = new JobInvalidPostRollError
				{
					ErrorMessage = "Post-roll end time is required.",
					Id = candidate.Job.Id,
					PostRollEnd = candidate.Job.PostRollEnd,
					End = candidate.Job.End,
				};

				ReportError(candidate.Job.Id, error);
				toValidate.Remove(candidate);
			}

			foreach (var candidate in toValidate.Where(x => x.Changes.PostRollEndChanged && x.Job.PostRollEnd.Ticks % TimeSpan.TicksPerSecond != 0).ToArray())
			{
				var error = new JobInvalidPostRollError
				{
					ErrorMessage = "Post-roll end time must not have sub-second precision.",
					Id = candidate.Job.Id,
					PostRollEnd = candidate.Job.PostRollEnd,
					End = candidate.Job.End,
				};

				ReportError(candidate.Job.Id, error);
				toValidate.Remove(candidate);
			}

			foreach (var candidate in toValidate.Where(x => x.Changes.AnyEndTimingChanged && x.Job.PostRollEnd < x.Job.End))
			{
				var error = new JobInvalidPostRollError
				{
					ErrorMessage = "Post-roll end cannot be before the job end time.",
					Id = candidate.Job.Id,
					PostRollEnd = candidate.Job.PostRollEnd,
					End = candidate.Job.End,
				};

				ReportError(candidate.Job.Id, error);
			}

			foreach (var candidate in toValidate.Where(x => x.Changes.AnyEndTimingChanged && x.Job.PostRollEnd > x.Job.End && x.Job.PostRollEnd - x.Job.End < JobNodeTimingResolver.GuardTime))
			{
				var error = new JobInvalidPostRollError
				{
					ErrorMessage = $"The post-roll duration must be at least {JobNodeTimingResolver.GuardTime.TotalSeconds:0} seconds.",
					Id = candidate.Job.Id,
					PostRollEnd = candidate.Job.PostRollEnd,
					End = candidate.Job.End,
				};

				ReportError(candidate.Job.Id, error);
			}
		}

		private void ValidateStateTimings(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			// A new job has no stored baseline, so there are no state-based change restrictions to enforce yet.
			foreach (var job in apiJobs.Where(x => !x.IsNew))
			{
				var requested = JobTimingWindow.FromJob(job);
				var original = JobTimingWindow.FromInstance(job.OriginalInstance);

				var errors = JobNodeTimingResolver.Validate(job.Id, job.State, requested, original, currentTime);
				foreach (var error in errors)
				{
					ReportError(job.Id, error);
				}
			}
		}

		private void ValidateMergedTimings(ICollection<Job> toUpdate, ICollection<DomChangeResults> changeResults, IReadOnlyDictionary<Guid, DomJob> mergedDomJobsById)
		{
			if (toUpdate == null)
			{
				throw new ArgumentNullException(nameof(toUpdate));
			}

			if (changeResults == null)
			{
				throw new ArgumentNullException(nameof(changeResults));
			}

			if (mergedDomJobsById == null)
			{
				throw new ArgumentNullException(nameof(mergedDomJobsById));
			}

			if (changeResults.Count == 0)
			{
				return;
			}

			var jobsById = toUpdate.ToDictionary(x => x.Id);

			foreach (var changeResult in changeResults.Where(IsValid))
			{
				if (!jobsById.TryGetValue(changeResult.Id, out var job)
					|| !mergedDomJobsById.TryGetValue(changeResult.Id, out var mergedDomJob))
				{
					continue;
				}

				// The merged window only matters when this user actually changed one of the timing boundaries; an
				// unrelated change (e.g. notes) cannot introduce a timing-ordering violation on its own.
				var requested = JobTimingWindow.FromJob(job);
				var original = JobTimingWindow.FromInstance(job.OriginalInstance);
				if (!requested.GetChanges(original).AnyChanged)
				{
					continue;
				}

				var mergedWindow = JobTimingWindow.FromInstance(mergedDomJob);

				var errors = JobNodeTimingResolver.ValidateTimingChainOrdering(job.Id, mergedWindow);
				foreach (var error in errors)
				{
					ReportError(job.Id, error);
				}
			}
		}

		private void ValidateNodeGraph(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			CollectReferencedIds(apiJobs, out var resourceIds, out var resourcePoolIds);

			resourcesById = planApi.Resources.Read(resourceIds).ToDictionary(x => x.Id);
			resourcePoolsById = planApi.ResourcePools.Read(resourcePoolIds).ToDictionary(x => x.Id);

			foreach (var job in apiJobs)
			{
				PassTraceData(JobNodeGraphValidator.Validate(job.Id, job.NodeGraph, resourcesById, resourcePoolsById, FlowRuleEvaluator.GetStoredConnections(job.OriginalInstance?.Nodes, job.OriginalInstance?.Connections)));
			}
		}

		// Validates that the capability and capacity requirements configured on the resource nodes can be met by the
		// resource that is assigned to them. Must run after ValidateNodeGraph so the node/resource pairing is already
		// known to be valid and the resources it read can be reused, and before the orchestration settings are persisted
		// inside the lock, so a misconfiguration never reaches the storage.
		private void ValidateNodeResourceRequirements(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			var validJobs = apiJobs.Where(IsValid).ToList();
			if (validJobs.Count == 0)
			{
				return;
			}

			// A resource inherits the capabilities of every pool it belongs to, not only of the pool its node refers to.
			LoadPoolsOfReferencedResources(validJobs);

			foreach (var job in validJobs)
			{
				PassTraceData(JobNodeResourceRequirementsValidator.Validate(job.Id, job.NodeGraph, resourcesById, resourcePoolsById));
			}
		}

		private void LoadPoolsOfReferencedResources(IEnumerable<Job> apiJobs)
		{
			var missingPoolIds = apiJobs
				.SelectMany(j => j.NodeGraph.Nodes.OfType<JobResourceNode>())
				.Select(n => resourcesById.TryGetValue(n.ResourceId, out var resource) ? resource : null)
				.Where(r => r != null)
				.SelectMany(r => r.ResourcePoolIds)
				.Where(id => id != Guid.Empty && !resourcePoolsById.ContainsKey(id))
				.ToHashSet();

			if (missingPoolIds.Count == 0)
			{
				return;
			}

			foreach (var pool in planApi.ResourcePools.Read(missingPoolIds))
			{
				resourcePoolsById[pool.Id] = pool;
			}
		}

		// Resolves the settings references of every job that has reached a state where its references are expected to
		// point at concrete values. Tentative jobs are resolved so the resolved values can be cached for later use, but
		// only Confirmed/Running jobs report unresolved references as errors. Must run after ValidateNodeGraph so the
		// node graph (and therefore the resources referenced by the resolver) is known to be valid.
		private void ValidateReferences(ICollection<Job> apiJobs)
		{
			if (apiJobs == null)
			{
				throw new ArgumentNullException(nameof(apiJobs));
			}

			if (apiJobs.Count == 0)
			{
				return;
			}

			foreach (var job in apiJobs.Where(x => IsValid(x) && RequiresReferenceResolution(x.State)))
			{
				var resolver = new JobReferenceResolver(planApi, job, referenceDefinitions);
				var resolution = new JobReferenceValidator(resolver, referenceDefinitions).Resolve(job);

				resolvedReferencesByJobId[job.Id] = resolution.ResolvedReferences;

				if (job.State != JobState.Confirmed && job.State != JobState.Running)
				{
					continue;
				}

				ReportUnresolvedSettings(job.Id, resolver, resolution);
			}
		}

		private static bool RequiresReferenceResolution(JobState state)
		{
			return state == JobState.Tentative || state == JobState.Confirmed || state == JobState.Running;
		}

		private static void CollectReferencedIds(ICollection<Job> apiJobs, out HashSet<Guid> resourceIds, out HashSet<Guid> resourcePoolIds)
		{
			resourceIds = new HashSet<Guid>();
			resourcePoolIds = new HashSet<Guid>();

			var allNodes = apiJobs.SelectMany(j => j.NodeGraph.Nodes);
			foreach (var node in allNodes)
			{
				CollectNodeIds(node, resourceIds, resourcePoolIds);
			}
		}

		private static void CollectNodeIds(JobNode node, HashSet<Guid> resourceIds, HashSet<Guid> resourcePoolIds)
		{
			switch (node)
			{
				case IResourceNode r:
					AddIfNotEmpty(resourceIds, r.ResourceId);
					AddIfNotEmpty(resourcePoolIds, r.ResourcePoolId);
					break;
				case IResourcePoolNode p:
					AddIfNotEmpty(resourcePoolIds, p.ResourcePoolId);
					break;
			}
		}

		private static void AddIfNotEmpty(HashSet<Guid> set, Guid id)
		{
			if (id != Guid.Empty)
			{
				set.Add(id);
			}
		}

		private ICollection<DomChangeResults> GetJobsWithChanges(ICollection<Job> apiJobs, IReadOnlyDictionary<Guid, DomJob> storedJobsById = null)
		{
			return GetItemsWithChanges<Job, DomJob>(
				apiJobs,
				j => j.OriginalInstance,
				j => j.GetInstanceWithChanges(),
				ids => storedJobsById == null
					? planApi.DomHelpers.SlcWorkflowHelper.GetJobs(ids)
					: ids.Where(storedJobsById.ContainsKey).Select(id => storedJobsById[id]),
				j => new JobNotFoundError { ErrorMessage = $"Job with ID '{j.Id}' no longer exists.", Id = j.Id },
				(j, msg) => new JobValueAlreadyChangedError { ErrorMessage = msg, Id = j.Id })
				.ToList();
		}

		private void MarkAsJobWithCoreChanges(Job job)
		{
			if (job == null)
			{
				throw new ArgumentNullException(nameof(job));
			}

			if (!new[] { JobState.Tentative, JobState.Confirmed, JobState.Running }.Contains(job.State))
			{
				return;
			}

			jobIdsWithCoreChanges.Add(job.Id);
		}

		// Links live in the (slc)relationships module and are not part of the orchestration configuration, so a job that
		// changed nothing else has nothing to push to MediaOps Live. Property settings count as a change because an
		// orchestration parameter can reference a job property through a JobPropertyReference.
		private static bool HasOnlyLinkChanges(Job job, ICollection<DomChangeResults> changeResults)
		{
			if (job.JobRelationshipsScope?.IsDirty != true || job.HasPropertySettingChanges)
			{
				return false;
			}

			// A job whose DOM instance is unchanged is not reported at all, so a missing result means nothing changed.
			var changeResult = changeResults.FirstOrDefault(x => x.Id == job.Id);
			if (changeResult != null
				&& (changeResult.ChangedFields.Count > 0
					|| changeResult.AddedSections.Count > 0
					|| changeResult.RemovedSections.Count > 0))
			{
				return false;
			}

			return IsOrchestrationUnchanged(job.OrchestrationSettings)
				&& job.NodeGraph.Nodes.All(x => IsOrchestrationUnchanged(x.OrchestrationSettings));
		}

		// A node capability or capacity can link to the job, to another node or to a job property, so any change to
		// these can change the values that must be booked on the reservation.
		private static bool HasOrchestrationChanges(Job job)
		{
			return job.HasPropertySettingChanges
				|| !IsOrchestrationUnchanged(job.OrchestrationSettings)
				|| job.NodeGraph.Nodes.Any(x => !IsOrchestrationUnchanged(x.OrchestrationSettings));
		}

		// The orchestration settings are rewritten on every save, so the DOM diff cannot say whether they really
		// changed. Their own change tracking is used instead. Configured settings that were never persisted always count
		// as changed, because HasChanges reports false for a new object. Settings that are not configured and were never
		// persisted hold nothing and are not stored, so they count as unchanged.
		private static bool IsOrchestrationUnchanged(OrchestrationSettings settings)
		{
			if (settings == null)
			{
				return false;
			}

			return settings.IsNew ? !settings.IsConfigured : !settings.HasChanges;
		}

		// The core reservation only mirrors the job's name, timings and nodes. A change is reservation-impacting when
		// one of these JobInfo fields changed or when a node section was added, removed or changed.
		private static bool HasReservationImpactingChanges(DomChangeResults changeResult)
		{
			var reservationFields = new[]
			{
				Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.JobInfo.JobName.Id,
				Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.JobInfo.JobStart.Id,
				Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.JobInfo.JobEnd.Id,
				Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.JobInfo.Preroll.Id,
				Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.JobInfo.Postroll.Id,
			};

			if (changeResult.ChangedFields.Any(x => reservationFields.Contains(x.FieldDescriptorId)))
			{
				return true;
			}

			var nodesSectionId = Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.Nodes.Id.Id;

			return changeResult.AddedSections.Any(x => x.SectionDefinitionId == nodesSectionId)
				|| changeResult.RemovedSections.Any(x => x.SectionDefinitionId == nodesSectionId)
				|| changeResult.ChangedFields.Any(x => x.SectionDefinitionId == nodesSectionId);
		}

		private static bool HasOnlyStatusChangeFailures(Net.Messages.IBulkOperationResult<DomInstanceId> domResult)
		{
			return
				domResult.UnsuccessfulIds.Count > 0 &&
				GetStatusChangeFailureIds(domResult).Count == domResult.UnsuccessfulIds.Count;
		}

		private static HashSet<Guid> GetStatusChangeFailureIds(Net.Messages.IBulkOperationResult<DomInstanceId> domResult)
		{
			return new HashSet<Guid>(domResult.UnsuccessfulIds
				.Where(id =>
					domResult.TraceDataPerItem.TryGetValue(id, out var trace) &&
					trace.ErrorData.OfType<DomInstanceError>().Any(error =>
						error.ErrorReason == DomInstanceError.Reason.StatusChangeNotAllowedForNormalUpdate))
				.Select(id => id.Id));
		}
	}
}
