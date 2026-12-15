namespace RT_MediaOps.Plan.Workflow.Jobs
{
	using System;
	using System.Linq;

	using Microsoft.VisualStudio.TestTools.UnitTesting;

	using RT_MediaOps.Plan.Extensions;

	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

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
		private const string ExpectedScript = "Script:MediaOps_SRM_Scheduling Actions|||||NoConfirmation,NoSetCheck,Asynchronous";

		[TestMethod]
		public void SaveAsTentative_Reservation_HasStartActionsFailureEvent()
		{
			var setup = new TestSetup();
			var job = setup.Api.Jobs.SaveAsTentative(setup.CreateJob(setup.CreateElementResource("Encoder")));

			var failureEvent = setup.GetReservation(job.Id).OnStartActionsFailureEvent;

			Assert.IsNotNull(failureEvent, "Expected the reservation to have a start actions failure event.");
			Assert.AreEqual("OnStartActionsFailureEvent", failureEvent.Name);
			Assert.AreEqual(ExpectedScript, failureEvent.Script);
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

			Assert.AreEqual(ExpectedScript, setup.GetReservation(job.Id).OnStartActionsFailureEvent?.Script);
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
			Assert.AreEqual(ExpectedScript, reservation.OnStartActionsFailureEvent?.Script);
		}

		[TestMethod]
		public void Start_ReservationMovedToNow_KeepsStartActionsFailureEvent()
		{
			var setup = new TestSetup();
			var job = setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(setup.CreateJob(setup.CreateElementResource("Encoder"))));

			setup.Api.Jobs.Start(job);

			Assert.AreEqual(ExpectedScript, setup.GetReservation(job.Id).OnStartActionsFailureEvent?.Script);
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
				pool = Api.ResourcePools.Complete(Api.ResourcePools.Create(new ResourcePool { Name = "Pool" }));
			}

			public SimulatedDms Dms { get; }

			public IMediaOpsPlanApi Api { get; }

			public ResourceManagerHelper ResourceManagerHelper { get; }

			public SimulatedElement AddElement(string name)
			{
				return Dms.AddElement(name, dmaId: 1, elementId: ++nextElementId, protocolName: ProtocolName);
			}

			public PlanResource CreateElementResource(string name, SimulatedElement? element = null)
			{
				element ??= AddElement($"{name} element");
				var resource = new ElementResource { Name = name, AgentId = element.DmaId, ElementId = element.ElementId }.AssignToPool(pool);
				return Api.Resources.Complete(Api.Resources.Create(resource));
			}

			public Job CreateJob(params PlanResource[] resources)
			{
				var start = DateTime.UtcNow.AddHours(1).RoundToNextSecond();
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
