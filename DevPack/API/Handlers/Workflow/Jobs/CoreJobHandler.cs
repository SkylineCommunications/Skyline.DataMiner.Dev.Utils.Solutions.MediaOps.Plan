namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;
	using System.Text.RegularExpressions;

	using Skyline.DataMiner.Net.Helper;
	using Skyline.DataMiner.Net.Jobs;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Net.SRM.Capabilities;
	using Skyline.DataMiner.Net.SRM.Capacities;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.Core;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM;

	using CoreReservation = Net.ResourceManager.Objects.ReservationInstance;
	using DomJob = Storage.DOM.SlcWorkflow.JobsInstance;
	using DomResource = Storage.DOM.SlcResource_Studio.ResourceInstance;

	internal class CoreJobHandler : DomInstanceApiObjectValidator<DomJob>
	{
		internal const string JobIdPropertyName = "Job ID";

		internal const string StartActionsFailureEventName = "OnStartActionsFailureEvent";

		// Runs the reservation's START/STOP events and, through its OnSrmStartActionsFailure entry point, the start actions
		// failure event, so a job whose reservation can't start reports the failure instead of staying Confirmed.
		internal const string ReservationActionsScriptName = "MediaOps_SRM_Scheduling Actions";

		private const string ReservationActionsScriptOptions = "NoConfirmation,NoSetCheck,Asynchronous";

		// Allows the reservation end event to fire slightly before the reservation stop time (or a small clock
		// difference between the script host and SRM) while the reservation is still reported as Ongoing.
		internal static readonly TimeSpan ReservationEndTolerance = TimeSpan.FromSeconds(1);

		private readonly MediaOpsPlanApi planApi;

		private CoreJobHandler(MediaOpsPlanApi planApi)
		{
			this.planApi = planApi ?? throw new ArgumentNullException(nameof(planApi));
		}

		public static bool TryCreateOrUpdate(MediaOpsPlanApi planApi, ICollection<DomJob> domJobs, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new CoreJobHandler(planApi);
			handler.CreateOrUpdate(domJobs);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.successfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);
			return !result.HasFailures;
		}

		public static bool TryConfirm(MediaOpsPlanApi planApi, ICollection<DomJob> domJobs, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new CoreJobHandler(planApi);
			handler.Confirm(domJobs);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.successfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);
			return !result.HasFailures;
		}

		// A reservation that already started (Ongoing or Ended) is left untouched and reported as an error, with its job
		// ID in startedJobIds. Unless refuseStartingWithinGuardTime is false, a Confirmed reservation that starts within the
		// guard time is refused as well, because SRM could start it between the read and the write; its job ID is not in
		// startedJobIds, as it has not started yet.
		public static bool TryReturnToPendingUnlessStarted(MediaOpsPlanApi planApi, ICollection<DomJob> domJobs, out DomInstanceBulkOperationResult<DomJob> result, out ISet<Guid> startedJobIds, bool refuseStartingWithinGuardTime = true)
		{
			var handler = new CoreJobHandler(planApi);
			startedJobIds = handler.ChangeStatusUnlessStarted(domJobs, Skyline.DataMiner.Net.Messages.ReservationStatus.Pending, refuseStartingWithinGuardTime);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.successfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);
			return !result.HasFailures;
		}

		// Same refusal rules as TryReturnToPendingUnlessStarted, for canceling the reservation.
		public static bool TryCancelUnlessStarted(MediaOpsPlanApi planApi, ICollection<DomJob> domJobs, out DomInstanceBulkOperationResult<DomJob> result, out ISet<Guid> startedJobIds)
		{
			var handler = new CoreJobHandler(planApi);
			startedJobIds = handler.ChangeStatusUnlessStarted(domJobs, Skyline.DataMiner.Net.Messages.ReservationStatus.Canceled, refuseStartingWithinGuardTime: true);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.successfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);
			return !result.HasFailures;
		}

		// Jobs without a core reservation are not included.
		public static IReadOnlyDictionary<Guid, Skyline.DataMiner.Net.Messages.ReservationStatus> GetReservationStatuses(MediaOpsPlanApi planApi, ICollection<DomJob> domJobs)
		{
			if (planApi == null)
			{
				throw new ArgumentNullException(nameof(planApi));
			}

			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return new Dictionary<Guid, Skyline.DataMiner.Net.Messages.ReservationStatus>();
			}

			return JobReservationMapping.GetMappings(planApi, domJobs)
				.Where(x => !x.IsNew)
				.ToDictionary(x => x.Job.ID.Id, x => x.Reservation.Status);
		}

		public static bool TryDelete(MediaOpsPlanApi planApi, ICollection<DomJob> domJobs, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new CoreJobHandler(planApi);
			handler.Delete(domJobs);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.successfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);
			return !result.HasFailures;
		}

		// The persisted reservation start is returned per job (reservationStartByJobId) rather than reusing the requested
		// startTime, because SRM may adjust the start on save (granularity, constraints, tick precision). Reflecting the
		// actual persisted start into the DOM job keeps DOM and the reservation consistent and avoids later SyncTime drift.
		public static bool TryStart(MediaOpsPlanApi planApi, ICollection<DomJob> domJobs, DateTimeOffset startTime, out DomInstanceBulkOperationResult<DomJob> result, out IReadOnlyDictionary<Guid, DateTimeOffset> reservationStartByJobId)
		{
			var handler = new CoreJobHandler(planApi);
			reservationStartByJobId = handler.Start(domJobs, startTime);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.successfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);
			return !result.HasFailures;
		}

		public static bool TryVerifyOngoing(MediaOpsPlanApi planApi, ICollection<DomJob> domJobs, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new CoreJobHandler(planApi);
			handler.VerifyOngoing(domJobs);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.successfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);
			return !result.HasFailures;
		}

		public static bool TryVerifyEnded(MediaOpsPlanApi planApi, ICollection<DomJob> domJobs, out DomInstanceBulkOperationResult<DomJob> result)
		{
			var handler = new CoreJobHandler(planApi);
			handler.VerifyEnded(domJobs);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.successfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);
			return !result.HasFailures;
		}

		// The persisted reservation end is returned per job (reservationEndByJobId) rather than reusing the requested
		// endTime, because SRM may adjust the end on save (granularity, constraints, tick precision). Reflecting the
		// actual persisted end into the DOM job keeps DOM and the reservation consistent and avoids later SyncTime drift.
		public static bool TryStop(MediaOpsPlanApi planApi, ICollection<DomJob> domJobs, DateTimeOffset endTime, out DomInstanceBulkOperationResult<DomJob> result, out IReadOnlyDictionary<Guid, DateTimeOffset> reservationEndByJobId)
		{
			var handler = new CoreJobHandler(planApi);
			reservationEndByJobId = handler.Stop(domJobs, endTime);

			result = new DomInstanceBulkOperationResult<DomJob>(handler.successfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);
			return !result.HasFailures;
		}

		private static string ComposeReservationActionScriptConfig(Guid reservationId, string action)
		{
			return $"Script:{ReservationActionsScriptName}||Reservation ID={reservationId};Action={action}|||{ReservationActionsScriptOptions}";
		}

		// Errors translated from core reservation errors are only aware of the reservation, not of the job it belongs to.
		private static void StampJobId(MediaOpsTraceData traceData, Guid jobId)
		{
			foreach (var jobError in traceData.ErrorData.OfType<Exceptions.JobError>().Where(x => x.Id == Guid.Empty))
			{
				jobError.Id = jobId;
			}
		}

		private void CreateOrUpdate(ICollection<DomJob> domJobs)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return;
			}

			// A quarantined reservation is first submitted with all of its quarantined usages released, as the update
			// (or a change made outside of the job, such as a resource of which the concurrency, capability or capacity
			// was restored) may have resolved the quarantine. When the core software refuses that, the quarantined usages
			// of the resources that are still assigned are released one by one while the others are kept in quarantine,
			// so a usage that was resolved is released even when another usage of the reservation is still invalid.
			// When none of those releases is accepted, the reservation is submitted with all of these usages kept in
			// quarantine, so an update that does not resolve the quarantine is still saved and the job keeps reporting it.
			// Every save of a quarantined job therefore costs up to k + 2 core calls (k = quarantined usages that are still
			// assigned), batched over all jobs of the request; this is accepted so a quarantine resolved outside the job is lifted.
			var outcomes = CreateOrUpdate(domJobs, (job, usage) => true);
			ReportSuccess(GetJobs(outcomes, ReservationSaveOutcome.Saved));

			var refusedReleases = GetJobs(outcomes, ReservationSaveOutcome.Refused);
			if (refusedReleases.Count == 0)
			{
				return;
			}

			var savedJobs = ReleaseQuarantinedUsagesOneByOne(refusedReleases);
			ReportSuccess(savedJobs);

			var remainingJobs = refusedReleases.Except(savedJobs).ToList();
			if (remainingJobs.Count > 0)
			{
				ReportSuccess(GetJobs(CreateOrUpdate(remainingJobs, releaseQuarantinedUsage: null), ReservationSaveOutcome.Saved));
			}
		}

		private static List<DomJob> GetJobs(IReadOnlyDictionary<DomJob, ReservationSaveOutcome> outcomes, ReservationSaveOutcome outcome)
		{
			return outcomes.Where(x => x.Value == outcome).Select(x => x.Key).ToList();
		}

		// Returns the jobs of which a reservation was saved with one of its quarantined usages released.
		private List<DomJob> ReleaseQuarantinedUsagesOneByOne(ICollection<DomJob> domJobs)
		{
			var savedJobs = new List<DomJob>();
			var triedUsagesByJobId = domJobs.ToDictionary(x => x.ID.Id, x => new List<ServiceResourceUsageDefinition>());
			var pendingJobs = domJobs.ToList();
			bool isFirstRound = true;

			while (pendingJobs.Count > 0)
			{
				var usageToReleaseByJobId = new Dictionary<Guid, ServiceResourceUsageDefinition>();
				foreach (var mapping in JobReservationMapping.GetMappings(planApi, pendingJobs))
				{
					var expectedUsages = ResourceUsageBuilder.BuildUsages(planApi, mapping.Job);
					var triedUsages = triedUsagesByJobId[mapping.Job.ID.Id];
					var keptUsages = expectedUsages
						.Where(x => mapping.Reservation.QuarantinedResources.Any(y => IsSameAssignment(y.QuarantinedResourceUsage, x)))
						.ToList();

					// Releasing the only usage that would be kept is what the first submission already attempted.
					if (isFirstRound && keptUsages.Count < 2)
					{
						continue;
					}

					var usageToRelease = keptUsages.FirstOrDefault(x => !triedUsages.Any(y => IsSameAssignment(y, x)));
					if (usageToRelease == null)
					{
						continue;
					}

					triedUsages.Add(usageToRelease);
					usageToReleaseByJobId.Add(mapping.Job.ID.Id, usageToRelease);
				}

				pendingJobs = pendingJobs.Where(x => usageToReleaseByJobId.ContainsKey(x.ID.Id)).ToList();
				if (pendingJobs.Count == 0)
				{
					break;
				}

				var outcomes = CreateOrUpdate(
					pendingJobs,
					(job, usage) => usageToReleaseByJobId.TryGetValue(job.ID.Id, out var releasedUsage) && IsSameAssignment(usage, releasedUsage));

				savedJobs.AddRange(GetJobs(outcomes, ReservationSaveOutcome.Saved).Where(x => !savedJobs.Contains(x)));
				isFirstRound = false;
			}

			return savedJobs;
		}

		// Failed jobs are reported here; saved jobs are left to the caller. A refusal of a quarantined reservation is Refused
		// instead of Failed when releaseQuarantinedUsage is provided, as the caller retries with fewer usages released.
		private Dictionary<DomJob, ReservationSaveOutcome> CreateOrUpdate(ICollection<DomJob> domJobs, Func<DomJob, Skyline.DataMiner.Net.Messages.ResourceUsageDefinition, bool> releaseQuarantinedUsage)
		{
			var jobByReservationId = new Dictionary<Guid, DomJob>();
			var releasedReservationIds = new HashSet<Guid>();

			var reservationsToCreateOrUpdate = new List<CoreReservation>();
			var newReservationIds = new HashSet<Guid>();
			foreach (var mapping in JobReservationMapping.GetMappings(planApi, domJobs))
			{
				var job = mapping.Job;
				var reservation = mapping.Reservation;

				if (mapping.IsNew)
				{
					newReservationIds.Add(reservation.ID);
				}

				if (releaseQuarantinedUsage != null && reservation.IsQuarantined)
				{
					releasedReservationIds.Add(reservation.ID);
				}

				if (!SyncJobWithReservation(job, ref reservation, releaseQuarantinedUsage))
				{
					planApi.Logger.Information(this, $"No update required for Job with ID {job.ID.Id} and Reservation with ID {reservation.ID}.");
					continue;
				}

				reservationsToCreateOrUpdate.Add(reservation);

				jobByReservationId.Add(reservation.ID, job);
			}

			var outcomes = new Dictionary<DomJob, ReservationSaveOutcome>();

			if (reservationsToCreateOrUpdate.Count == 0)
			{
				return outcomes;
			}

			planApi.CoreHelpers.ResourceManagerHelper.TryCreateOrUpdateReservationInstancesInBatches(reservationsToCreateOrUpdate, out var result, traceDataHandlerFactory: (submitted, persisted) => new ResourceManagerTraceDataHandler(planApi, submitted, persisted), newReservationIds: newReservationIds);

			foreach (var id in result.UnsuccessfulIds)
			{
				if (!jobByReservationId.TryGetValue(id, out var domJob))
				{
					planApi.Logger.Error(this, $"Failed to find DOM ID for Reservation ID {id}.");
					continue;
				}

				result.TraceDataPerItem.TryGetValue(id, out var traceData);

				if (releasedReservationIds.Contains(id))
				{
					planApi.Logger.Debug(this, $"Releasing the quarantined resource usages of Reservation with ID {id} for Job with ID {domJob.ID.Id} was refused: {traceData}");
					outcomes[domJob] = ReservationSaveOutcome.Refused;
					continue;
				}

				outcomes[domJob] = ReservationSaveOutcome.Failed;
				ReportError(domJob.ID.Id);

				if (traceData != null)
				{
					StampJobId(traceData, domJob.ID.Id);
					PassTraceData(domJob.ID.Id, traceData);
				}
			}

			foreach (var linkableObject in result.SuccessfulItems)
			{
				if (!jobByReservationId.TryGetValue(linkableObject.ID, out var domJob))
				{
					planApi.Logger.Error(this, $"Failed to find DOM ID for Reservation ID {linkableObject.ID}.");
					continue;
				}

				if (!(linkableObject is CoreReservation))
				{
					planApi.Logger.Error(this, $"Linkable object with ID {linkableObject.ID} is not of type CoreReservation.");
					continue;
				}

				outcomes[domJob] = ReservationSaveOutcome.Saved;
			}

			return outcomes;
		}

		private void Confirm(ICollection<DomJob> domJobs)
		{
			// A reservation with a start time in the past is started by SRM on confirm, and a reservation that was confirmed
			// before (for example by a confirm whose job transition failed) can already have ended. Neither may be pushed
			// back to Confirmed; the job follows them instead.
			UpdateStatus(
				domJobs,
				Skyline.DataMiner.Net.Messages.ReservationStatus.Confirmed,
				statusesToKeep: [Skyline.DataMiner.Net.Messages.ReservationStatus.Ongoing, Skyline.DataMiner.Net.Messages.ReservationStatus.Ended]);
		}

		// The status is checked and written from the same read. SRM starts a reservation on its own, so it could still
		// start between that read and the write; when requested, a Confirmed reservation that starts within the guard time
		// is therefore refused as well, which makes the check independent of how long the write takes.
		private ISet<Guid> ChangeStatusUnlessStarted(ICollection<DomJob> domJobs, Skyline.DataMiner.Net.Messages.ReservationStatus reservationStatus, bool refuseStartingWithinGuardTime)
		{
			var startedJobIds = new HashSet<Guid>();
			UpdateStatus(
				domJobs,
				reservationStatus,
				statusesToRefuse: [Skyline.DataMiner.Net.Messages.ReservationStatus.Ongoing, Skyline.DataMiner.Net.Messages.ReservationStatus.Ended],
				refusedJobIds: startedJobIds,
				refuseConfirmedStartingWithinGuardTime: refuseStartingWithinGuardTime);

			return startedJobIds;
		}

		private void Delete(ICollection<DomJob> domJobs)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return;
			}

			var domJobsByReservationId = new Dictionary<Guid, DomJob>();
			var toDelete = new List<CoreReservation>();

			foreach (var mapping in JobReservationMapping.GetMappings(planApi, domJobs))
			{
				if (mapping.IsNew)
				{
					ReportSuccess(mapping.Job);
					continue;
				}

				toDelete.Add(mapping.Reservation);
				domJobsByReservationId[mapping.Reservation.ID] = mapping.Job;
			}

			planApi.CoreHelpers.ResourceManagerHelper.TryDeleteReservationInstancesInBatches(toDelete, out var result);

			foreach (var id in result.UnsuccessfulIds)
			{
				if (!domJobsByReservationId.TryGetValue(id, out var domJob))
				{
					planApi.Logger.Error(this, $"Failed to find DOM ID for Reservation ID {id}.");
					continue;
				}

				ReportError(domJob.ID.Id);

				if (result.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(domJob.ID.Id, traceData);
				}
			}

			foreach (var id in result.SuccessfulIds)
			{
				if (!domJobsByReservationId.TryGetValue(id, out var domJob))
				{
					planApi.Logger.Error(this, $"Failed to find DOM ID for Reservation ID {id}.");
					continue;
				}

				ReportSuccess(domJob);
			}
		}

		private IReadOnlyDictionary<Guid, DateTimeOffset> Start(ICollection<DomJob> domJobs, DateTimeOffset startTime)
		{
			// Move the reservation start to the requested start time (the current time). Persisting this fires the
			// reservation start event, which drives the Confirmed-to-Running transition.
			return MoveReservations(
				domJobs,
				reservation => MoveReservationStart(reservation, startTime),
				reservation => reservation.TimeRange.Start,
				"No core reservation was found for the job, so it cannot be started.");
		}

		private IReadOnlyDictionary<Guid, DateTimeOffset> Stop(ICollection<DomJob> domJobs, DateTimeOffset endTime)
		{
			// Move the reservation end to the requested end time so the reservation stops early.
			return MoveReservations(
				domJobs,
				reservation => MoveReservationEnd(reservation, endTime),
				reservation => reservation.TimeRange.Stop,
				"No core reservation was found for the job, so it cannot be stopped.");
		}

		// Moves the reservation boundary of every provided job with moveReservation, persists the reservations in batches
		// and returns the actual persisted boundary (selected with getPersistedTime) per job. SRM may adjust the boundary
		// on save, so the persisted value is reported rather than the requested one.
		private IReadOnlyDictionary<Guid, DateTimeOffset> MoveReservations(
			ICollection<DomJob> domJobs,
			Func<CoreReservation, CoreReservation> moveReservation,
			Func<CoreReservation, DateTimeOffset> getPersistedTime,
			string reservationNotFoundMessage)
		{
			var reservationTimeByJobId = new Dictionary<Guid, DateTimeOffset>();

			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return reservationTimeByJobId;
			}

			var toUpdate = CollectReservationUpdates(domJobs, moveReservation, reservationNotFoundMessage, out var domJobsByReservationId);
			if (toUpdate.Count == 0)
			{
				return reservationTimeByJobId;
			}

			planApi.CoreHelpers.ResourceManagerHelper.TryCreateOrUpdateReservationInstancesInBatches(
				toUpdate,
				out var result,
				traceDataHandlerFactory: (submitted, persisted) => new ResourceManagerTraceDataHandler(planApi, submitted, persisted));

			ReportReservationFailures(result, domJobsByReservationId);
			ReportReservationSuccesses(result, domJobsByReservationId, getPersistedTime, reservationTimeByJobId);

			return reservationTimeByJobId;
		}

		private List<CoreReservation> CollectReservationUpdates(
			ICollection<DomJob> domJobs,
			Func<CoreReservation, CoreReservation> moveReservation,
			string reservationNotFoundMessage,
			out Dictionary<Guid, DomJob> domJobsByReservationId)
		{
			domJobsByReservationId = new Dictionary<Guid, DomJob>();
			var toUpdate = new List<CoreReservation>();

			foreach (var mapping in JobReservationMapping.GetMappings(planApi, domJobs))
			{
				// A Confirmed or Running job always has a reservation; a missing one is unexpected.
				if (mapping.IsNew)
				{
					ReportError(mapping.Job.ID.Id, new JobReservationNotFoundError
					{
						ErrorMessage = reservationNotFoundMessage,
						Id = mapping.Job.ID.Id,
					});
					continue;
				}

				var reservation = moveReservation(mapping.Reservation);

				// A manual start makes SRM run the start actions right away, so a reservation that was saved before the
				// start actions failure event existed gets it here as well.
				SyncStartActionsFailureEvent(reservation);

				toUpdate.Add(reservation);
				domJobsByReservationId[reservation.ID] = mapping.Job;
			}

			return toUpdate;
		}

		private void ReportReservationFailures(ReservationInstanceBulkOperationResult result, IReadOnlyDictionary<Guid, DomJob> domJobsByReservationId)
		{
			foreach (var id in result.UnsuccessfulIds)
			{
				if (!domJobsByReservationId.TryGetValue(id, out var domJob))
				{
					planApi.Logger.Error(this, $"Failed to find DOM ID for Reservation ID {id}.");
					continue;
				}

				ReportError(domJob.ID.Id);

				if (result.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					StampJobId(traceData, domJob.ID.Id);
					PassTraceData(domJob.ID.Id, traceData);
				}
			}
		}

		private void ReportReservationSuccesses(
			ReservationInstanceBulkOperationResult result,
			IReadOnlyDictionary<Guid, DomJob> domJobsByReservationId,
			Func<CoreReservation, DateTimeOffset> getPersistedTime,
			Dictionary<Guid, DateTimeOffset> reservationTimeByJobId)
		{
			foreach (var linkableObject in result.SuccessfulItems)
			{
				if (!domJobsByReservationId.TryGetValue(linkableObject.ID, out var domJob))
				{
					planApi.Logger.Error(this, $"Failed to find DOM ID for Reservation ID {linkableObject.ID}.");
					continue;
				}

				var reservation = linkableObject as CoreReservation;
				if (reservation == null)
				{
					planApi.Logger.Error(this, $"Linkable object with ID {linkableObject.ID} is not of type CoreReservation.");
					continue;
				}

				// Report the actual persisted reservation boundary so the caller can reflect it into the DOM job.
				reservationTimeByJobId[domJob.ID.Id] = getPersistedTime(reservation);
				ReportSuccess(domJob);
			}
		}

		private void VerifyOngoing(ICollection<DomJob> domJobs)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return;
			}

			foreach (var mapping in JobReservationMapping.GetMappings(planApi, domJobs))
			{
				// A Confirmed job always has a reservation; a missing one is unexpected and cannot be transitioned.
				if (mapping.IsNew)
				{
					ReportError(mapping.Job.ID.Id, new JobReservationNotFoundError
					{
						ErrorMessage = "No core reservation was found for the job, so it cannot be transitioned to running.",
						Id = mapping.Job.ID.Id,
					});
					continue;
				}

				// The Confirmed-to-Running transition may only happen once the reservation has actually started, which
				// SRM reflects as the Ongoing status.
				if (mapping.Reservation.Status != Skyline.DataMiner.Net.Messages.ReservationStatus.Ongoing)
				{
					ReportError(mapping.Job.ID.Id, new JobReservationNotRunningError
					{
						ErrorMessage = "The core reservation is not running, so the job cannot be transitioned to running.",
						Id = mapping.Job.ID.Id,
					});
					continue;
				}

				ReportSuccess(mapping.Job);
			}
		}

		private void VerifyEnded(ICollection<DomJob> domJobs)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return;
			}

			var mappings = JobReservationMapping.GetMappings(planApi, domJobs).ToList();

			// Read after the reservations, so a reservation that reached its stop time before it was read is accepted.
			var now = DateTime.UtcNow;

			foreach (var mapping in mappings)
			{
				// A Running job always has a reservation; a missing one is unexpected and cannot be transitioned.
				if (mapping.IsNew)
				{
					ReportError(mapping.Job.ID.Id, new JobReservationNotFoundError
					{
						ErrorMessage = "No core reservation was found for the job, so it cannot be transitioned to completed.",
						Id = mapping.Job.ID.Id,
					});
					continue;
				}

				// The Running-to-Completed transition may only happen once the reservation has actually finished. SRM
				// runs the reservation end event script (which triggers this transition) before it sets the reservation
				// to Ended, so an Ongoing reservation whose stop time has been reached counts as ended as well.
				var status = mapping.Reservation.Status;
				var hasReachedStop = status == Skyline.DataMiner.Net.Messages.ReservationStatus.Ongoing
					&& mapping.Reservation.TimeRange.Stop <= now + ReservationEndTolerance;

				if (hasReachedStop)
				{
					planApi.Logger.Information(this, $"The core reservation {mapping.Reservation.ID} of job {mapping.Job.ID.Id} is still Ongoing, but its stop time {mapping.Reservation.TimeRange.Stop:O} has been reached, so it is considered ended.");
				}

				if (status != Skyline.DataMiner.Net.Messages.ReservationStatus.Ended && !hasReachedStop)
				{
					ReportError(mapping.Job.ID.Id, new JobReservationNotEndedError
					{
						ErrorMessage = "The core reservation has not ended, so the job cannot be transitioned to completed.",
						Id = mapping.Job.ID.Id,
					});
					continue;
				}

				ReportSuccess(mapping.Job);
			}
		}

		private static CoreReservation MoveReservationStart(CoreReservation reservation, DateTimeOffset startTime)
		{
			var timeRange = new Skyline.DataMiner.Net.Time.TimeRangeUtc(startTime.UtcDateTime, reservation.TimeRange.Stop);

			return ApplyTimeRange(reservation, timeRange);
		}

		private static CoreReservation MoveReservationEnd(CoreReservation reservation, DateTimeOffset endTime)
		{
			var timeRange = new Skyline.DataMiner.Net.Time.TimeRangeUtc(reservation.TimeRange.Start, endTime.UtcDateTime);

			return ApplyTimeRange(reservation, timeRange);
		}

		// Re-creates the reservation with the new time range and re-anchors the Start/End scheduling events to the new
		// boundaries so they keep firing at the reservation edges; any other events keep their original time.
		private static CoreReservation ApplyTimeRange(CoreReservation reservation, Skyline.DataMiner.Net.Time.TimeRangeUtc timeRange)
		{
			var existingEvents = reservation.Events;
			foreach (var existingEvent in existingEvents)
			{
				reservation.RemoveEvent(existingEvent.Key, existingEvent.Value);
			}

			reservation = reservation.NewTimeRange(timeRange);

			foreach (var existingEvent in existingEvents)
			{
				DateTime time;

				switch (existingEvent.Value.Name)
				{
					case JobEvent.Start:
						time = timeRange.Start;
						break;

					case JobEvent.End:
						time = timeRange.Stop;
						break;

					default:
						time = existingEvent.Key;
						break;
				}

				reservation.AddEvent(time, existingEvent.Value);
			}

			return reservation;
		}

		private void UpdateStatus(
			ICollection<DomJob> domJobs,
			Skyline.DataMiner.Net.Messages.ReservationStatus reservationStatus,
			ICollection<Skyline.DataMiner.Net.Messages.ReservationStatus> statusesToKeep = null,
			ICollection<Skyline.DataMiner.Net.Messages.ReservationStatus> statusesToRefuse = null,
			ISet<Guid> refusedJobIds = null,
			bool refuseConfirmedStartingWithinGuardTime = false)
		{
			if (domJobs == null)
			{
				throw new ArgumentNullException(nameof(domJobs));
			}

			if (domJobs.Count == 0)
			{
				return;
			}

			statusesToKeep = statusesToKeep ?? Array.Empty<Skyline.DataMiner.Net.Messages.ReservationStatus>();
			statusesToRefuse = statusesToRefuse ?? Array.Empty<Skyline.DataMiner.Net.Messages.ReservationStatus>();

			var domJobsByReservationId = new Dictionary<Guid, DomJob>();
			var toUpdate = new List<CoreReservation>();

			var mappings = JobReservationMapping.GetMappings(planApi, domJobs).ToList();

			// Taken right after the read (not when the handler was created), so time spent waiting for the job lock
			// doesn't shrink the guard.
			var guardLimit = DateTime.UtcNow + JobNodeTimingResolver.GuardTime;

			foreach (var mapping in mappings)
			{
				if (mapping.IsNew)
				{
					ReportError(mapping.Job.ID.Id);
					continue;
				}

				if (statusesToRefuse.Contains(mapping.Reservation.Status))
				{
					ReportError(mapping.Job.ID.Id, new JobInvalidStateError
					{
						ErrorMessage = $"The core reservation is {mapping.Reservation.Status}, so its status cannot be changed to {reservationStatus}.",
						Id = mapping.Job.ID.Id,
					});
					refusedJobIds?.Add(mapping.Job.ID.Id);
					continue;
				}

				if (refuseConfirmedStartingWithinGuardTime
					&& mapping.Reservation.Status == Skyline.DataMiner.Net.Messages.ReservationStatus.Confirmed
					&& mapping.Reservation.TimeRange.Start < guardLimit)
				{
					ReportError(mapping.Job.ID.Id, new JobInvalidStateError
					{
						ErrorMessage = $"The core reservation starts within {JobNodeTimingResolver.GuardTime.TotalSeconds:0} seconds, so its status can no longer be changed to {reservationStatus}.",
						Id = mapping.Job.ID.Id,
					});
					continue;
				}

				if (mapping.Reservation.Status == reservationStatus || statusesToKeep.Contains(mapping.Reservation.Status))
				{
					// A reservation that is already Confirmed (for example by an earlier confirm whose job transition failed)
					// still gets the start actions failure event when it was saved before that event existed.
					if (reservationStatus == Skyline.DataMiner.Net.Messages.ReservationStatus.Confirmed
						&& mapping.Reservation.Status == Skyline.DataMiner.Net.Messages.ReservationStatus.Confirmed
						&& SyncStartActionsFailureEvent(mapping.Reservation))
					{
						toUpdate.Add(mapping.Reservation);
						domJobsByReservationId[mapping.Reservation.ID] = mapping.Job;
						continue;
					}

					ReportSuccess(mapping.Job);
					continue;
				}

				mapping.Reservation.Status = reservationStatus;

				// A reservation that was saved before the start actions failure event existed only gets it on a save that
				// changes the reservation, so it is also added when the reservation is confirmed, right before it starts.
				if (reservationStatus == Skyline.DataMiner.Net.Messages.ReservationStatus.Confirmed)
				{
					SyncStartActionsFailureEvent(mapping.Reservation);
				}

				toUpdate.Add(mapping.Reservation);
				domJobsByReservationId[mapping.Reservation.ID] = mapping.Job;
			}

			planApi.CoreHelpers.ResourceManagerHelper.TryCreateOrUpdateReservationInstancesInBatches(toUpdate, out var result);

			foreach (var id in result.UnsuccessfulIds)
			{
				if (!domJobsByReservationId.TryGetValue(id, out var domJob))
				{
					planApi.Logger.Error(this, $"Failed to find DOM ID for Reservation ID {id}.");
					continue;
				}

				ReportError(domJob.ID.Id);

				if (result.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(domJob.ID.Id, traceData);
				}
			}

			foreach (var id in result.SuccessfulIds)
			{
				if (!domJobsByReservationId.TryGetValue(id, out var domJob))
				{
					planApi.Logger.Error(this, $"Failed to find DOM ID for Reservation ID {id}.");
					continue;
				}

				ReportSuccess(domJob);
			}
		}

		private bool SyncJobWithReservation(DomJob job, ref CoreReservation reservation, Func<DomJob, Skyline.DataMiner.Net.Messages.ResourceUsageDefinition, bool> releaseQuarantinedUsage)
		{
			bool updateRequired = false;

			updateRequired |= SyncName(job, reservation);
			updateRequired |= SyncStatus(job, reservation);
			updateRequired |= SyncQuarantineHandlingScript(reservation);
			updateRequired |= SyncProperties(job, reservation);
			updateRequired |= SyncTime(job, ref reservation);
			updateRequired |= SyncEvents(reservation);
			updateRequired |= SyncStartActionsFailureEvent(reservation);
			updateRequired |= SyncResources(job, reservation, releaseQuarantinedUsage);

			return updateRequired;
		}

		private bool SyncName(DomJob job, CoreReservation reservation)
		{
			var reservationName = ReservationNameComposer.Compose(planApi, job);
			if (String.Equals(reservation.Name, reservationName))
			{
				return false;
			}

			reservation.Name = reservationName;
			return true;
		}

		// Only the statuses of jobs that have not started yet are mirrored onto the reservation. Once a job is running
		// (or beyond), the reservation status is driven by SRM (Ongoing, Ended, ...) and must not be overwritten by an
		// edit of the job, as that would push a running reservation back to Pending and prevent it from ever ending.
		private static bool TryGetExpectedReservationStatus(DomJob job, out Skyline.DataMiner.Net.Messages.ReservationStatus expected)
		{
			switch (job.Status)
			{
				case Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Draft:
				case Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Tentative:
					expected = Skyline.DataMiner.Net.Messages.ReservationStatus.Pending;
					return true;

				case Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum.Confirmed:
					expected = Skyline.DataMiner.Net.Messages.ReservationStatus.Confirmed;
					return true;

				default:
					expected = default(Skyline.DataMiner.Net.Messages.ReservationStatus);
					return false;
			}
		}

		private bool SyncStatus(DomJob job, CoreReservation reservation)
		{
			if (!TryGetExpectedReservationStatus(job, out var expected))
			{
				return false;
			}

			if (reservation.Status.Equals(expected))
			{
				return false;
			}

			reservation.Status = expected;
			return true;
		}

		private bool SyncQuarantineHandlingScript(CoreReservation reservation)
		{
			var expected = "MediaOps_SRM_QuarantineHandling";

			if (string.Equals(reservation.QuarantineHandlingScriptName, expected, StringComparison.Ordinal))
			{
				return false;
			}

			reservation.QuarantineHandlingScriptName = expected;
			return true;
		}

		private static bool SyncStartActionsFailureEvent(CoreReservation reservation)
		{
			// Script:<name>|<dummies>|<parameters>|<memory>|<info>|<options>; the entry point gets its input from SRM, so
			// only the options are set.
			var expectedScript = $"Script:{ReservationActionsScriptName}|||||{ReservationActionsScriptOptions}";
			var current = reservation.OnStartActionsFailureEvent;

			if (current != null
				&& string.Equals(current.Name, StartActionsFailureEventName, StringComparison.Ordinal)
				&& string.Equals(current.Script, expectedScript, StringComparison.Ordinal))
			{
				return false;
			}

			reservation.OnStartActionsFailureEvent = new Skyline.DataMiner.Net.Messages.ReservationEvent(StartActionsFailureEventName, expectedScript);
			return true;
		}

		private bool SyncProperties(DomJob job, CoreReservation reservation)
		{
			bool updateRequired = false;

			updateRequired |= SyncProperty(reservation, JobIdPropertyName, Convert.ToString(job.ID.Id));

			return updateRequired;
		}

		private bool SyncProperty(CoreReservation reservation, string propertyName, string expectedValue)
		{
			if (!reservation.Properties.Dictionary.TryGetValue(propertyName, out var existingValue))
			{
				reservation.Properties.Add(new KeyValuePair<string, object>(propertyName, expectedValue));
				return true;
			}

			var existingPropertyValue = Convert.ToString(existingValue);
			if (existingPropertyValue.Equals(expectedValue))
			{
				return false;
			}

			reservation.Properties.AddOrUpdate(propertyName, expectedValue);
			return true;
		}

		private bool SyncTime(DomJob job, ref CoreReservation reservation)
		{
			var timeRange = new Skyline.DataMiner.Net.Time.TimeRangeUtc(job.JobInfo.Preroll.Value, job.JobInfo.Postroll.Value);
			if (reservation.TimeRange.Equals(timeRange))
			{
				return false;
			}

			reservation = ApplyTimeRange(reservation, timeRange);

			return true;
		}

		private bool SyncEvents(CoreReservation reservation)
		{
			bool updateRequired = false;

			var eventNames = reservation.Events.Select(x => x.Value.Name).ToHashSet();
			if (!eventNames.Contains(JobEvent.Start))
			{
				reservation.AddEvent(reservation.TimeRange.Start, new Skyline.DataMiner.Net.Messages.ReservationEvent(JobEvent.Start, ComposeReservationActionScriptConfig(reservation.ID, JobEvent.Start)));
				updateRequired = true;
			}

			if (!eventNames.Contains(JobEvent.End))
			{
				reservation.AddEvent(reservation.TimeRange.Stop, new Skyline.DataMiner.Net.Messages.ReservationEvent(JobEvent.End, ComposeReservationActionScriptConfig(reservation.ID, JobEvent.End)));
				updateRequired = true;
			}

			return updateRequired;
		}

		private bool SyncResources(DomJob job, CoreReservation reservation, Func<DomJob, Skyline.DataMiner.Net.Messages.ResourceUsageDefinition, bool> releaseQuarantinedUsage)
		{
			var expectedUsages = ResourceUsageBuilder.BuildUsages(planApi, job);

			if (reservation.ResourcesInReservationInstance.ScrambledEquals(expectedUsages))
			{
				return false;
			}

			reservation.ResourcesInReservationInstance.Clear();
			if (!reservation.IsQuarantined)
			{
				reservation.ResourcesInReservationInstance.AddRange(expectedUsages);
				return true;
			}

			// A quarantined usage stays in quarantine as long as the same resource is still assigned to the same node, even
			// when its requirements changed, unless it is selected to be released; a usage of a resource that is no longer
			// expected (for example a swapped or removed resource) is always released.
			reservation.QuarantinedResources.RemoveAll(x =>
				!expectedUsages.Any(y => IsSameAssignment(x.QuarantinedResourceUsage, y))
				|| (releaseQuarantinedUsage != null && releaseQuarantinedUsage(job, x.QuarantinedResourceUsage)));

			reservation.ResourcesInReservationInstance.AddRange(expectedUsages.Where(x =>
				!reservation.QuarantinedResources.Any(y => IsSameAssignment(y.QuarantinedResourceUsage, x))));

			if (reservation.QuarantinedResources.Count == 0)
			{
				reservation.IsQuarantined = false;

				// The reservation status is only restored for jobs that have not started yet; for a running (or later)
				// job the status is managed by SRM and must be left untouched.
				if (TryGetExpectedReservationStatus(job, out var expectedStatus))
				{
					reservation.Status = expectedStatus;
				}
			}

			return true;
		}

		private static bool IsSameAssignment(Skyline.DataMiner.Net.Messages.ResourceUsageDefinition quarantinedUsage, ServiceResourceUsageDefinition expectedUsage)
		{
			return quarantinedUsage is ServiceResourceUsageDefinition serviceUsage
				&& serviceUsage.GUID == expectedUsage.GUID
				&& serviceUsage.ServiceDefinitionNodeID == expectedUsage.ServiceDefinitionNodeID;
		}

		private enum ReservationSaveOutcome
		{
			Saved,
			Refused,
			Failed,
		}

		private static class ReservationNameComposer
		{
			private const string ReplaceCharacter = "-";

			private static readonly char[] ForbiddenCharacters = new[] { '/', '\\', ':', ';', '*', '?', '"', '<', '>', '|', '°' };

			public static string Compose(MediaOpsPlanApi planApi, DomJob job)
			{
				if (planApi == null)
				{
					throw new ArgumentNullException(nameof(planApi));
				}

				if (job == null)
				{
					throw new ArgumentNullException(nameof(job));
				}

				var reservationName = $"{job.JobInfo.JobName} [{job.JobInfo.JobID}]";
				reservationName = CleanName(reservationName);

				return reservationName;
			}

			private static string CleanName(string name)
			{
				// Removes leading '.' or 'space' characters using regex
				name = Regex.Replace(name, @"^[.\s]+", string.Empty);

				// Replace forbidden characters with '-'
				string forbiddenPattern = $"[{Regex.Escape(new string(ForbiddenCharacters))}]";
				name = Regex.Replace(name, forbiddenPattern, ReplaceCharacter);

				// Ensures that '%' does not exist more than once
				int firstPercentIndex = name.IndexOf('%');
				if (firstPercentIndex != -1)
				{
					// Replace all subsequent '%' characters with '-'
					name = name.Substring(0, firstPercentIndex + 1) +
							  name.Substring(firstPercentIndex + 1).Replace("%", ReplaceCharacter);
				}

				return name;
			}
		}

		private sealed class ResourceUsageBuilder
		{
			public static IReadOnlyCollection<ServiceResourceUsageDefinition> BuildUsages(MediaOpsPlanApi planApi, DomJob job)
			{
				var resourceNodes = job.Nodes.Where(x => x.NodeType == Storage.DOM.SlcWorkflow.SlcWorkflowIds.Enums.Nodetype.Resource && x.NodeEndTime > DateTimeOffset.UtcNow).ToList();
				if (resourceNodes.Count == 0)
				{
					return new List<ServiceResourceUsageDefinition>();
				}

				var domResourceIds = resourceNodes.Select(x => x.ReferenceId).Distinct().ToList();
				var cachedDomResourcesById = job.DomInstanceCache.GetFromCache<DomResource>().ToDictionary(x => x.ID.Id);

				var missingResourceIds = domResourceIds.Where(x => !cachedDomResourcesById.ContainsKey(x));
				var domResources = planApi.Resources.Read(missingResourceIds).Select(x => x.OriginalInstance).ToList();
				domResources.AddRange(cachedDomResourcesById.Values);

				var domResourcesById = domResources.ToDictionary(x => x.ID.Id);

				// All node orchestration settings are parsed earlier in the pipeline and cached on the DOM job by
				// DomJobHandler (in UpdateOrchestrationSettingsCache) immediately before this handler runs, and every
				// node section references its orchestration setting by ID. The settings of every resource node are
				// therefore available here without re-parsing the configuration or reading the profile parameters again.
				var orchestrationSettingsCache = job.OrchestrationSettingsCache;

				// The resolved references were cached earlier in the pipeline, so referenced values can be applied here.
				var resolvedReferences = job.ResolvedReferenceCache;

				// Time-dependent capabilities also require a usage on their linked parameter, so the links of all capabilities
				// used by the resource nodes are resolved once up front.
				var usageBuilder = TimeDependentCapabilityUsageBuilder.Create(planApi, GetCapabilityIds(resourceNodes, orchestrationSettingsCache));

				var result = new List<ServiceResourceUsageDefinition>();
				foreach (var node in resourceNodes)
				{
					if (!domResourcesById.TryGetValue(node.ReferenceId, out var domResource))
					{
						// This situation should not happen as the validation in DomJobHandler should have prevented it, but in case it does, we log an error and skip this resource.
						planApi.Logger.Error($"Failed to find DOM Resource with ID {node.ReferenceId} for Job with ID {job.ID.Id}. This resource will be skipped.");
						continue;
					}

					var resourceUsage = new ServiceResourceUsageDefinition
					{
						GUID = domResource.ResourceInternalProperties.Resource_Id.GetValueOrDefault(),
						ServiceDefinitionNodeID = (int)node.CoreReservationNodeID.GetValueOrDefault(),
					};

					if (node.NodeConfiguration.HasValue
						&& node.NodeConfiguration.Value != Guid.Empty
						&& orchestrationSettingsCache.TryGetValue(node.NodeConfiguration.Value, out var orchestrationSettings))
					{
						resourceUsage.RequiredCapabilities = BuildCapabilities(orchestrationSettings.Capabilities, resolvedReferences, node.NodeID, usageBuilder).ToList();
						resourceUsage.RequiredCapacities = BuildCapacities(orchestrationSettings.Capacities, resolvedReferences, node.NodeID).ToList();
					}

					result.Add(resourceUsage);
				}

				return result;
			}

			private static IEnumerable<Guid> GetCapabilityIds(IEnumerable<Storage.DOM.SlcWorkflow.NodesSection> resourceNodes, OrchestrationSettingsCache orchestrationSettingsCache)
			{
				foreach (var node in resourceNodes)
				{
					if (node.NodeConfiguration.HasValue
						&& node.NodeConfiguration.Value != Guid.Empty
						&& orchestrationSettingsCache.TryGetValue(node.NodeConfiguration.Value, out var orchestrationSettings))
					{
						foreach (var capability in orchestrationSettings.Capabilities)
						{
							yield return capability.Id;
						}
					}
				}
			}

			private static IEnumerable<ResourceCapabilityUsage> BuildCapabilities(IReadOnlyCollection<CapabilitySetting> capabilities, ResolvedReferenceCache resolvedReferences, string owningNodeId, TimeDependentCapabilityUsageBuilder usageBuilder)
			{
				foreach (var capability in capabilities)
				{
					// Capabilities are discrete in this model, so the value is always applied as the required discrete value.
					if (!TryGetCapabilityValue(capability, resolvedReferences, owningNodeId, out var value))
					{
						continue;
					}

					foreach (var usage in usageBuilder.CreateUsages(capability.Id, value))
					{
						yield return usage;
					}
				}
			}

			private static IEnumerable<MultiResourceCapacityUsage> BuildCapacities(IReadOnlyCollection<CapacitySetting> capacities, ResolvedReferenceCache resolvedReferences, string owningNodeId)
			{
				foreach (var capacity in capacities)
				{
					switch (capacity)
					{
						case NumberCapacitySetting numberCapacity:
							if (TryGetCapacityQuantity(numberCapacity, resolvedReferences, owningNodeId, out var quantity))
							{
								yield return new MultiResourceCapacityUsage
								{
									CapacityProfileID = numberCapacity.Id,
									DecimalQuantity = quantity,
								};
							}

							break;

						case RangeCapacitySetting rangeCapacity:
							// References are not yet supported for range capacities, so only literal min/max values are applied.
							if (rangeCapacity.HasValue)
							{
								yield return new MultiResourceCapacityUsage
								{
									CapacityProfileID = rangeCapacity.Id,
									RangeStart = rangeCapacity.MinValue.Value,
									DecimalQuantity = rangeCapacity.MaxValue.Value - rangeCapacity.MinValue.Value,
								};
							}

							break;
					}
				}
			}

			private static bool TryGetCapabilityValue(CapabilitySetting capability, ResolvedReferenceCache resolvedReferences, string owningNodeId, out string value)
			{
				if (capability.HasValue)
				{
					value = capability.Value;
					return true;
				}

				// A capability option has no separate display name, so the display value of the referenced value is
				// the option to require.
				if (TryGetResolvedValue(capability, resolvedReferences, owningNodeId, out var resolvedValue))
				{
					value = resolvedValue.DisplayValue;
					return !String.IsNullOrEmpty(value);
				}

				value = null;
				return false;
			}

			private static bool TryGetCapacityQuantity(NumberCapacitySetting capacity, ResolvedReferenceCache resolvedReferences, string owningNodeId, out decimal quantity)
			{
				if (capacity.Value.HasValue)
				{
					quantity = capacity.Value.Value;
					return true;
				}

				if (TryGetResolvedValue(capacity, resolvedReferences, owningNodeId, out var resolvedValue) && ResolvedValueConverter.TryGetNumber(resolvedValue, out quantity))
				{
					return true;
				}

				quantity = default;
				return false;
			}

			private static bool TryGetResolvedValue(Setting setting, ResolvedReferenceCache resolvedReferences, string owningNodeId, out ResolvedValue resolvedValue)
			{
				resolvedValue = null;

				if (!setting.HasReference || resolvedReferences == null)
				{
					return false;
				}

				return resolvedReferences.TryGetValue(owningNodeId, setting.Reference, out resolvedValue) && resolvedValue.IsResolved;
			}
		}

		private sealed class JobReservationMapping
		{
			private JobReservationMapping(DomJob domJob)
				: this(domJob, BuildCoreReservation())
			{
				IsNew = true;
			}

			private JobReservationMapping(DomJob domJob, CoreReservation coreReservation)
			{
				Job = domJob ?? throw new ArgumentNullException(nameof(domJob));
				Reservation = coreReservation ?? throw new ArgumentNullException(nameof(coreReservation));
			}

			public DomJob Job { get; }

			public CoreReservation Reservation { get; }

			/// <summary>
			/// Indicates whether this mapping represents a new reservation that needs to be created, or an existing reservation that may need to be updated.
			/// </summary>
			public bool IsNew { get; }

			public static IEnumerable<JobReservationMapping> GetMappings(MediaOpsPlanApi planApi, ICollection<DomJob> domJobs)
			{
				if (planApi == null)
				{
					throw new ArgumentNullException(nameof(planApi));
				}

				if (domJobs == null)
				{
					throw new ArgumentNullException(nameof(domJobs));
				}

				if (domJobs.Count == 0)
				{
					return [];
				}

				return GetMappingsIterator(planApi, domJobs);
			}

			private static IEnumerable<JobReservationMapping> GetMappingsIterator(MediaOpsPlanApi planApi, ICollection<DomJob> domJobs)
			{
				var reservationsByJobId = JobReservationLookup.GetReservationsByJobId(planApi, domJobs.Select(x => x.ID.Id));

				foreach (var domJob in domJobs)
				{
					if (!reservationsByJobId.TryGetValue(domJob.ID.Id, out var coreReservations))
					{
						yield return new JobReservationMapping(domJob);
						continue;
					}

					var mapping = new JobReservationMapping(domJob, coreReservations.First());
					if (coreReservations.Count > 1)
					{
						planApi.Logger.Error(mapping, $"Multiple reservations found for Job with ID {domJob.ID.Id}. This should not happen. Job Name: {domJob.Name}. Number of reservations found: {coreReservations.Count}. First reservation will be used.");
					}

					yield return mapping;
				}
			}

			private static CoreReservation BuildCoreReservation()
			{
				return new CoreReservation
				{
					ID = Guid.NewGuid(),
				};
			}
		}
	}
}
