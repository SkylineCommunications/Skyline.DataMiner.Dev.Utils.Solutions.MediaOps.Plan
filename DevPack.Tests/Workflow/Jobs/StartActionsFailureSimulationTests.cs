namespace RT_MediaOps.Plan.Workflow.Jobs
{
	using System;
	using System.Linq;

	using Microsoft.VisualStudio.TestTools.UnitTesting;

	using RT_MediaOps.Plan.Extensions;
	using RT_MediaOps.Plan.Simulation;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.ManagerStore;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.ResourceManager;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;
	using Skyline.DataMiner.Utils.DOM.Extensions;

	using PlanResource = Skyline.DataMiner.Solutions.MediaOps.Plan.API.Resource;
	using ResourcePool = Skyline.DataMiner.Solutions.MediaOps.Plan.API.ResourcePool;

	/// <summary>
	/// Simulation-backed tests for the start actions failure of a job's reservation: the reservation must point SRM to the
	/// failure script, and a reported failure must stay on the job until its resources are available again or the job runs.
	/// </summary>
	[TestClass]
	public sealed class StartActionsFailureSimulationTests
	{
		private const string ProtocolName = "Start Failure Protocol";
		private const string LegacyFailureScript = "Script:MediaOps_SRM_Scheduling Actions|||||NoConfirmation,NoSetCheck,Asynchronous";

		[TestMethod]
		public void SaveAsTentative_Reservation_HasStartActionsFailureEvent()
		{
			var setup = new TestSetup();
			var job = setup.Api.Jobs.SaveAsTentative(setup.CreateJob(setup.CreateElementResource("Encoder")));

			AssertFailureEvent(setup.GetReservation(job.Id));
		}

		[TestMethod]
		public void Confirm_ReservationSavedWithoutEvent_AddsEvent()
		{
			var setup = new TestSetup();
			var job = setup.Api.Jobs.SaveAsTentative(setup.CreateJob(setup.CreateElementResource("Encoder")));

			// Mirrors a reservation that was saved by a version that did not set the event yet.
			var reservation = setup.GetReservation(job.Id);
			reservation.OnStartActionsFailureEvent = null;
			setup.ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);
			Assert.IsNull(setup.GetReservation(job.Id).OnStartActionsFailureEvent);

			setup.Api.Jobs.Confirm(job);

			AssertFailureEvent(setup.GetReservation(job.Id));
		}

		[TestMethod]
		public void Update_JobMoved_KeepsStartActionsFailureEvent()
		{
			var setup = new TestSetup();
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(setup.CreateElementResource("Encoder"))));

			job.PreRollStart = job.PreRollStart.AddMinutes(30);
			job.Start = job.Start.AddMinutes(30);
			job.End = job.End.AddMinutes(30);
			job.PostRollEnd = job.PostRollEnd.AddMinutes(30);
			job = setup.Api.Jobs.Update(job);

			var reservation = setup.GetReservation(job.Id);
			Assert.AreEqual(job.PreRollStart.UtcDateTime, reservation.Start, "Expected the reservation to be moved.");
			AssertFailureEvent(reservation);
		}

		[TestMethod]
		public void Start_ReservationWithLegacyEvent_RefreshesScriptArguments()
		{
			var setup = new TestSetup();
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(setup.CreateElementResource("Encoder"))));
			var reservation = setup.GetReservation(job.Id);
			reservation.OnStartActionsFailureEvent = new ReservationEvent("OnStartActionsFailureEvent", LegacyFailureScript);
			setup.ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);

			setup.Api.Jobs.Start(job);

			AssertFailureEvent(setup.GetReservation(job.Id));
		}

		[TestMethod]
		public void ReportStartActionsFailure_ElementNotActive_AddsErrorAndFlagsNodeOfThatResource()
		{
			var setup = new TestSetup();
			var encoder = setup.CreateElementResource("Encoder");
			var decoder = setup.CreateElementResource("Decoder");
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder, decoder)));

			setup.Api.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId, "Core name")]);

			var reported = setup.Api.Jobs.Read(job.Id);
			Assert.AreEqual(JobState.Confirmed, reported.State, "Reporting the failure must not change the job state.");
			Assert.AreEqual(
				"The reservation of the job could not be started: 'Encoder' (ResourceElementNotActive).",
				reported.Errors.Single(x => x.Code == StartActionsFailedJobValidationError.ErrorCode).Message);
			var nodes = reported.NodeGraph.Nodes.OfType<JobResourceNode>().ToDictionary(x => x.ResourceId);
			Assert.IsTrue(nodes[encoder.Id].HasError);
			Assert.IsFalse(nodes[decoder.Id].HasError);
			Assert.IsTrue(reported.ActionRequired, "Expected the flagged node to make the job require action.");
		}

		[TestMethod]
		public void ReportStartActionsFailure_FailureWithoutResource_ReportsReasonAndDetails()
		{
			var setup = new TestSetup();
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(setup.CreateElementResource("Encoder"))));

			setup.Api.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("UnexpectedException", details: "Boom")]);

			var reported = setup.Api.Jobs.Read(job.Id);
			Assert.AreEqual(
				"The reservation of the job could not be started: UnexpectedException: Boom.",
				reported.Errors.Single(x => x.Code == StartActionsFailedJobValidationError.ErrorCode).Message);
			Assert.IsFalse(reported.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError);
		}

		[TestMethod]
		public void ReportStartActionsFailure_UnknownJob_Throws()
		{
			var setup = new TestSetup();

			Assert.ThrowsException<MediaOpsException>(() => setup.Api.Jobs.ReportStartActionsFailure(Guid.NewGuid(), [new StartActionsFailure("ReservationInstanceNotFound")]));
		}

		[TestMethod]
		public void Update_AfterReportedFailure_KeepsError()
		{
			var setup = new TestSetup();
			var encoder = setup.CreateElementResource("Encoder");
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder)));
			setup.Api.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId)]);

			var reported = setup.Api.Jobs.Read(job.Id);
			reported.Description = "Changed";
			var updated = setup.Api.Jobs.Update(reported);

			Assert.IsTrue(updated.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode), "A job update must keep the start actions failure.");
			Assert.IsTrue(updated.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError, "A job update must keep the node error of the start actions failure.");
		}

		[TestMethod]
		public void SyncToJob_FailureKeptForAnotherResource_KeepsNodeErrorOfReportedResource()
		{
			var setup = new TestSetup();
			var encoder = setup.CreateElementResource("Encoder");
			var decoderElement = setup.AddElement("Decoder element");
			var decoder = setup.CreateElementResource("Decoder", decoderElement);
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder, decoder)));
			setup.Api.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId)]);

			decoderElement.State = ElementState.Paused;
			var validated = setup.ValidateAndSync(setup.Api.Jobs.Read(job.Id));

			Assert.IsTrue(validated.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode));
			var nodes = validated.NodeGraph.Nodes.OfType<JobResourceNode>().ToDictionary(x => x.ResourceId);
			Assert.IsTrue(nodes[encoder.Id].HasError, "Expected the node of the reported resource to stay flagged while the failure is kept.");
			Assert.IsTrue(nodes[decoder.Id].HasError);
		}

		[TestMethod]
		public void SyncToJob_KeepsErrorWhileElementIsDownAndRemovesItOnceItIsBack()
		{
			var setup = new TestSetup();
			var element = setup.AddElement("Encoder element");
			var encoder = setup.CreateElementResource("Encoder", element);
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder)));

			element.State = ElementState.Stopped;
			setup.Api.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId)]);

			var validated = setup.ValidateAndSync(setup.Api.Jobs.Read(job.Id));
			Assert.IsTrue(validated.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode), "Expected the error to stay while the element is still stopped.");
			Assert.IsTrue(validated.Errors.Any(x => x.Code == ResourceElementUnavailableJobValidationError.ErrorCode));

			element.State = ElementState.Active;
			validated = setup.ValidateAndSync(validated);

			Assert.IsFalse(validated.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode), "Expected the error to be removed once the element is active again.");
			Assert.IsFalse(validated.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError);
		}

		[TestMethod]
		public void TransitionToRunning_AfterReportedFailure_RemovesError()
		{
			var setup = new TestSetup();
			var encoder = setup.CreateElementResource("Encoder");
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder)));
			setup.Api.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId)]);

			var reservation = setup.GetReservation(job.Id);
			reservation.Status = ReservationStatus.Ongoing;
			setup.ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);

			var running = setup.Api.Jobs.TransitionToRunning(job.Id);

			Assert.AreEqual(JobState.Running, running.State);
			Assert.IsFalse(running.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode), "Expected the returned job not to report the start failure.");
			var stored = setup.Api.Jobs.Read(job.Id);
			Assert.IsFalse(stored.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode), "Expected the stored job not to report the start failure.");
			Assert.IsFalse(stored.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError, "Expected the node error of the start failure to be cleared.");
			Assert.IsFalse(stored.ActionRequired);
		}

		[TestMethod]
		[DataRow(false)]
		[DataRow(true)]
		public void Confirm_ReservationAlreadyConfirmedWithMissingOrLegacyEvent_RepairsEvent(bool hasLegacyEvent)
		{
			var setup = new TestSetup();
			var job = setup.Api.Jobs.SaveAsTentative(setup.CreateJob(setup.CreateElementResource("Encoder")));

			// Mirrors an earlier confirm that confirmed the reservation (saved by an older version) but not the job.
			var reservation = setup.GetReservation(job.Id);
			reservation.Status = ReservationStatus.Confirmed;
			reservation.OnStartActionsFailureEvent = hasLegacyEvent ? new ReservationEvent("OnStartActionsFailureEvent", LegacyFailureScript) : null;
			setup.ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);

			setup.Api.Jobs.Confirm(job);

			AssertFailureEvent(setup.GetReservation(job.Id));
		}

		[TestMethod]
		public void Confirm_ReservationAlreadyConfirmedWithCurrentEvent_DoesNotRewriteReservation()
		{
			var setup = new TestSetup();
			var job = setup.Api.Jobs.SaveAsTentative(setup.CreateJob(setup.CreateElementResource("Encoder")));
			var reservation = setup.GetReservation(job.Id);
			reservation.Status = ReservationStatus.Confirmed;
			setup.ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);
			AssertFailureEvent(reservation);

			setup.Counter.FailNextMessageWhen = message => message is SetReservationInstanceMessage;

			var confirmed = setup.CountingApi.Jobs.Confirm(job);

			Assert.AreEqual(JobState.Confirmed, confirmed.State);
			Assert.IsFalse(setup.Counter.FailureTriggered, "The already-correct reservation should not be written again.");
		}

		[TestMethod]
		public void Start_ConfirmedReservationWithoutEvent_AddsEvent()
		{
			var setup = new TestSetup();
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(setup.CreateElementResource("Encoder"))));

			var reservation = setup.GetReservation(job.Id);
			reservation.OnStartActionsFailureEvent = null;
			setup.ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);

			setup.Api.Jobs.Start(job.Id);

			AssertFailureEvent(setup.GetReservation(job.Id));
		}

		[TestMethod]
		public void ReportStartActionsFailure_SeveralFailures_FlagsEveryNodeOfTheFailingResourcesAndListsThemAll()
		{
			var setup = new TestSetup();
			var encoder = setup.CreateElementResource("Encoder", concurrency: 2);
			var decoder = setup.CreateElementResource("Decoder");
			var router = setup.CreateElementResource("Router");
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder, encoder, decoder, router)));

			setup.Api.Jobs.ReportStartActionsFailure(job.Id,
			[
				new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId),
				new StartActionsFailure("ResourceElementNotActive", decoder.CoreResourceId),
				new StartActionsFailure("ResourceElementNotActive", Guid.NewGuid(), "External"),
			]);

			var reported = setup.Api.Jobs.Read(job.Id);
			Assert.AreEqual(
				"The reservation of the job could not be started: 'Encoder' (ResourceElementNotActive); 'Decoder' (ResourceElementNotActive); 'External' (ResourceElementNotActive).",
				reported.Errors.Single(x => x.Code == StartActionsFailedJobValidationError.ErrorCode).Message);
			var nodes = reported.NodeGraph.Nodes.OfType<JobResourceNode>().ToList();
			Assert.IsTrue(nodes.Where(x => x.ResourceId == encoder.Id).All(x => x.HasError), "Expected both nodes of the encoder to be flagged.");
			Assert.AreEqual(2, nodes.Count(x => x.ResourceId == encoder.Id));
			Assert.IsTrue(nodes.Single(x => x.ResourceId == decoder.Id).HasError);
			Assert.IsFalse(nodes.Single(x => x.ResourceId == router.Id).HasError, "Expected a resource without a failure not to be flagged.");
		}

		[TestMethod]
		public void ReportStartActionsFailure_JobAlreadyRunning_IsIgnored()
		{
			var setup = new TestSetup();
			var encoder = setup.CreateElementResource("Encoder");
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder)));
			setup.MarkReservationAsOngoing(job.Id);
			setup.Api.Jobs.TransitionToRunning(job.Id);

			setup.Api.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId)]);

			var stored = setup.Api.Jobs.Read(job.Id);
			Assert.AreEqual(JobState.Running, stored.State);
			Assert.IsFalse(stored.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode), "Expected a late report not to add the error to a running job.");
			Assert.IsFalse(stored.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError);
		}

		[TestMethod]
		public void Confirm_JobWithFailureStartsRightAway_RemovesError()
		{
			var setup = new TestSetup();
			var encoder = setup.CreateElementResource("Encoder");
			var job = setup.Api.Jobs.SaveAsTentative(setup.CreateJob(DateTime.UtcNow.AddMinutes(-5).RoundToNextSecond(), encoder));

			// A job returned to Tentative after a failed start keeps the error.
			job.AddError(new StartActionsFailedJobValidationError("The reservation of the job could not be started."));
			job = setup.Api.Jobs.Update(job);
			Assert.IsTrue(job.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode));

			setup.Dms.StartConfirmedReservationsImmediately = true;
			var confirmed = setup.Api.Jobs.Confirm(job);

			Assert.AreEqual(JobState.Running, confirmed.State);
			Assert.IsFalse(confirmed.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode), "Expected the returned job not to report the start failure.");
			Assert.IsFalse(setup.Api.Jobs.Read(job.Id).Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode), "Expected the stored job not to report the start failure.");
		}

		[DataTestMethod]
		[DataRow(false, DisplayName = "Removal rejected")]
		[DataRow(true, DisplayName = "Removal throws")]
		public void TransitionToRunning_RemovingTheErrorFails_StillRunsAndValidationRemovesTheErrorLater(bool throws)
		{
			var setup = new TestSetup();
			var element = setup.AddElement("Encoder element");
			var encoder = setup.CreateElementResource("Encoder", element);
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder)));
			setup.Api.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId)]);
			setup.MarkReservationAsOngoing(job.Id);

			if (throws)
			{
				setup.Counter.FailNextMessageWhen = message => message is ManagerStoreBulkCreateOrUpdateRequest<DomInstance>;
			}
			else
			{
				setup.Counter.RejectDomInstanceWrite = instance => instance.ID.Id == job.Id;
			}

			var running = setup.CountingApi.Jobs.TransitionToRunning(job.Id);
			setup.Counter.RejectDomInstanceWrite = null;
			setup.Counter.FailNextMessageWhen = null;

			Assert.AreEqual(JobState.Running, running.State);
			var stored = setup.Api.Jobs.Read(job.Id);
			Assert.IsTrue(stored.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode), "Expected the error to stay when its removal failed.");

			// Even with a resource that is still unavailable, the error doesn't apply to a running job anymore.
			element.State = ElementState.Stopped;
			var validated = setup.ValidateAndSync(stored);

			Assert.IsFalse(validated.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode), "Expected the validation to remove the error of the running job.");
			Assert.IsTrue(validated.Errors.Any(x => x.Code == ResourceElementUnavailableJobValidationError.ErrorCode));
		}

		[DataTestMethod]
		[DataRow(GenericJobValidationError.ErrorCode)]
		[DataRow(DomResourceNotFoundJobValidationError.ErrorCode)]
		[DataRow(CoreResourceNotFoundJobValidationError.ErrorCode)]
		[DataRow(DomResourceInvalidJobValidationError.ErrorCode)]
		[DataRow(CoreResourceUnavailableJobValidationError.ErrorCode)]
		[DataRow(ResourceElementUnavailableJobValidationError.ErrorCode)]
		public void SyncToJob_BlockingErrorRemains_KeepsTheOriginalErrorAndNodeFlag(string blockingErrorCode)
		{
			var setup = new TestSetup();
			var element = setup.AddElement("Encoder element");
			var encoder = setup.CreateElementResource("Encoder", element);
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder)));
			setup.Api.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId)]);
			var reported = setup.Api.Jobs.Read(job.Id);
			var originalMessage = reported.Errors.Single(x => x.Code == StartActionsFailedJobValidationError.ErrorCode).Message;

			var api = setup.Api;
			switch (blockingErrorCode)
			{
				case GenericJobValidationError.ErrorCode:
					setup.Counter.FailNextMessageWhen = message => message is GetElementByIDMessage;
					api = setup.CountingApi;
					break;

				case CoreResourceNotFoundJobValidationError.ErrorCode:
					setup.ResourceManagerHelper.RemoveResources(new Skyline.DataMiner.Net.Messages.Resource(encoder.CoreResourceId));
					break;

				// The API refuses to delete or deprecate a booked resource, so these states are set on the DOM directly.
				case DomResourceNotFoundJobValidationError.ErrorCode:
					setup.ResourceStudioDomHelper.DomInstances.Delete(setup.ReadResourceDomInstance(encoder.Id));
					break;

				case DomResourceInvalidJobValidationError.ErrorCode:
					setup.ResourceStudioDomHelper.DomInstances.DoStatusTransition(
						setup.ReadResourceDomInstance(encoder.Id).ID,
						Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Behaviors.Resource_Behavior.Transitions.Complete_To_Deprecated);
					break;

				case CoreResourceUnavailableJobValidationError.ErrorCode:
					setup.SetCoreResourceMode(encoder.CoreResourceId, ResourceMode.Unavailable);
					break;

				default:
					element.State = ElementState.Stopped;
					break;
			}

			var result = api.Jobs.Validate([reported]).Single();
			Assert.IsTrue(result.HasError(blockingErrorCode), $"Expected the validation to report {blockingErrorCode}.");
			result.SyncToJob();

			Assert.AreEqual(originalMessage, result.Job.Errors.Single(x => x.Code == StartActionsFailedJobValidationError.ErrorCode).Message);
			Assert.IsTrue(result.Job.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError);
		}

		[TestMethod]
		public void SyncToJob_OnlyNonBlockingErrorRemains_RemovesTheError()
		{
			var setup = new TestSetup();
			var encoder = setup.CreateElementResource("Encoder");
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder)));
			setup.Api.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId)]);
			var reported = setup.Api.Jobs.Read(job.Id);
			reported.AddError(new Skyline.DataMiner.Solutions.MediaOps.Plan.API.JobError("CUSTOM1", "Unrelated"));

			var result = setup.Api.Jobs.Validate([reported]).Single();
			result.SyncToJob();

			Assert.IsFalse(result.Job.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode));
			Assert.IsTrue(result.Job.Errors.Any(x => x.Code == "CUSTOM1"), "Expected an error that isn't owned by MediaOps to stay.");
			Assert.IsFalse(result.Job.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError);
		}

		[TestMethod]
		public void ReportStartActionsFailure_ConcurrentStatusChangeOnce_RetriesAndKeepsUnrelatedData()
		{
			var setup = new TestSetup();
			var encoder = setup.CreateElementResource("Encoder");
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder)));

			setup.Counter.RejectionReason = DomInstanceError.Reason.StatusChangeNotAllowedForNormalUpdate;
			setup.Counter.RejectDomInstanceWrite = instance => instance.ID.Id == job.Id && setup.Counter.RejectedDomInstanceWrites == 0;

			setup.CountingApi.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId)]);

			Assert.AreEqual(1, setup.Counter.RejectedDomInstanceWrites, "Expected the first write to be rejected.");
			var stored = setup.Api.Jobs.Read(job.Id);
			Assert.IsTrue(stored.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode), "Expected the retry to save the error.");
			Assert.IsTrue(stored.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError);
			Assert.AreEqual(job.Name, stored.Name);
			Assert.AreEqual(job.Start, stored.Start);
		}

		[DataTestMethod]
		[DataRow(false, DisplayName = "Not retryable")]
		[DataRow(true, DisplayName = "Retries exhausted")]
		public void ReportStartActionsFailure_WriteRejected_ThrowsAndLeavesTheJobUnchanged(bool statusChange)
		{
			var setup = new TestSetup();
			var encoder = setup.CreateElementResource("Encoder");
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder)));

			setup.Counter.RejectionReason = statusChange ? DomInstanceError.Reason.StatusChangeNotAllowedForNormalUpdate : (DomInstanceError.Reason?)null;
			setup.Counter.RejectDomInstanceWrite = instance => instance.ID.Id == job.Id;

			Assert.ThrowsException<MediaOpsException>(() =>
				setup.CountingApi.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId)]));

			Assert.AreEqual(statusChange ? 3 : 1, setup.Counter.RejectedDomInstanceWrites, "Expected only a status change to be retried, a limited number of times.");
			var stored = setup.Api.Jobs.Read(job.Id);
			Assert.IsFalse(stored.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode));
			Assert.IsFalse(stored.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError);
		}

		[TestMethod]
		public void ReportStartActionsFailure_OnlyWritesTheErrorNodeStatesAndActionNeeded()
		{
			var setup = new TestSetup();
			var encoder = setup.CreateElementResource("Encoder");
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder)));

			// An optional field that a full write of the job would fill in (from the job's pre-roll start).
			var domHelper = ((MediaOpsPlanApi)setup.Api).DomHelpers.SlcWorkflowHelper;
			var domJob = domHelper.GetJobs([job.Id]).Single();
			domJob.JobInfo.Preroll = null;
			domHelper.DomHelper.DomInstances.TryCreateOrUpdateInBatches([domJob.ToInstance()], out _);
			Assert.IsNull(domHelper.GetJobs([job.Id]).Single().JobInfo.Preroll, "Expected the seeded field to be unset.");

			setup.Api.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId)]);

			var stored = domHelper.GetJobs([job.Id]).Single();
			Assert.IsNull(stored.JobInfo.Preroll, "Expected the report not to write fields it doesn't change.");
			Assert.IsTrue(stored.Errors.Any(x => x.ErrorCode == StartActionsFailedJobValidationError.ErrorCode));
			Assert.AreEqual(Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Enums.Resourceselectstate.Error, stored.Nodes.Single().ResourceSelectState);
			Assert.AreEqual(true, stored.JobInfo.ActionNeeded);
		}

		[DataTestMethod]
		[DataRow(ReservationStatus.Ongoing, JobState.Running)]
		[DataRow(ReservationStatus.Ended, JobState.Completed)]
		public void SynchronizeState_AfterReportedFailure_RemovesErrorAndNodeFlag(ReservationStatus reservationStatus, JobState expectedState)
		{
			var setup = new TestSetup();
			var encoder = setup.CreateElementResource("Encoder");
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(encoder)));
			setup.Api.Jobs.ReportStartActionsFailure(job.Id, [new StartActionsFailure("ResourceElementNotActive", encoder.CoreResourceId)]);

			// The reservation started after all, but its START event was missed, so the job is reconciled with it.
			var reservation = setup.GetReservation(job.Id);
			reservation.Status = reservationStatus;
			setup.ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);

			var synchronized = setup.Api.Jobs.SynchronizeState(job.Id);

			Assert.AreEqual(expectedState, synchronized.State);
			var stored = setup.Api.Jobs.Read(job.Id);
			Assert.AreEqual(expectedState, stored.State);
			Assert.IsFalse(stored.Errors.Any(x => x.Code == StartActionsFailedJobValidationError.ErrorCode), "Expected the reconciled job not to report the start failure.");
			Assert.IsFalse(stored.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError, "Expected the node error of the start failure to be cleared.");
			Assert.IsFalse(stored.ActionRequired);
		}

		private static void AssertFailureEvent(ReservationInstance reservation)
		{
			Assert.AreNotEqual(Guid.Empty, reservation.ID);
			var failureEvent = reservation.OnStartActionsFailureEvent;
			Assert.IsNotNull(failureEvent, "Expected the reservation to have a start actions failure event.");
			Assert.AreEqual("OnStartActionsFailureEvent", failureEvent.Name);
			Assert.AreEqual($"Script:MediaOps_SRM_Scheduling Actions||Reservation ID={reservation.ID};Action=FAIL|||NoConfirmation,NoSetCheck,Asynchronous", failureEvent.Script);
		}

		private sealed class TestSetup
		{
			private readonly ResourcePool pool;
			private int nextElementId = 200;

			public TestSetup()
			{
				Dms = MediaOpsPlanSimulation.Create();
				Dms.RegisterProtocol(ProtocolName, "Production");

				var connection = Dms.CreateConnection();
				Api = connection.GetMediaOpsPlanApi();
				ResourceManagerHelper = new ResourceManagerHelper(connection.HandleSingleResponseMessage);
				Counter = new CountingConnection(Dms.CreateConnection());
				CountingApi = Counter.GetMediaOpsPlanApi();
				pool = Api.ResourcePools.Complete(Api.ResourcePools.Create(new ResourcePool { Name = "Pool" }));
			}

			public SimulatedDms Dms { get; }

			public DomHelper ResourceStudioDomHelper => ((MediaOpsPlanApi)Api).DomHelpers.SlcResourceStudioHelper.DomHelper;

			public DomInstance ReadResourceDomInstance(Guid resourceId)
			{
				return ResourceStudioDomHelper.DomInstances.Read(DomInstanceExposers.Id.Equal(new DomInstanceId(resourceId))).Single();
			}

			public IMediaOpsPlanApi Api { get; }

			public CountingConnection Counter { get; }

			public IMediaOpsPlanApi CountingApi { get; }

			public ResourceManagerHelper ResourceManagerHelper { get; }

			public SimulatedElement AddElement(string name)
			{
				return Dms.AddElement(name, dmaId: 1, elementId: ++nextElementId, protocolName: ProtocolName);
			}

			public PlanResource CreateElementResource(string name, SimulatedElement? element = null, int concurrency = 1)
			{
				element ??= AddElement($"{name} element");
				var resource = new ElementResource { Name = name, AgentId = element.DmaId, ElementId = element.ElementId, Concurrency = concurrency }.AssignToPool(pool);
				return Api.Resources.Complete(Api.Resources.Create(resource));
			}

			public Job CreateJob(params PlanResource[] resources)
			{
				return CreateJob(DateTime.UtcNow.AddHours(1).RoundToNextSecond(), resources);
			}

			public Job CreateJob(DateTime start, params PlanResource[] resources)
			{
				var job = new Job
				{
					Name = $"Job {Guid.NewGuid()}",
					PreRollStart = start,
					Start = start,
					End = start.AddHours(1),
					PostRollEnd = start.AddHours(1),
				};

				foreach (var resource in resources)
				{
					job.NodeGraph.Add(new JobResourceNode(pool, resource));
				}

				return Api.Jobs.Create(job);
			}

			public void MarkReservationAsOngoing(Guid jobId)
			{
				var reservation = GetReservation(jobId);
				reservation.Status = ReservationStatus.Ongoing;
				ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);
			}

			public void SetCoreResourceMode(Guid coreResourceId, ResourceMode mode)
			{
				var coreResource = ResourceManagerHelper.GetResources(Skyline.DataMiner.Net.Messages.ResourceExposers.ID.Equal(coreResourceId)).Single();
				coreResource.Mode = mode;
				ResourceManagerHelper.AddOrUpdateResources(coreResource);
			}

			public ReservationInstance GetReservation(Guid jobId)
			{
				var reservation = ResourceManagerHelper.GetReservationInstances(
					ReservationInstanceExposers.Properties.StringField("Job ID").Equal(Convert.ToString(jobId))).SingleOrDefault();
				Assert.IsNotNull(reservation, "Expected a core reservation for the job.");
				return reservation;
			}

			public Job ValidateAndSync(Job job)
			{
				var result = Api.Jobs.Validate([job]).Single();
				return result.SyncToJob() ? Api.Jobs.Update(result.Job) : result.Job;
			}
		}
	}
}
