namespace RT_MediaOps.Plan.Workflow.Jobs
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using RT_MediaOps.Plan.Extensions;

	using Skyline.DataMiner.Core.DataMinerSystem.Common;
	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.Profiles;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Net.Sections;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Extensions;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.ConnectivityManagement;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Inputs;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Logging;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	using LiveConstants = Skyline.DataMiner.Solutions.MediaOps.Live.Constants;
	using LiveEnums = Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using LiveOrchestration = Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using PlanResource = Skyline.DataMiner.Solutions.MediaOps.Plan.API.Resource;
	using ProfileParameterValue = Skyline.DataMiner.Net.Profiles.ParameterValue;
	using ResourcePool = Skyline.DataMiner.Solutions.MediaOps.Plan.API.ResourcePool;

	/// <summary>
	/// Deterministic, simulation-backed tests for the orchestration configuration that the Plan solution pushes to an
	/// installed MediaOps Live. This state lives entirely outside the Plan DOM module, so it is verified by reading it
	/// back through the MediaOps Live API and by inspecting the scheduler tasks and script executions of the simulated
	/// agent. The simulation has no SRM engine, so the reservation status is controlled explicitly to bring a job into
	/// the Running state.
	/// </summary>
	[TestClass]
	public sealed class LiveOrchestrationSimulationTests
	{
		private const string OrchestrationScriptName = "Node Orchestration Script";

		private const string DynamicScriptName = "Dynamic Orchestration Script";

		private const string OrchestrationModuleId = "(slc)orchestration";

		// The MediaOps Live storage model is internal, so the event state is addressed by its DOM identifiers.
		private static readonly SectionDefinitionID OrchestrationEventInfoSectionId =
			new SectionDefinitionID(new Guid("43b3a199-8d6d-4cc9-ac63-3504f50e5ee5")) { ModuleId = OrchestrationModuleId };

		private static readonly FieldDescriptorID OrchestrationEventStateFieldId =
			new FieldDescriptorID(new Guid("2d7ececb-585e-4786-8a89-329486b59f92"));

		private static readonly FieldDescriptorID OrchestrationEventActualStartTimeFieldId =
			new FieldDescriptorID(new Guid("b344ff54-e25e-4bac-9d4f-9c8f241e9572"));

		private static readonly FieldDescriptorID OrchestrationEventSchedulerReferenceFieldId =
			new FieldDescriptorID(new Guid("3a637566-62a1-4448-b1cc-66c1d8f29946"));

		private static readonly FieldDescriptorID OrchestrationEventTimeFieldId =
			new FieldDescriptorID(new Guid("184b3213-2839-472a-8438-84797fcc2e3b"));

		private static readonly TimeSpan NowTolerance = TimeSpan.FromSeconds(60);

		private sealed class SequencedClock
		{
			private readonly DateTimeOffset[] _times;

			public SequencedClock(params DateTimeOffset[] times)
			{
				_times = times;
			}

			public int Calls { get; private set; }

			public DateTimeOffset GetTime()
			{
				return _times[Math.Min(Calls++, _times.Length - 1)];
			}
		}

		private static TestSetup CreateSetup()
		{
			var dms = MediaOpsPlanSimulation.Create(installMediaOpsLive: true);
			dms.AddScript(OrchestrationScriptName, MediaOpsPlanSimulation.OrchestrationScriptFolder);

			var connection = dms.CreateConnection();

			var logger = new ErrorCollectingLogger();
			var api = connection.GetMediaOpsPlanApi();
			api.SetLogger(logger);

			return new TestSetup(
				dms,
				connection,
				api,
				connection.GetMediaOpsLiveApi(),
				new ResourceManagerHelper(connection.HandleSingleResponseMessage),
				logger);
		}

		private static (ResourcePool Pool, PlanResource Resource) CreatePoolAndResource(TestSetup setup, string name)
		{
			var pool = setup.Api.ResourcePools.Create(new ResourcePool { Name = $"{name}_Pool" });
			pool = setup.Api.ResourcePools.Complete(pool);

			var inputVsg = setup.LiveApi.VirtualSignalGroups.Create(new VirtualSignalGroup { Name = $"{name}_In", Role = EndpointRole.Destination });
			var outputVsg = setup.LiveApi.VirtualSignalGroups.Create(new VirtualSignalGroup { Name = $"{name}_Out", Role = EndpointRole.Source });

			var resource = new UnmanagedResource
			{
				Name = $"{name}_Resource",
				VirtualSignalGroupInputId = inputVsg.ID,
				VirtualSignalGroupOutputId = outputVsg.ID,
			}
			.AssignToPool(pool);

			resource = setup.Api.Resources.Create(resource);

			return (pool, setup.Api.Resources.Complete(resource));
		}

		private static Job CreateJob(TestSetup setup, DateTime preRollStart, DateTime start, DateTime end, DateTime postRollEnd, int numberOfNodes = 1)
		{
			var prefix = Guid.NewGuid();

			var job = new Job
			{
				Name = $"{prefix}_Job",
				PreRollStart = preRollStart,
				Start = start,
				End = end,
				PostRollEnd = postRollEnd,
			};

			for (var i = 0; i < numberOfNodes; i++)
			{
				var (pool, resource) = CreatePoolAndResource(setup, $"{prefix}_{i}");
				job.NodeGraph.Add(new JobResourceNode(pool, resource) { Alias = $"Node {i}" });
			}

			return setup.Api.Jobs.Create(job);
		}

		private static Job Confirm(TestSetup setup, Job job)
		{
			return setup.Api.Jobs.Confirm(setup.Api.Jobs.SaveAsTentative(job));
		}

		private static Job MakeRunning(TestSetup setup, Job confirmedJob)
		{
			// Mirror what SRM does on a live agent once the reservation start time is reached.
			SetReservationStatus(setup, confirmedJob.Id, ReservationStatus.Ongoing);

			return setup.Api.Jobs.TransitionToRunning(confirmedJob);
		}

		private static void SetReservationStatus(TestSetup setup, Guid jobId, ReservationStatus status)
		{
			var reservation = setup.ResourceManagerHelper.GetReservationInstances(
				ReservationInstanceExposers.Properties.StringField("Job ID").Equal(Convert.ToString(jobId))).FirstOrDefault();
			Assert.IsNotNull(reservation, "Expected a core reservation for the job.");

			reservation.Status = status;
			setup.ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);
		}

		private static void SetInterruptedReservationTimeRange(TestSetup setup, Guid jobId, DateTime start, DateTime stop)
		{
			var reservation = setup.ResourceManagerHelper.GetReservationInstances(
				ReservationInstanceExposers.Properties.StringField("Job ID").Equal(Convert.ToString(jobId))).Single();
			foreach (var existingEvent in reservation.Events)
			{
				reservation.RemoveEvent(existingEvent.Key, existingEvent.Value);
			}

			reservation = reservation.NewTimeRange(new Skyline.DataMiner.Net.Time.TimeRangeUtc(start, stop));
			reservation.Status = ReservationStatus.Interrupted;
			setup.ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);
		}

		private static LiveOrchestration.OrchestrationJobConfiguration GetLiveConfiguration(TestSetup setup, Job job)
		{
			// Failures while pushing the configuration to MediaOps Live are logged instead of thrown, so they would
			// otherwise surface as an unexplained absence of orchestration events.
			Assert.AreEqual(
				0,
				setup.Logger.Errors.Count,
				$"Expected no errors while synchronizing the orchestration configuration: {String.Join(" | ", setup.Logger.Errors)}");

			return setup.LiveApi.Orchestration.GetOrchestrationJobConfiguration(job.Id.ToString());
		}

		private static LiveOrchestration.OrchestrationEventConfiguration GetEvent(LiveOrchestration.OrchestrationJobConfiguration liveConfiguration, LiveEnums.EventType eventType)
		{
			var liveEvent = liveConfiguration.OrchestrationEvents.SingleOrDefault(x => x.EventType == eventType);
			Assert.IsNotNull(liveEvent, $"Expected an orchestration event of type {eventType}.");

			return liveEvent;
		}

		private static List<Guid> GetTriggeredEventIds(TestSetup setup)
		{
			// The orchestration events that must run immediately are handed to the MediaOps Live orchestration script.
			var options = setup.Dms.ExecutedScripts
				.Where(x => String.Equals(x.ScriptName, LiveConstants.OrchestrationScriptName, StringComparison.OrdinalIgnoreCase))
				.SelectMany(x => x.Options?.Sa ?? Array.Empty<string>())
				.ToList();

			return setup.LiveApi.Orchestration.GetAllJobConfigurations()
				.SelectMany(x => x.OrchestrationEvents)
				.Select(x => x.ID)
				.Where(id => options.Any(option => option.IndexOf(id.ToString(), StringComparison.OrdinalIgnoreCase) >= 0))
				.ToList();
		}

		private static int GetTriggerCount(TestSetup setup, Guid orchestrationEventId)
		{
			return setup.Dms.ExecutedScripts
				.Where(x => String.Equals(x.ScriptName, LiveConstants.OrchestrationScriptName, StringComparison.OrdinalIgnoreCase))
				.Count(x => (x.Options?.Sa ?? Array.Empty<string>())
					.Any(option => option.IndexOf(orchestrationEventId.ToString(), StringComparison.OrdinalIgnoreCase) >= 0));
		}

		private static void SetNodeEnd(TestSetup setup, Job job, string nodeId, DateTimeOffset end)
		{
			var domHelper = new DomHelper(setup.Connection.HandleMessages, "(slc)workflow");

			var instance = domHelper.DomInstances.Read(DomInstanceExposers.Id.Equal(job.Id)).Single();

			var nodeSection = instance.Sections
				.Where(x => SlcWorkflowIds.Sections.Nodes.Id.Equals(x.SectionDefinitionID))
				.Select(x => new NodesSection(x))
				.Single(x => x.NodeID == nodeId);

			nodeSection.NodeEndTime = end.UtcDateTime;

			domHelper.DomInstances.Update(instance);
		}

		private static void SetOrchestrationEventState(TestSetup setup, Guid orchestrationEventId, LiveEnums.EventState state)
		{
			// The MediaOps Live API only allows the draft, confirmed and cancelled states to be assigned.
			var domHelper = new DomHelper(setup.Connection.HandleMessages, OrchestrationModuleId);

			var instance = domHelper.DomInstances.Read(DomInstanceExposers.Id.Equal(orchestrationEventId)).Single();

			var section = instance.Sections.Single(x => OrchestrationEventInfoSectionId.Equals(x.SectionDefinitionID));
			section.AddOrUpdateValue(OrchestrationEventStateFieldId, (int)state);

			domHelper.DomInstances.Update(instance);
		}

		private static void SetOrchestrationEventActualStartTime(TestSetup setup, Guid orchestrationEventId, DateTimeOffset actualStartTime)
		{
			// MediaOps Live records the hand-off to the deferred orchestration script; that setter is internal to MediaOps Live.
			var domHelper = new DomHelper(setup.Connection.HandleMessages, OrchestrationModuleId);

			var instance = domHelper.DomInstances.Read(DomInstanceExposers.Id.Equal(orchestrationEventId)).Single();

			var section = instance.Sections.Single(x => OrchestrationEventInfoSectionId.Equals(x.SectionDefinitionID));
			section.AddOrUpdateValue(OrchestrationEventActualStartTimeFieldId, actualStartTime.UtcDateTime);

			domHelper.DomInstances.Update(instance);
		}

		private static void SetOrchestrationEventTime(TestSetup setup, Guid orchestrationEventId, DateTimeOffset eventTime)
		{
			var domHelper = new DomHelper(setup.Connection.HandleMessages, OrchestrationModuleId);

			var instance = domHelper.DomInstances.Read(DomInstanceExposers.Id.Equal(orchestrationEventId)).Single();

			var section = instance.Sections.Single(x => OrchestrationEventInfoSectionId.Equals(x.SectionDefinitionID));
			section.AddOrUpdateValue(OrchestrationEventTimeFieldId, eventTime.UtcDateTime);

			domHelper.DomInstances.Update(instance);
		}

		private static List<SimulatedSchedulerTask> GetSchedulerTasksHolding(TestSetup setup, Guid orchestrationEventId)
		{
			return setup.Dms.SchedulerTasks.Where(x => (x.GetAutomationParameterValue(2) ?? String.Empty)
				.IndexOf(orchestrationEventId.ToString(), StringComparison.OrdinalIgnoreCase) >= 0).ToList();
		}

		private static SimulatedSchedulerTask GetSchedulerTaskHolding(TestSetup setup, Guid orchestrationEventId)
		{
			return GetSchedulerTasksHolding(setup, orchestrationEventId).SingleOrDefault();
		}

		// Moves the scheduler entry of an event together with the event, as MediaOps Live keeps them aligned.
		private static void SetOrchestrationEventTimeAndSchedulerTask(TestSetup setup, Guid orchestrationEventId, DateTime eventTime)
		{
			var holder = GetSchedulerTaskHolding(setup, orchestrationEventId);
			var scheduler = ((MediaOpsPlanApi)setup.Api).CoreHelpers.Dms.GetAgent(holder.HandlingAgentId).Scheduler;
			var task = scheduler.GetTasks().Single(x => x.Id == holder.Id);

			scheduler.UpdateTask(scheduler.CreateTaskBuilder(task).WithStartTime(eventTime.ToLocalTime()).Build());
			SetOrchestrationEventTime(setup, orchestrationEventId, eventTime);
		}

		private static void ChangeSchedulerTask(TestSetup setup, SimulatedSchedulerTask holder, Action<IDmsSchedulerTaskBuilder, IDmsSchedulerScriptAction> change)
		{
			var scheduler = ((MediaOpsPlanApi)setup.Api).CoreHelpers.Dms.GetAgent(holder.HandlingAgentId).Scheduler;
			var task = scheduler.GetTasks().Single(x => x.Id == holder.Id && x.HandlingAgentId == holder.HandlingAgentId);
			var builder = scheduler.CreateTaskBuilder(task);
			change(builder, task.Actions.OfType<IDmsSchedulerScriptAction>().Single());
			scheduler.UpdateTask(builder.Build());
		}

		// Tasks of older MediaOps Live versions only identify their events, without the time they were scheduled for.
		private static void MakeSchedulerTaskIdOnly(TestSetup setup, SimulatedSchedulerTask holder)
		{
			ChangeSchedulerTask(setup, holder, (builder, action) => builder.WithActions(new[] { DmsSchedulerActionBuilders.CreateScriptAction(action).RemoveParameter(3).Build() }));
			Assert.IsNull(setup.Dms.SchedulerTasks.Single(x => x.Id == holder.Id && x.HandlingAgentId == holder.HandlingAgentId).GetAutomationParameterValue(3));
		}

		private static void SetOrchestrationEventSchedulerReference(TestSetup setup, Guid orchestrationEventId, int taskId)
		{
			var domHelper = new DomHelper(setup.Connection.HandleMessages, OrchestrationModuleId);

			var instance = domHelper.DomInstances.Read(DomInstanceExposers.Id.Equal(orchestrationEventId)).Single();

			var section = instance.Sections.Single(x => OrchestrationEventInfoSectionId.Equals(x.SectionDefinitionID));
			var current = section.FieldValues.Single(x => OrchestrationEventSchedulerReferenceFieldId.Equals(x.FieldDescriptorID)).Value.Value.ToString();
			section.AddOrUpdateValue(OrchestrationEventSchedulerReferenceFieldId, current.Substring(0, current.LastIndexOf('/') + 1) + taskId);

			domHelper.DomInstances.Update(instance);
		}

		[TestMethod]
		public void TransitionToCompleted_EndEventStillConfirmedInThePast_LeavesOrchestrationUntouched()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(-10),
				start: currentTime.AddMinutes(-5),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var runningJob = MakeRunning(setup, Confirm(setup, job));

			// Mirror the reservation end: MediaOps Live finished the post-roll start but did not yet pick up the post-roll
			// stop, which is still stored as confirmed at a time that has just passed.
			var liveConfiguration = GetLiveConfiguration(setup, runningJob);
			var postRollStart = GetEvent(liveConfiguration, LiveEnums.EventType.PostrollStart);
			var postRollStop = GetEvent(liveConfiguration, LiveEnums.EventType.PostrollStop);

			SetOrchestrationEventTime(setup, postRollStart.ID, currentTime.AddMinutes(-2));
			SetOrchestrationEventState(setup, postRollStart.ID, LiveEnums.EventState.Failed);
			SetOrchestrationEventTime(setup, postRollStop.ID, currentTime.AddMinutes(-1));

			SetReservationStatus(setup, runningJob.Id, ReservationStatus.Ended);

			var completedJob = setup.Api.Jobs.TransitionToCompleted(runningJob);

			Assert.AreEqual(JobState.Completed, completedJob.State, "Expected the job to be moved to the Completed state.");

			var storedPostRollStop = GetEvent(GetLiveConfiguration(setup, completedJob), LiveEnums.EventType.PostrollStop);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedPostRollStop.EventState, "Expected the completion to leave the orchestration events to MediaOps Live.");
		}

		[TestMethod]
		public void SetLiveJobConfigForJob_CompletedState_DoesNotSaveOrchestration()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(-10),
				start: currentTime.AddMinutes(-5),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var runningJob = MakeRunning(setup, Confirm(setup, job));

			// Mirror a MediaOps Live failure callback racing with the completion: the end events are still stored as
			// confirmed at a time that has just passed while the job is synchronized with the Completed state.
			var liveConfiguration = GetLiveConfiguration(setup, runningJob);
			var originalJobName = liveConfiguration.JobInfo.JobName;
			var postRollStart = GetEvent(liveConfiguration, LiveEnums.EventType.PostrollStart);
			var postRollStop = GetEvent(liveConfiguration, LiveEnums.EventType.PostrollStop);

			SetOrchestrationEventTime(setup, postRollStart.ID, currentTime.AddMinutes(-2));
			SetOrchestrationEventState(setup, postRollStart.ID, LiveEnums.EventState.Failed);
			SetOrchestrationEventTime(setup, postRollStop.ID, currentTime.AddMinutes(-1));

			runningJob.Name = $"{runningJob.Name}_Renamed";

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, runningJob, JobState.Completed, null, () => DateTimeOffset.UtcNow);

			var storedConfiguration = GetLiveConfiguration(setup, runningJob);
			Assert.AreEqual(originalJobName, storedConfiguration.JobInfo.JobName, "Expected the orchestration configuration of a completed job not to be saved.");

			var storedPostRollStop = GetEvent(storedConfiguration, LiveEnums.EventType.PostrollStop);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedPostRollStop.EventState, "Expected the orchestration events to be left to MediaOps Live.");
		}

		[TestMethod]
		public void Confirm_JobWithTimingsInTheFuture_SchedulesAllOrchestrationEvents()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var confirmedJob = Confirm(setup, job);

			var liveConfiguration = GetLiveConfiguration(setup, confirmedJob);
			Assert.IsNotNull(liveConfiguration, "Expected an orchestration job configuration in MediaOps Live.");
			Assert.AreEqual(4, liveConfiguration.OrchestrationEvents.Count, "Expected a pre-roll and post-roll start and stop event.");

			var expectedTimes = new Dictionary<LiveEnums.EventType, DateTime>
			{
				[LiveEnums.EventType.PrerollStart] = currentTime.AddMinutes(5),
				[LiveEnums.EventType.PrerollStop] = currentTime.AddMinutes(10),
				[LiveEnums.EventType.PostrollStart] = currentTime.AddMinutes(20),
				[LiveEnums.EventType.PostrollStop] = currentTime.AddMinutes(25),
			};

			foreach (var expectedTime in expectedTimes)
			{
				var liveEvent = GetEvent(liveConfiguration, expectedTime.Key);

				Assert.AreEqual(LiveEnums.EventState.Confirmed, liveEvent.EventState, $"Expected the {expectedTime.Key} event to be confirmed.");
				Assert.AreEqual(expectedTime.Value, liveEvent.EventTime?.UtcDateTime, $"Expected the {expectedTime.Key} event to follow the job timings.");
				Assert.IsNotNull(liveEvent.SchedulerReference, $"Expected the {expectedTime.Key} event to be scheduled.");
			}

			Assert.AreEqual(4, setup.Dms.SchedulerTasks.Count, "Expected one scheduler task per distinct orchestration event time.");
			Assert.AreEqual(0, GetTriggeredEventIds(setup).Count, "Expected no orchestration event to be triggered immediately.");
		}

		[TestMethod]
		public void Confirm_JobUpdatedWhileConfirmWaitedForLock_SynchronizesStoredStateToLive()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var staleTentativeJob = setup.Api.Jobs.SaveAsTentative(job);

			// This update completes while the confirm below waits for the job lock with its snapshot read before it.
			var updatedJob = setup.Api.Jobs.Read(job.Id);
			updatedJob.End = currentTime.AddMinutes(30);
			updatedJob.PostRollEnd = currentTime.AddMinutes(35);
			setup.Api.Jobs.Update(updatedJob);

			// The handler is invoked directly because the repository re-reads the job by ID and would hide the stale snapshot.
			Assert.IsTrue(DomJobHandler.TryConfirm((MediaOpsPlanApi)setup.Api, [staleTentativeJob], out _), "Expected the confirm to succeed.");

			var liveConfiguration = GetLiveConfiguration(setup, staleTentativeJob);
			Assert.AreEqual(
				currentTime.AddMinutes(35),
				GetEvent(liveConfiguration, LiveEnums.EventType.PostrollStop).EventTime?.UtcDateTime,
				"Expected Live to follow the stored post-roll end instead of the snapshot read before the lock.");
		}

		[TestMethod]
		public void Confirm_JobWithStartInThePast_TriggersStartEventsImmediately()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(-10),
				start: currentTime.AddMinutes(-5),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var confirmedJob = Confirm(setup, job);

			var liveConfiguration = GetLiveConfiguration(setup, confirmedJob);

			var preRollStart = GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStart);
			var preRollStop = GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStop);

			Assert.AreEqual(LiveEnums.EventState.Draft, preRollStart.EventState, "Expected the pre-roll start event to be put in draft so it triggers immediately.");
			Assert.AreEqual(LiveEnums.EventState.Draft, preRollStop.EventState, "Expected the pre-roll stop event to be put in draft so it triggers immediately.");
			Assert.IsNull(preRollStart.SchedulerReference, "Expected an immediately triggered event not to be scheduled.");
			Assert.IsNull(preRollStop.SchedulerReference, "Expected an immediately triggered event not to be scheduled.");

			var postRollStart = GetEvent(liveConfiguration, LiveEnums.EventType.PostrollStart);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, postRollStart.EventState, "Expected the post-roll start event to stay scheduled.");
			Assert.IsNotNull(postRollStart.SchedulerReference, "Expected the post-roll start event to be scheduled.");

			CollectionAssert.AreEquivalent(
				new[] { preRollStart.ID, preRollStop.ID },
				GetTriggeredEventIds(setup).ToArray(),
				"Expected exactly the pre-roll events that did not trigger yet to be executed immediately.");
		}

		[TestMethod]
		[DataRow(false)]
		[DataRow(true)]
		public void SynchronizeLive_ExistingOverdueEvent_DoesNotReplayOrRewriteIt(bool failed)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var eventId = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart).ID;
			var scheduledTime = now.AddMinutes(-10);
			SetOrchestrationEventTime(setup, eventId, scheduledTime);
			if (failed)
			{
				SetOrchestrationEventState(setup, eventId, LiveEnums.EventState.Failed);
			}

			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			job.PreRollStart = now.AddMinutes(-1);
			job.Name += "_Updated";

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow);

			var storedConfiguration = GetLiveConfiguration(setup, job);
			var storedEvent = GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(job.Name, storedConfiguration.JobInfo.JobName);
			Assert.AreEqual(originalEvent.Name, storedEvent.Name);
			Assert.AreEqual(originalEvent.EventTime, storedEvent.EventTime);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference);
			Assert.AreEqual(failed ? LiveEnums.EventState.Failed : LiveEnums.EventState.Confirmed, storedEvent.EventState);
			Assert.IsNull(storedEvent.ActualStartTime);
			Assert.AreEqual(0, GetTriggerCount(setup, eventId));
			Assert.AreEqual($"{job.Name}_{LiveEnums.EventType.PrerollStop}", GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStop).Name);
		}

		[TestMethod]
		public void SynchronizeLive_AllEventsOverdue_PreservesEvenSkippedStartEvents()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var liveEvents = GetLiveConfiguration(setup, job).OrchestrationEvents.ToDictionary(e => e.EventType);
			var pastTimes = new Dictionary<LiveEnums.EventType, DateTime>
			{
				[LiveEnums.EventType.PrerollStart] = now.AddMinutes(-20),
				[LiveEnums.EventType.PrerollStop] = now.AddMinutes(-15),
				[LiveEnums.EventType.PostrollStart] = now.AddMinutes(-10),
				[LiveEnums.EventType.PostrollStop] = now.AddMinutes(-5),
			};
			foreach (var pair in pastTimes)
			{
				SetOrchestrationEventTime(setup, liveEvents[pair.Key].ID, pair.Value);
			}

			job.PreRollStart = pastTimes[LiveEnums.EventType.PrerollStart];
			job.Start = pastTimes[LiveEnums.EventType.PrerollStop];
			job.End = pastTimes[LiveEnums.EventType.PostrollStart];
			job.PostRollEnd = pastTimes[LiveEnums.EventType.PostrollStop];
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Running, null, () => DateTimeOffset.UtcNow);

			var stored = GetLiveConfiguration(setup, job);
			foreach (var pair in pastTimes)
			{
				var ev = GetEvent(stored, pair.Key);
				Assert.AreEqual(LiveEnums.EventState.Confirmed, ev.EventState);
				Assert.AreEqual(pair.Value, ev.EventTime?.UtcDateTime);
				Assert.IsNull(ev.ActualStartTime);
				Assert.AreEqual(0, GetTriggerCount(setup, ev.ID));
			}
		}

		[TestMethod]
		public void SynchronizeLive_OverdueEventRescheduledIntoFuture_UpdatesItsSchedule()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var eventId = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart).ID;
			SetOrchestrationEventTime(setup, eventId, now.AddMinutes(-10));
			job.PreRollStart = now.AddMinutes(35);
			job.Start = now.AddMinutes(40);
			job.End = now.AddMinutes(50);
			job.PostRollEnd = now.AddMinutes(55);

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow);

			var stored = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, stored.EventState);
			Assert.AreEqual(job.PreRollStart, stored.EventTime);
			Assert.IsNotNull(stored.SchedulerReference);
			Assert.AreEqual(0, GetTriggerCount(setup, eventId));
		}

		[TestMethod]
		public void SynchronizeLive_ScheduledEventWithinImmediateThresholdAtSyncTime_LeavesItToScheduler()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);

			// The operation started 6 seconds before the event, but by the time Live is saved only 3 seconds remain.
			// Live would reject a rewrite that far inside its minimum scheduling time, so the event must be preserved.
			var clock = new SequencedClock(job.PreRollStart.AddSeconds(-6), job.PreRollStart.AddSeconds(-3));
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, clock.GetTime, supportsPreservingEvents: true);

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(2, clock.Calls, "Expected the clock to be sampled when loading Live and again right before saving.");
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedEvent.EventState);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference);
			Assert.AreEqual(0, GetTriggerCount(setup, storedEvent.ID));
		}

		[TestMethod]
		public void SynchronizeLive_PreservingSaveUnavailableAndScheduledEventBecomesDueBeforeSave_FailsExplicitlyWithoutSaving()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			job.Name += "_Updated";

			var clock = new SequencedClock(job.PreRollStart.AddSeconds(-6), job.PreRollStart.AddSeconds(-3));
			var exception = Assert.ThrowsException<NotSupportedException>(
				() => LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, clock.GetTime, supportsPreservingEvents: false));

			StringAssert.Contains(exception.Message, nameof(LiveEnums.EventType.PrerollStart));
			var storedConfiguration = GetLiveConfiguration(setup, job);
			Assert.AreEqual(originalName, storedConfiguration.JobInfo.JobName, "Expected nothing to be saved.");
			Assert.AreEqual(originalEvent.SchedulerReference, GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart).SchedulerReference);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		[DataRow(false)]
		[DataRow(true)]
		public void SynchronizeLive_ChangedScheduledEventBecomesDueBeforeSave_TriggersItOnce(bool supportsPreservingEvents)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var eventId = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart).ID;
			SetOrchestrationEventTimeAndSchedulerTask(setup, eventId, now.AddHours(1));
			job.PreRollStart = now.AddMinutes(6);

			var clock = new SequencedClock(job.PreRollStart.AddSeconds(-6), job.PreRollStart.AddSeconds(-3));
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, clock.GetTime, supportsPreservingEvents);

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Draft, storedEvent.EventState, "Expected the event that Live can no longer schedule to be triggered immediately.");
			Assert.AreEqual(job.PreRollStart, storedEvent.EventTime);
			Assert.AreEqual(1, GetTriggerCount(setup, eventId));
		}

		[TestMethod]
		public void SynchronizeLive_PreservingSaveUnavailable_KeepsAlreadyTriggeredEventsUntouched()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var eventId = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart).ID;
			SetOrchestrationEventTime(setup, eventId, now.AddMinutes(-10));
			SetOrchestrationEventState(setup, eventId, LiveEnums.EventState.Failed);
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			job.PreRollStart = now.AddMinutes(-1);
			job.Name += "_Updated";

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: false);

			var storedConfiguration = GetLiveConfiguration(setup, job);
			var storedEvent = GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(job.Name, storedConfiguration.JobInfo.JobName);
			Assert.AreEqual(LiveEnums.EventState.Failed, storedEvent.EventState);
			Assert.AreEqual(originalEvent.EventTime, storedEvent.EventTime);
			Assert.AreEqual(0, GetTriggerCount(setup, eventId));
		}

		[TestMethod]
		public void SynchronizeLive_PreservingSaveUnavailable_StillTriggersEventsRescheduledIntoThePast()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var eventId = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart).ID;
			job.PreRollStart = now.AddMinutes(-1);

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: false);

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Draft, storedEvent.EventState);
			Assert.AreEqual(1, GetTriggerCount(setup, eventId), "Expected a manually started job to keep triggering its pre-roll immediately.");
		}

		[TestMethod]
		public void SynchronizeLive_PreservingSaveUnavailableAndEventDueInLive_FailsExplicitlyWithoutReplaying()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			SetOrchestrationEventTime(setup, originalEvent.ID, now.AddMinutes(-10));
			job.PreRollStart = now.AddMinutes(-10);
			job.Name += "_Updated";

			Assert.ThrowsException<NotSupportedException>(() => LiveJobConfigHandler.SetLiveJobConfigForJob(
				(MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: false));

			var storedConfiguration = GetLiveConfiguration(setup, job);
			var storedEvent = GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(originalName, storedConfiguration.JobInfo.JobName, "Expected nothing to be saved.");
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedEvent.EventState);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		public void SynchronizeLive_PreservingSaveUnavailableAndEventConfiguring_FailsExplicitlyWithoutSaving()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var eventId = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart).ID;
			SetOrchestrationEventTime(setup, eventId, now.AddMinutes(-1));
			SetOrchestrationEventState(setup, eventId, LiveEnums.EventState.Configuring);
			job.PreRollStart = now.AddMinutes(-1);
			job.Name += "_Updated";

			// Saving would write the event back in the state it was loaded in, so Live executing it would be rolled back.
			var exception = Assert.ThrowsException<NotSupportedException>(() => LiveJobConfigHandler.SetLiveJobConfigForJob(
				(MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: false));

			StringAssert.Contains(exception.Message, $"{LiveEnums.EventType.PrerollStart} ({LiveEnums.EventState.Configuring}");
			var storedConfiguration = GetLiveConfiguration(setup, job);
			Assert.AreEqual(originalName, storedConfiguration.JobInfo.JobName, "Expected nothing to be saved.");
			Assert.AreEqual(LiveEnums.EventState.Configuring, GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart).EventState);
		}

		[TestMethod]
		public void SynchronizeLive_PreservingSaveUnavailableAndEventHandedOffInDraft_FailsExplicitlyWithoutSaving()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var eventId = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart).ID;
			SetOrchestrationEventTime(setup, eventId, now.AddMinutes(-2));
			SetOrchestrationEventState(setup, eventId, LiveEnums.EventState.Draft);
			SetOrchestrationEventActualStartTime(setup, eventId, now.AddMinutes(-1));
			job.PreRollStart = now.AddMinutes(-2);
			job.Name += "_Updated";

			var exception = Assert.ThrowsException<NotSupportedException>(() => LiveJobConfigHandler.SetLiveJobConfigForJob(
				(MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: false));

			StringAssert.Contains(exception.Message, "handed off");
			var storedConfiguration = GetLiveConfiguration(setup, job);
			Assert.AreEqual(originalName, storedConfiguration.JobInfo.JobName, "Expected nothing to be saved.");
			Assert.AreEqual(0, GetTriggerCount(setup, eventId));
		}

		[TestMethod]
		public void SynchronizeLive_PreservingSaveUnavailableAndEventCompletesWhileSynchronizing_DoesNotRollItBack()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var eventId = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart).ID;
			SetOrchestrationEventTime(setup, eventId, now.AddMinutes(-1));
			SetOrchestrationEventState(setup, eventId, LiveEnums.EventState.Configuring);
			job.PreRollStart = now.AddMinutes(-1);
			job.Name += "_Updated";

			// MediaOps Live finishes executing the event after its configuration was loaded, but before the job is saved.
			var calls = 0;
			DateTimeOffset GetTime()
			{
				if (++calls == 2)
				{
					SetOrchestrationEventState(setup, eventId, LiveEnums.EventState.Completed);
				}

				return DateTimeOffset.UtcNow;
			}

			Assert.ThrowsException<NotSupportedException>(() => LiveJobConfigHandler.SetLiveJobConfigForJob(
				(MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, GetTime, supportsPreservingEvents: false));

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Completed, storedEvent.EventState, "Expected the completed event not to be written back as Configuring.");
		}

		[TestMethod]
		public void SynchronizeLive_PreservingSaveUnavailableAndEventCompleted_SavesWithoutChangingIt()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var eventId = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart).ID;
			SetOrchestrationEventTime(setup, eventId, now.AddMinutes(-1));
			SetOrchestrationEventState(setup, eventId, LiveEnums.EventState.Completed);
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			job.PreRollStart = now.AddMinutes(-1);
			job.Name += "_Updated";

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: false);

			var storedConfiguration = GetLiveConfiguration(setup, job);
			var storedEvent = GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(job.Name, storedConfiguration.JobInfo.JobName);
			Assert.AreEqual(LiveEnums.EventState.Completed, storedEvent.EventState);
			Assert.AreEqual(originalEvent.EventTime, storedEvent.EventTime);
			Assert.AreEqual(0, GetTriggerCount(setup, eventId));
		}

		[TestMethod]
		public void SynchronizeLive_PreservingSaveUnavailableAndAllEventsScheduled_Confirms()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			job.Name += "_Updated";

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: false);

			var storedConfiguration = GetLiveConfiguration(setup, job);
			Assert.AreEqual(job.Name, storedConfiguration.JobInfo.JobName);
			Assert.IsTrue(storedConfiguration.OrchestrationEvents.All(x => x.EventState == LiveEnums.EventState.Confirmed));
			Assert.AreEqual(4, storedConfiguration.OrchestrationEvents.Count);
		}

		[TestMethod]
		public void SynchronizeLive_PreservingSaveUnavailableAndPreRollCompleted_StopTriggersPostRoll()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var liveEvents = GetLiveConfiguration(setup, job).OrchestrationEvents.ToDictionary(e => e.EventType);
			foreach (var eventType in new[] { LiveEnums.EventType.PrerollStart, LiveEnums.EventType.PrerollStop })
			{
				SetOrchestrationEventTime(setup, liveEvents[eventType].ID, now.AddMinutes(-10));
				SetOrchestrationEventState(setup, liveEvents[eventType].ID, LiveEnums.EventState.Completed);
			}

			job.PreRollStart = now.AddMinutes(-10);
			job.Start = now.AddMinutes(-10);
			job.End = now.AddMinutes(-1);
			job.PostRollEnd = now.AddMinutes(5);

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Running, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: false);

			var storedConfiguration = GetLiveConfiguration(setup, job);
			Assert.AreEqual(LiveEnums.EventState.Completed, GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart).EventState);
			Assert.AreEqual(LiveEnums.EventState.Completed, GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStop).EventState);
			var postRollStart = GetEvent(storedConfiguration, LiveEnums.EventType.PostrollStart);
			Assert.AreEqual(LiveEnums.EventState.Draft, postRollStart.EventState);
			Assert.AreEqual(1, GetTriggerCount(setup, postRollStart.ID));
			Assert.AreEqual(LiveEnums.EventState.Confirmed, GetEvent(storedConfiguration, LiveEnums.EventType.PostrollStop).EventState);
		}

		[TestMethod]
		public void SynchronizeLive_PreservingSaveUnavailableAndSkippedPreRollStillConfirmedAtStop_FailsExplicitlyWithoutSaving()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var liveEvents = GetLiveConfiguration(setup, job).OrchestrationEvents.ToDictionary(e => e.EventType);
			SetOrchestrationEventTime(setup, liveEvents[LiveEnums.EventType.PrerollStart].ID, now.AddMinutes(-10));
			SetOrchestrationEventTime(setup, liveEvents[LiveEnums.EventType.PrerollStop].ID, now.AddMinutes(-9));

			job.PreRollStart = now.AddMinutes(-10);
			job.Start = now.AddMinutes(-9);
			job.End = now.AddMinutes(-1);
			job.PostRollEnd = now.AddMinutes(5);
			job.Name += "_Updated";

			// A pre-roll that is still confirmed at stop would be executed by MediaOps Live after the job ended.
			var exception = Assert.ThrowsException<NotSupportedException>(() => LiveJobConfigHandler.SetLiveJobConfigForJob(
				(MediaOpsPlanApi)setup.Api, job, JobState.Running, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: false));

			StringAssert.Contains(exception.Message, nameof(LiveEnums.EventType.PrerollStart));
			Assert.AreEqual(originalName, GetLiveConfiguration(setup, job).JobInfo.JobName, "Expected nothing to be saved.");
		}

		[TestMethod]
		public void Confirm_ReservationStartsRunningDuringConfirm_ReturnsRunningJobAndSynchronizesLiveOnce()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(-10),
				start: currentTime.AddMinutes(-5),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var tentativeJob = setup.Api.Jobs.SaveAsTentative(job);

			// SRM starts the reservation of a job whose start time already passed the moment that job is confirmed, so
			// the reservation is already ongoing while the confirm is still running.
			setup.Dms.StartConfirmedReservationsImmediately = true;

			var confirmedJob = setup.Api.Jobs.Confirm(tentativeJob);

			// The confirm itself continues the job to Running, because the reservation start event that would normally
			// drive that transition is rejected while this confirm holds the job lock.
			Assert.AreEqual(JobState.Running, confirmedJob.State, "Expected the confirm to return the running job.");
			Assert.AreEqual(JobState.Running, setup.Api.Jobs.Read(tentativeJob.Id).State, "Expected the stored job to be running.");

			var liveConfiguration = GetLiveConfiguration(setup, confirmedJob);
			Assert.AreEqual(4, liveConfiguration.OrchestrationEvents.Count, "Expected a pre-roll and post-roll start and stop event.");

			var preRollStart = GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStart);
			var preRollStop = GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStop);

			Assert.AreEqual(LiveEnums.EventState.Draft, preRollStart.EventState, "Expected the pre-roll start event to be put in draft so it triggers immediately.");
			Assert.AreEqual(LiveEnums.EventState.Draft, preRollStop.EventState, "Expected the pre-roll stop event to be put in draft so it triggers immediately.");

			var postRollStart = GetEvent(liveConfiguration, LiveEnums.EventType.PostrollStart);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, postRollStart.EventState, "Expected the post-roll start event to stay scheduled.");
			Assert.IsNotNull(postRollStart.SchedulerReference, "Expected the post-roll start event to be scheduled.");

			CollectionAssert.AreEquivalent(
				new[] { preRollStart.ID, preRollStop.ID },
				GetTriggeredEventIds(setup).ToArray(),
				"Expected the orchestration of the running job to be synchronized.");

			// The running job is synchronized with the Running state instead of being synchronized twice.
			Assert.AreEqual(1, GetTriggerCount(setup, preRollStart.ID), "Expected the pre-roll start event to be triggered exactly once.");
			Assert.AreEqual(1, GetTriggerCount(setup, preRollStop.ID), "Expected the pre-roll stop event to be triggered exactly once.");
		}

		[TestMethod]
		public void ReturnToTentative_ConfirmedJob_RemovesOrchestrationEvents()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var confirmedJob = Confirm(setup, job);
			Assert.AreEqual(4, GetLiveConfiguration(setup, confirmedJob).OrchestrationEvents.Count, "Expected the confirmed job to have orchestration events.");

			var tentativeJob = setup.Api.Jobs.ReturnToTentative(confirmedJob);

			Assert.AreEqual(JobState.Tentative, tentativeJob.State, "Expected the job to return to the tentative state.");

			var liveConfiguration = GetLiveConfiguration(setup, tentativeJob);
			Assert.AreEqual(0, liveConfiguration?.OrchestrationEvents.Count ?? 0, "Expected the orchestration events of a tentative job to be removed.");
			Assert.AreEqual(0, setup.Dms.SchedulerTasks.Count, "Expected the scheduler tasks of the removed orchestration events to be deleted.");
		}

		[TestMethod]
		public void Cancel_TentativeJob_KeepsOrchestrationEmpty()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var tentativeJob = setup.Api.Jobs.SaveAsTentative(job);
			var canceledJob = setup.Api.Jobs.Cancel(tentativeJob);

			Assert.AreEqual(JobState.Canceled, canceledJob.State, "Expected the job to be canceled.");

			var liveConfiguration = GetLiveConfiguration(setup, canceledJob);
			Assert.AreEqual(0, liveConfiguration?.OrchestrationEvents.Count ?? 0, "Expected a job that was canceled before it was ever confirmed to have no orchestration events.");
			Assert.AreEqual(0, setup.Dms.SchedulerTasks.Count, "Expected no scheduler tasks for a job that was never confirmed.");
		}

		[TestMethod]
		public void Cancel_ConfirmedJob_CancelsAndUnschedulesOrchestrationEvents()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var confirmedJob = Confirm(setup, job);
			var canceledJob = setup.Api.Jobs.Cancel(confirmedJob);

			Assert.AreEqual(JobState.Canceled, canceledJob.State, "Expected the job to be canceled.");

			var liveConfiguration = GetLiveConfiguration(setup, canceledJob);
			Assert.AreEqual(4, liveConfiguration.OrchestrationEvents.Count, "Expected the orchestration events to be kept for history.");
			Assert.IsTrue(
				liveConfiguration.OrchestrationEvents.All(x => x.EventState == LiveEnums.EventState.Cancelled),
				"Expected every orchestration event that did not trigger yet to be cancelled.");
			Assert.IsTrue(
				liveConfiguration.OrchestrationEvents.All(x => x.SchedulerReference == null),
				"Expected the scheduler reference of a cancelled orchestration event to be cleared.");
			Assert.AreEqual(0, setup.Dms.SchedulerTasks.Count, "Expected the scheduler tasks of the cancelled orchestration events to be deleted.");
		}

		[TestMethod]
		public void Update_ConfirmedJobWithNewTimings_ReschedulesOrchestrationEvents()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var confirmedJob = Confirm(setup, job);

			confirmedJob.PreRollStart = currentTime.AddMinutes(35);
			confirmedJob.Start = currentTime.AddMinutes(40);
			confirmedJob.End = currentTime.AddMinutes(50);
			confirmedJob.PostRollEnd = currentTime.AddMinutes(55);

			var updatedJob = setup.Api.Jobs.Update(confirmedJob);

			var liveConfiguration = GetLiveConfiguration(setup, updatedJob);

			var expectedTimes = new Dictionary<LiveEnums.EventType, DateTime>
			{
				[LiveEnums.EventType.PrerollStart] = currentTime.AddMinutes(35),
				[LiveEnums.EventType.PrerollStop] = currentTime.AddMinutes(40),
				[LiveEnums.EventType.PostrollStart] = currentTime.AddMinutes(50),
				[LiveEnums.EventType.PostrollStop] = currentTime.AddMinutes(55),
			};

			foreach (var expectedTime in expectedTimes)
			{
				var liveEvent = GetEvent(liveConfiguration, expectedTime.Key);

				Assert.AreEqual(LiveEnums.EventState.Confirmed, liveEvent.EventState, $"Expected the {expectedTime.Key} event to stay confirmed.");
				Assert.AreEqual(expectedTime.Value, liveEvent.EventTime?.UtcDateTime, $"Expected the {expectedTime.Key} event to follow the rescheduled job timings.");
			}

			Assert.AreEqual(4, setup.Dms.SchedulerTasks.Count, "Expected one scheduler task per distinct orchestration event time.");
			CollectionAssert.AreEquivalent(
				expectedTimes.Values.Select(x => new DateTimeOffset(x, TimeSpan.Zero).LocalDateTime).ToArray(),
				setup.Dms.SchedulerTasks.Select(x => x.StartTime).ToArray(),
				"Expected the scheduler tasks to be moved to the rescheduled orchestration event times.");
		}

		[TestMethod]
		public void Update_ConfirmedJobWithOnlyRelationshipChanges_DoesNotSynchronizeLive()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var confirmedJob = Confirm(setup, job);

			// Tampering with a scheduled event gives the synchronization something to undo, so the assertion below
			// fails as soon as a endpoint-only save reaches MediaOps Live.
			var prerollStart = GetEvent(GetLiveConfiguration(setup, confirmedJob), LiveEnums.EventType.PrerollStart);
			SetOrchestrationEventState(setup, prerollStart.ID, LiveEnums.EventState.Cancelled);

			var objectType = setup.Api.RelationshipObjectTypes.Create(new RelationshipObjectType { Name = $"{Guid.NewGuid()}_Booking" });
			confirmedJob.AddRelationshipEndpoint(new JobRelationshipEndpoint(objectType) { ObjectId = "booking-1" });

			var updatedJob = setup.Api.Jobs.Update(confirmedJob);

			Assert.AreEqual(1, updatedJob.RelationshipEndpoints.Count, "Expected the endpoint to be saved.");
			Assert.AreEqual(
				LiveEnums.EventState.Cancelled,
				GetEvent(GetLiveConfiguration(setup, updatedJob), LiveEnums.EventType.PrerollStart).EventState,
				"A save that only changed job relationships must not push anything to MediaOps Live.");
		}

		[DataRow(10, 20, JobState.Confirmed)]
		[DataRow(-10, 10, JobState.Running)]
		[DataRow(-20, -10, JobState.Completed)]
		[TestMethod]
		public void SynchronizeState_InterruptedReservation_RepairsStateWithoutExecutingOrchestration(int startMinutes, int stopMinutes, JobState expectedState)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(10), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(20)));
			var before = GetTriggeredEventIds(setup).ToArray();
			SetInterruptedReservationTimeRange(setup, job.Id, now.AddMinutes(startMinutes), now.AddMinutes(stopMinutes));

			var result = setup.Api.Jobs.SynchronizeStateWithResult(job.Id);

			Assert.AreEqual(JobState.Confirmed, result.PreviousState);
			Assert.AreEqual(expectedState, result.Job.State);
			Assert.AreEqual(expectedState != JobState.Confirmed, result.Changed);
			Assert.AreEqual(expectedState, setup.Api.Jobs.Read(job.Id).State);
			CollectionAssert.AreEqual(before, GetTriggeredEventIds(setup).ToArray(), "Recovery must not execute orchestration.");
			var reservation = setup.ResourceManagerHelper.GetReservationInstances(
				ReservationInstanceExposers.Properties.StringField("Job ID").Equal(Convert.ToString(job.Id))).Single();
			Assert.AreEqual(ReservationStatus.Interrupted, reservation.Status, "Recovery must not modify the reservation status.");
			var repeated = setup.Api.Jobs.SynchronizeStateWithResult(job.Id);
			Assert.AreEqual(expectedState, repeated.Job.State, "Recovery must be idempotent.");
			Assert.AreEqual(expectedState, repeated.PreviousState);
			Assert.IsFalse(repeated.Changed);
		}

		[DataRow(ReservationStatus.Ongoing, JobState.Running)]
		[DataRow(ReservationStatus.Ended, JobState.Completed)]
		[TestMethod]
		public void SynchronizeState_ReservationStatusIsAuthoritative(ReservationStatus status, JobState expectedState)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(10), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(20)));
			SetReservationStatus(setup, job.Id, status);

			var result = setup.Api.Jobs.SynchronizeState(job.Id);

			Assert.AreEqual(expectedState, result.State);
			Assert.AreEqual(0, GetTriggeredEventIds(setup).Count, "Recovery must not execute orchestration.");
		}

		[TestMethod]
		public void SynchronizeState_CanceledReservation_ReportsInconsistency()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(10), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(20)));
			SetReservationStatus(setup, job.Id, ReservationStatus.Canceled);

			var error = Assert.ThrowsException<MediaOpsException>(() => setup.Api.Jobs.SynchronizeState(job.Id));

			Assert.IsTrue(error.TraceData.ErrorData.OfType<JobInvalidStateError>().Any());
			Assert.AreEqual(JobState.Confirmed, setup.Api.Jobs.Read(job.Id).State);
			Assert.AreEqual(0, GetTriggeredEventIds(setup).Count, "Recovery must not execute orchestration.");
		}

		[TestMethod]
		public void SynchronizeState_MissingReservation_ReportsFailureWithoutChangingTheJob()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(10), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(20)));
			var reservation = setup.ResourceManagerHelper.GetReservationInstances(
				ReservationInstanceExposers.Properties.StringField("Job ID").Equal(Convert.ToString(job.Id))).Single();
			setup.ResourceManagerHelper.RemoveReservationInstances(reservation);

			var error = Assert.ThrowsException<MediaOpsException>(() => setup.Api.Jobs.SynchronizeState(job.Id));

			Assert.IsTrue(error.TraceData.ErrorData.OfType<JobReservationNotFoundError>().Any());
			Assert.AreEqual(JobState.Confirmed, setup.Api.Jobs.Read(job.Id).State);
			Assert.AreEqual(0, GetTriggeredEventIds(setup).Count);
		}

		[TestMethod]
		public void SynchronizeState_DuplicateReservationsWithConflictingStatuses_ReportsFailureWithoutChangingTheJob()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(10), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(20)));
			var original = setup.ResourceManagerHelper.GetReservationInstances(
				ReservationInstanceExposers.Properties.StringField("Job ID").Equal(Convert.ToString(job.Id))).Single();
			var duplicate = new ReservationInstance(new Skyline.DataMiner.Net.Time.TimeRangeUtc(now.AddMinutes(10), now.AddMinutes(20)))
			{
				ID = Guid.NewGuid(),
				Name = original.Name,
				Status = ReservationStatus.Ongoing,
			};
			duplicate.Properties.AddOrUpdate("Job ID", Convert.ToString(job.Id));
			setup.ResourceManagerHelper.AddOrUpdateReservationInstances(duplicate);
			Assert.AreNotEqual(original.Status, duplicate.Status, "The reservations must report conflicting statuses.");

			var error = Assert.ThrowsException<MediaOpsException>(() => setup.Api.Jobs.SynchronizeState(job.Id));

			Assert.IsTrue(error.TraceData.ErrorData.OfType<JobReservationNotFoundError>().Any());
			Assert.AreEqual(JobState.Confirmed, setup.Api.Jobs.Read(job.Id).State);
			Assert.AreEqual(0, GetTriggeredEventIds(setup).Count);
		}

		[TestMethod]
		public void SynchronizeState_RunningJobWithEndedReservation_Completes()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(10), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(20)));
			SetReservationStatus(setup, job.Id, ReservationStatus.Ongoing);
			Assert.AreEqual(JobState.Running, setup.Api.Jobs.SynchronizeState(job.Id).State);
			SetReservationStatus(setup, job.Id, ReservationStatus.Ended);

			Assert.AreEqual(JobState.Completed, setup.Api.Jobs.SynchronizeState(job.Id).State);
			Assert.AreEqual(0, GetTriggeredEventIds(setup).Count, "Recovery must not execute orchestration.");
		}

		[TestMethod]
		public void SynchronizeStateWithResult_StaleSnapshot_ReportsStateReadUnderLock()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var staleJob = Confirm(setup, CreateJob(setup, now.AddMinutes(10), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(20)));
			SetInterruptedReservationTimeRange(setup, staleJob.Id, now.AddMinutes(-10), now.AddMinutes(10));
			Assert.AreEqual(JobState.Running, setup.Api.Jobs.SynchronizeState(staleJob.Id).State);

			var success = DomJobHandler.TrySynchronizeState((MediaOpsPlanApi)setup.Api, staleJob, true, out var previousState, out var result);

			Assert.IsTrue(success);
			Assert.AreEqual(JobState.Confirmed, staleJob.State);
			Assert.AreEqual(JobState.Running, previousState);
			Assert.AreEqual(JobState.Running, new Job((MediaOpsPlanApi)setup.Api, result.SuccessfulItems.Single()).State);
			Assert.AreEqual(0, GetTriggeredEventIds(setup).Count);
		}

		[TestMethod]
		public void Start_ConfirmedJob_TriggersPreRollStartOnTransitionToRunning()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(9),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var startedJob = setup.Api.Jobs.Start(Confirm(setup, job));

			// A manual start only moves the core reservation start; the Confirmed-to-Running transition it drives
			// synchronizes MediaOps Live.
			var runningJob = MakeRunning(setup, startedJob);

			var liveConfiguration = GetLiveConfiguration(setup, runningJob);

			var preRollStart = GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Draft, preRollStart.EventState, "Expected the pre-roll start event to be put in draft so it triggers immediately.");
			Assert.IsTrue(
				(DateTimeOffset.UtcNow - preRollStart.EventTime.Value).Duration() < NowTolerance,
				"Expected the pre-roll start event to follow the manual start.");
			CollectionAssert.Contains(GetTriggeredEventIds(setup), preRollStart.ID, "Expected the pre-roll start event to be executed immediately.");

			var preRollStop = GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStop);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, preRollStop.EventState, "Expected the pre-roll stop event to stay scheduled.");
			Assert.AreEqual(currentTime.AddMinutes(10), preRollStop.EventTime?.UtcDateTime, "Expected the job start time to be kept when a pre-roll is configured.");
		}

		[TestMethod]
		public void Stop_RunningJob_TriggersPostRollStartAndReschedulesPostRollStop()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(-10),
				start: currentTime.AddMinutes(-5),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var runningJob = MakeRunning(setup, Confirm(setup, job));

			var newPostRollEnd = currentTime.AddMinutes(15);
			var stoppedJob = setup.Api.Jobs.Stop(runningJob, new JobStopOptions { NewPostRollEnd = newPostRollEnd });

			var liveConfiguration = GetLiveConfiguration(setup, stoppedJob);

			var postRollStart = GetEvent(liveConfiguration, LiveEnums.EventType.PostrollStart);
			Assert.AreEqual(LiveEnums.EventState.Draft, postRollStart.EventState, "Expected the post-roll start event to be put in draft so it triggers immediately.");
			Assert.IsTrue(
				(DateTimeOffset.UtcNow - postRollStart.EventTime.Value).Duration() < NowTolerance,
				"Expected the post-roll start event to be moved to (approximately) the current time.");
			CollectionAssert.Contains(GetTriggeredEventIds(setup), postRollStart.ID, "Expected the post-roll start event to be executed immediately.");

			var postRollStop = GetEvent(liveConfiguration, LiveEnums.EventType.PostrollStop);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, postRollStop.EventState, "Expected the post-roll stop event to stay scheduled.");
			Assert.AreEqual(newPostRollEnd, postRollStop.EventTime?.UtcDateTime, "Expected the post-roll stop event to follow the new post-roll end time.");
			Assert.IsNotNull(postRollStop.SchedulerReference, "Expected the post-roll stop event to be rescheduled.");

			CollectionAssert.Contains(
				setup.Dms.SchedulerTasks.Select(x => x.StartTime).ToList(),
				postRollStop.EventTime.Value.LocalDateTime,
				"Expected a scheduler task at the new post-roll end time.");
		}

		[TestMethod]
		public void Stop_RunningJobWithoutPostRoll_TriggersAllEndEvents()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(-10),
				start: currentTime.AddMinutes(-5),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(20));

			var runningJob = MakeRunning(setup, Confirm(setup, job));

			var stoppedJob = setup.Api.Jobs.Stop(runningJob);

			var liveConfiguration = GetLiveConfiguration(setup, stoppedJob);
			var postRollStart = GetEvent(liveConfiguration, LiveEnums.EventType.PostrollStart);
			var postRollStop = GetEvent(liveConfiguration, LiveEnums.EventType.PostrollStop);

			Assert.AreEqual(LiveEnums.EventState.Draft, postRollStart.EventState, "Expected the post-roll start event to trigger immediately.");
			Assert.AreEqual(LiveEnums.EventState.Draft, postRollStop.EventState, "Expected the post-roll stop event to trigger immediately when there is no post-roll.");

			var triggeredEventIds = GetTriggeredEventIds(setup);
			CollectionAssert.Contains(triggeredEventIds, postRollStart.ID, "Expected the post-roll start event to be executed immediately.");
			CollectionAssert.Contains(triggeredEventIds, postRollStop.ID, "Expected the post-roll stop event to be executed immediately.");
		}

		[TestMethod]
		public void Stop_RunningJob_KeepsOrchestrationOfNodesThatTheStopEnded()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(-10),
				start: currentTime.AddMinutes(-5),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(20),
				numberOfNodes: 2);

			var nodes = job.NodeGraph.Nodes.ToList();
			job.NodeGraph.Connect(nodes[0], nodes[1]);

			var runningJob = MakeRunning(setup, Confirm(setup, setup.Api.Jobs.Update(job)));

			var stoppedJob = setup.Api.Jobs.Stop(runningJob);

			var liveConfiguration = GetLiveConfiguration(setup, stoppedJob);

			foreach (var eventType in new[] { LiveEnums.EventType.PostrollStart, LiveEnums.EventType.PostrollStop })
			{
				var liveEvent = GetEvent(liveConfiguration, eventType);

				CollectionAssert.AreEquivalent(
					nodes.Select(x => x.Id).ToArray(),
					liveEvent.Configuration.NodeConfigurations.Select(x => x.NodeId).ToArray(),
					$"Expected the {eventType} event to keep the configuration of the nodes that the stop ended.");

				Assert.AreEqual(
					1,
					liveEvent.Configuration.Connections.Count,
					$"Expected the {eventType} event to keep the connection between the nodes that the stop ended.");
			}
		}

		[TestMethod]
		public void Stop_RunningJob_DoesNotReExecuteEndEventsThatAlreadyRan()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(-10),
				start: currentTime.AddMinutes(-5),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var runningJob = MakeRunning(setup, Confirm(setup, job));

			// Mirror MediaOps Live having executed the post-roll start event already.
			var liveJob = setup.LiveApi.Orchestration.GetOrchestrationJobConfiguration(runningJob.Id.ToString());
			var executedEvent = liveJob.OrchestrationEvents.Single(x => x.EventType == LiveEnums.EventType.PostrollStart);
			var executedEventTime = executedEvent.EventTime;
			SetOrchestrationEventState(setup, executedEvent.ID, LiveEnums.EventState.Completed);

			var stoppedJob = setup.Api.Jobs.Stop(runningJob, new JobStopOptions { NewPostRollEnd = currentTime.AddMinutes(22) });

			var liveConfiguration = GetLiveConfiguration(setup, stoppedJob);
			var postRollStart = GetEvent(liveConfiguration, LiveEnums.EventType.PostrollStart);

			Assert.AreEqual(LiveEnums.EventState.Completed, postRollStart.EventState, "Expected an event that already ran to keep its result.");
			Assert.AreEqual(executedEventTime, postRollStart.EventTime, "Expected an event that already ran not to be re-timed.");
			CollectionAssert.DoesNotContain(GetTriggeredEventIds(setup), postRollStart.ID, "Expected an event that already ran not to be executed again.");
		}

		[TestMethod]
		public void TransitionToRunning_DoesNotReExecuteEventsThatWereAlreadyHandedOff()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(-10),
				start: currentTime.AddMinutes(-5),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var confirmedJob = Confirm(setup, job);

			var liveConfiguration = GetLiveConfiguration(setup, confirmedJob);
			var preRollStartId = GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStart).ID;
			var preRollStopId = GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStop).ID;

			Assert.AreEqual(1, GetTriggerCount(setup, preRollStartId), "Expected the pre-roll start event to be executed once on confirm.");
			Assert.AreEqual(1, GetTriggerCount(setup, preRollStopId), "Expected the pre-roll stop event to be executed once on confirm.");

			// MediaOps Live records the hand-off to the deferred orchestration script; the events stay in draft state
			// until that script actually starts.
			var handOffTime = DateTimeOffset.UtcNow;
			SetOrchestrationEventActualStartTime(setup, preRollStartId, handOffTime);
			SetOrchestrationEventActualStartTime(setup, preRollStopId, handOffTime);

			var runningJob = MakeRunning(setup, confirmedJob);

			var preRollStart = GetEvent(GetLiveConfiguration(setup, runningJob), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Draft, preRollStart.EventState, "Expected the event to still be waiting for the deferred script.");
			Assert.AreEqual(1, GetTriggerCount(setup, preRollStartId), "Expected an event that was already handed off not to be executed a second time.");
			Assert.AreEqual(1, GetTriggerCount(setup, preRollStopId), "Expected an event that was already handed off not to be executed a second time.");
		}

		[TestMethod]
		public void Confirm_JobWithEndedNode_ExcludesEndedNodeAndItsConnections()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25),
				numberOfNodes: 3);

			var nodes = job.NodeGraph.Nodes.ToList();
			job.NodeGraph.Connect(nodes[0], nodes[1]);
			job.NodeGraph.Connect(nodes[1], nodes[2]);
			job = setup.Api.Jobs.Update(job);

			SetNodeEnd(setup, job, nodes[1].Id, currentTime.AddMinutes(-1));

			var confirmedJob = Confirm(setup, setup.Api.Jobs.Read(job.Id));

			var liveConfiguration = GetLiveConfiguration(setup, confirmedJob);
			var liveEvent = GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStart);

			CollectionAssert.AreEquivalent(
				new[] { nodes[0].Id, nodes[2].Id },
				liveEvent.Configuration.NodeConfigurations.Select(x => x.NodeId).ToArray(),
				"Expected the ended node to be excluded from the orchestration configuration.");

			Assert.AreEqual(
				0,
				liveEvent.Configuration.Connections.Count,
				"Expected every connection touching the ended node to be excluded from the orchestration configuration.");
		}

		[TestMethod]
		public void Update_RunningJobWithSwappedNode_ExcludesOutgoingNodeAndKeepsReplacement()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(-10),
				start: currentTime.AddMinutes(-5),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25),
				numberOfNodes: 2);

			var nodes = job.NodeGraph.Nodes.ToList();
			job.NodeGraph.Connect(nodes[0], nodes[1]);
			var runningJob = MakeRunning(setup, Confirm(setup, setup.Api.Jobs.Update(job)));

			var outgoingNode = runningJob.NodeGraph.Nodes.Single(x => x.Id == nodes[0].Id);
			var connectedNode = runningJob.NodeGraph.Nodes.Single(x => x.Id == nodes[1].Id);
			var (replacementPool, replacementResource) = CreatePoolAndResource(setup, $"{Guid.NewGuid()}_Replacement");
			var replacementNode = new JobResourceNode(replacementPool, replacementResource) { Alias = "Replacement" };
			runningJob.NodeGraph.Swap(outgoingNode, replacementNode);

			var updatedJob = setup.Api.Jobs.Update(runningJob);

			var liveConfiguration = GetLiveConfiguration(setup, updatedJob);
			var liveEvent = GetEvent(liveConfiguration, LiveEnums.EventType.PostrollStart);

			CollectionAssert.AreEquivalent(
				new[] { replacementNode.Id, connectedNode.Id },
				liveEvent.Configuration.NodeConfigurations.Select(x => x.NodeId).ToArray(),
				"Expected the outgoing node configuration to be removed and the replacement to remain.");

			var liveConnection = liveEvent.Configuration.Connections.Single();
			Assert.AreEqual(replacementNode.Id, liveConnection.SourceNodeId, "Expected the replacement node to remain connected.");
			Assert.AreEqual(connectedNode.Id, liveConnection.DestinationNodeId, "Expected the connection to keep its destination.");
		}

		[TestMethod]
		public void Confirm_JobWithConnectedNodes_MapsShuffledLevelsOntoLiveConnection()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25),
				numberOfNodes: 2);

			var nodes = job.NodeGraph.Nodes.ToList();
			job.NodeGraph.Connect(nodes[0], nodes[1]);
			job.NodeGraph.Connections.Single().Configuration = new ShuffleLevelBasedConnectionConfiguration()
				.AddLevelMapping(destinationLevel: 2, sourceLevel: 1);
			job = setup.Api.Jobs.Update(job);

			var sourceResource = setup.Api.Resources.Read(((JobResourceNode)nodes[0]).ResourceId);
			var destinationResource = setup.Api.Resources.Read(((JobResourceNode)nodes[1]).ResourceId);

			var confirmedJob = Confirm(setup, job);

			var liveConfiguration = GetLiveConfiguration(setup, confirmedJob);
			var liveConnection = GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStart).Configuration.Connections.Single();

			Assert.AreEqual(nodes[0].Id, liveConnection.SourceNodeId, "Expected the connection to start at the source node.");
			Assert.AreEqual(nodes[1].Id, liveConnection.DestinationNodeId, "Expected the connection to end at the destination node.");
			Assert.AreEqual(sourceResource.VirtualSignalGroupOutputId, liveConnection.SourceVsg?.ID, "Expected the output virtual signal group of the source resource.");
			Assert.AreEqual(destinationResource.VirtualSignalGroupInputId, liveConnection.DestinationVsg?.ID, "Expected the input virtual signal group of the destination resource.");

			var levelMapping = liveConnection.LevelMappings.Single();
			Assert.AreEqual(1, levelMapping.Source.Number, "Expected the shuffled source level to be resolved.");
			Assert.AreEqual(2, levelMapping.Destination.Number, "Expected the shuffled destination level to be resolved.");
		}

		[TestMethod]
		public void Update_ConfirmedJobWithOnlyPropertyChanges_SynchronizesLive()
		{
			var setup = CreateSetup();
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var jobProperty = (StringProperty)setup.Api.SchedulingProperties.Create(new StringProperty
			{
				Name = $"{prefix}_JobProperty",
				SectionName = "General",
			});

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var confirmedJob = Confirm(setup, job);

			var prerollStart = GetEvent(GetLiveConfiguration(setup, confirmedJob), LiveEnums.EventType.PrerollStart);
			SetOrchestrationEventState(setup, prerollStart.ID, LiveEnums.EventState.Cancelled);

			confirmedJob.AddProperty(new StringPropertySetting(jobProperty) { Value = "Property value" });

			var updatedJob = setup.Api.Jobs.Update(confirmedJob);

			Assert.AreEqual(
				LiveEnums.EventState.Confirmed,
				GetEvent(GetLiveConfiguration(setup, updatedJob), LiveEnums.EventType.PrerollStart).EventState,
				"A property change must still reach MediaOps Live.");
		}

		[TestMethod]
		public void Update_ConfirmedJobWithOnlyOrchestrationChanges_SynchronizesLive()
		{
			var setup = CreateSetup();
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var textConfiguration = (TextConfiguration)setup.Api.Configurations.Create(new TextConfiguration { Name = $"{prefix}_Text" });

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var node = job.NodeGraph.Nodes.Single();
			node.OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				new OrchestrationEvent
				{
					EventType = OrchestrationEventType.PrerollStart,
					ExecutionDetails = new ScriptExecutionDetails(OrchestrationScriptName)
						.AddConfiguration(new TextConfigurationSetting(textConfiguration) { Value = "Before" }),
				},
			});

			job = setup.Api.Jobs.Update(job);

			var confirmedJob = Confirm(setup, job);

			// Changing only a configured value keeps the node fully configured, so the job instance does not change.
			var confirmedNode = confirmedJob.NodeGraph.Nodes.Single();
			confirmedNode.OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				new OrchestrationEvent
				{
					EventType = OrchestrationEventType.PrerollStart,
					ExecutionDetails = new ScriptExecutionDetails(OrchestrationScriptName)
						.AddConfiguration(new TextConfigurationSetting(textConfiguration) { Value = "After" }),
				},
			});

			var updatedJob = setup.Api.Jobs.Update(confirmedJob);

			var nodeConfiguration = GetEvent(GetLiveConfiguration(setup, updatedJob), LiveEnums.EventType.PrerollStart)
				.Configuration.NodeConfigurations.Single();

			Assert.AreEqual(
				"After",
				nodeConfiguration.Profile.Values.Single(x => x.Name == textConfiguration.Id.ToString()).Value.StringValue,
				"An orchestration change must still reach MediaOps Live.");
		}

		[TestMethod]
		public void Update_ConfirmedJobWithRelationshipAndPropertyChanges_SynchronizesLive()
		{
			var setup = CreateSetup();
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var jobProperty = (StringProperty)setup.Api.SchedulingProperties.Create(new StringProperty
			{
				Name = $"{prefix}_JobProperty",
				SectionName = "General",
			});

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var confirmedJob = Confirm(setup, job);

			var prerollStart = GetEvent(GetLiveConfiguration(setup, confirmedJob), LiveEnums.EventType.PrerollStart);
			SetOrchestrationEventState(setup, prerollStart.ID, LiveEnums.EventState.Cancelled);

			// Property values are stored outside the job instance, so only the property scope marks this as more
			// than a endpoint-only save. An orchestration parameter can reference a job property.
			var objectType = setup.Api.RelationshipObjectTypes.Create(new RelationshipObjectType { Name = $"{prefix}_Booking" });
			confirmedJob.AddRelationshipEndpoint(new JobRelationshipEndpoint(objectType) { ObjectId = "booking-1" });
			confirmedJob.AddProperty(new StringPropertySetting(jobProperty) { Value = "Property value" });

			var updatedJob = setup.Api.Jobs.Update(confirmedJob);

			Assert.AreEqual(1, updatedJob.RelationshipEndpoints.Count, "Expected the endpoint to be saved.");
			Assert.AreEqual(
				LiveEnums.EventState.Confirmed,
				GetEvent(GetLiveConfiguration(setup, updatedJob), LiveEnums.EventType.PrerollStart).EventState,
				"A property change must still reach MediaOps Live, even when relationships changed in the same save.");
		}

		[TestMethod]
		public void Update_ConfirmedJobWithRelationshipAndOrchestrationChanges_SynchronizesLive()
		{
			var setup = CreateSetup();
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var textConfiguration = (TextConfiguration)setup.Api.Configurations.Create(new TextConfiguration { Name = $"{prefix}_Text" });

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var node = job.NodeGraph.Nodes.Single();
			node.OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				new OrchestrationEvent
				{
					EventType = OrchestrationEventType.PrerollStart,
					ExecutionDetails = new ScriptExecutionDetails(OrchestrationScriptName)
						.AddConfiguration(new TextConfigurationSetting(textConfiguration) { Value = "Before" }),
				},
			});

			job = setup.Api.Jobs.Update(job);

			var confirmedJob = Confirm(setup, job);

			var prerollStart = GetEvent(GetLiveConfiguration(setup, confirmedJob), LiveEnums.EventType.PrerollStart);
			SetOrchestrationEventState(setup, prerollStart.ID, LiveEnums.EventState.Cancelled);

			var objectType = setup.Api.RelationshipObjectTypes.Create(new RelationshipObjectType { Name = $"{prefix}_Booking" });
			confirmedJob.AddRelationshipEndpoint(new JobRelationshipEndpoint(objectType) { ObjectId = "booking-1" });

			// Changing only a configured value keeps the node fully configured, so the job instance itself does not
			// change. The orchestration settings still have to reach MediaOps Live.
			var confirmedNode = confirmedJob.NodeGraph.Nodes.Single();
			confirmedNode.OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				new OrchestrationEvent
				{
					EventType = OrchestrationEventType.PrerollStart,
					ExecutionDetails = new ScriptExecutionDetails(OrchestrationScriptName)
						.AddConfiguration(new TextConfigurationSetting(textConfiguration) { Value = "After" }),
				},
			});

			var updatedJob = setup.Api.Jobs.Update(confirmedJob);

			Assert.AreEqual(1, updatedJob.RelationshipEndpoints.Count, "Expected the endpoint to be saved.");

			var liveConfiguration = GetLiveConfiguration(setup, updatedJob);
			var nodeConfiguration = GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStart).Configuration.NodeConfigurations.Single();

			Assert.AreEqual(
				"After",
				nodeConfiguration.Profile.Values.Single(x => x.Name == textConfiguration.Id.ToString()).Value.StringValue,
				"An orchestration change must still reach MediaOps Live, even when relationships changed in the same save.");
		}

		[TestMethod]
		public void Confirm_JobWithNodeScriptSettings_MapsProfileInputsOntoLiveNodeConfiguration()
		{
			var setup = CreateSetup();
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var textConfiguration = (TextConfiguration)setup.Api.Configurations.Create(new TextConfiguration { Name = $"{prefix}_Text" });
			var numberConfiguration = (NumberConfiguration)setup.Api.Configurations.Create(new NumberConfiguration { Name = $"{prefix}_Number" });

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var node = job.NodeGraph.Nodes.Single();
			node.OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				new OrchestrationEvent
				{
					EventType = OrchestrationEventType.PrerollStart,
					ExecutionDetails = new ScriptExecutionDetails(OrchestrationScriptName)
						.AddConfiguration(new TextConfigurationSetting(textConfiguration) { Value = "HelloWorld" })
						.AddConfiguration(new NumberConfigurationSetting(numberConfiguration) { Value = 42 }),
				},
			});

			job = setup.Api.Jobs.Update(job);

			var confirmedJob = Confirm(setup, job);

			var liveConfiguration = GetLiveConfiguration(setup, confirmedJob);
			var nodeConfiguration = GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStart).Configuration.NodeConfigurations.Single();

			Assert.AreEqual(OrchestrationScriptName, nodeConfiguration.OrchestrationScriptName, "Expected the orchestration script of the node to be pushed to MediaOps Live.");

			var textValue = nodeConfiguration.Profile.Values.Single(x => x.Name == textConfiguration.Id.ToString());
			Assert.AreEqual(ProfileParameterValue.ValueType.String, textValue.Value.Type, "Expected a text configuration to become a string profile value.");
			Assert.AreEqual("HelloWorld", textValue.Value.StringValue, "Expected the configured text value.");

			var numberValue = nodeConfiguration.Profile.Values.Single(x => x.Name == numberConfiguration.Id.ToString());
			Assert.AreEqual(ProfileParameterValue.ValueType.Double, numberValue.Value.Type, "Expected a number configuration to become a double profile value.");
			Assert.AreEqual(42d, numberValue.Value.DoubleValue, "Expected the configured number value.");

			// Only the node has script settings, so the event itself has no global script.
			Assert.IsNull(GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStart).GlobalOrchestrationScript, "Expected no global orchestration script on the event.");
			Assert.AreEqual(
				0,
				GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStop).Configuration.NodeConfigurations.Single().Profile.Values.Count,
				"Expected the profile inputs to be limited to the orchestration event type they are configured for.");
		}

		[TestMethod]
		public void LiveJobConfigHandler_Confirm_ProfileInputsLinkedToNodeCapabilityAndCapacity_PassesResolvedValues()
		{
			var setup = CreateSetup();
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var capability = setup.Api.Capabilities.Create(new Capability { Name = $"{prefix}_Capability" }.SetDiscretes(["North", "South"]));
			var capacity = (NumberCapacity)setup.Api.Capacities.Create(new NumberCapacity { Name = $"{prefix}_Capacity", RangeMin = 0, RangeMax = 100 });

			var pool = setup.Api.ResourcePools.Complete(setup.Api.ResourcePools.Create(new ResourcePool { Name = $"{prefix}_Pool" }));

			var resourceCapability = new CapabilitySettings(capability);
			resourceCapability.SetDiscretes(["North", "South"]);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" };
			resource.AddCapability(resourceCapability);
			resource.AddCapacity(new NumberCapacitySetting(capacity) { Value = 100 });
			resource.AssignToPool(pool);
			resource = (UnmanagedResource)setup.Api.Resources.Complete(setup.Api.Resources.Create(resource));

			var job = new Job
			{
				Name = $"{prefix}_Job",
				PreRollStart = currentTime.AddMinutes(5),
				Start = currentTime.AddMinutes(10),
				End = currentTime.AddMinutes(20),
				PostRollEnd = currentTime.AddMinutes(25),
			};
			job.NodeGraph.Add(new JobResourceNode(pool, resource) { Alias = "Node 0" });
			job = setup.Api.Jobs.Create(job);

			var node = job.NodeGraph.Nodes.Single();
			node.OrchestrationSettings.AddCapability(new CapabilitySetting(capability) { Value = "South" });
			node.OrchestrationSettings.AddCapacity(new NumberCapacitySetting(capacity) { Value = 50 });
			node.OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				new OrchestrationEvent
				{
					EventType = OrchestrationEventType.PrerollStart,
					ExecutionDetails = new ScriptExecutionDetails(OrchestrationScriptName)
						.AddCapability(new CapabilitySetting(capability) { Reference = new CapabilityParameterReference(capability.Id, node.Id) })
						.AddCapacity(new NumberCapacitySetting(capacity) { Reference = new CapacityParameterReference(capacity.Id, node.Id) }),
				},
			});

			job = setup.Api.Jobs.Update(job);

			var confirmedJob = Confirm(setup, job);

			var nodeConfiguration = GetEvent(GetLiveConfiguration(setup, confirmedJob), LiveEnums.EventType.PrerollStart)
				.Configuration.NodeConfigurations.Single();

			var capabilityValue = nodeConfiguration.Profile.Values.SingleOrDefault(x => x.Name == capability.Id.ToString());
			Assert.IsNotNull(capabilityValue, "Expected the linked capability to reach MediaOps Live.");
			Assert.AreEqual("South", capabilityValue.Value.StringValue);

			var capacityValue = nodeConfiguration.Profile.Values.SingleOrDefault(x => x.Name == capacity.Id.ToString());
			Assert.IsNotNull(capacityValue, "Expected the linked capacity to reach MediaOps Live.");
			Assert.AreEqual(ProfileParameterValue.ValueType.Double, capacityValue.Value.Type);
			Assert.AreEqual(50d, capacityValue.Value.DoubleValue);
		}

		[TestMethod]
		public void ScriptExecutionDetails_Update_StoresTheDynamicInputValues()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			job.NodeGraph.Nodes.Single().OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				CreateDynamicInputsEvent(),
			});

			job = setup.Api.Jobs.Update(job);

			var stored = setup.Api.Jobs.Read(job.Id).NodeGraph.Nodes.Single().OrchestrationSettings.OrchestrationEvents.Single().ExecutionDetails;
			var storedValues = stored.GetDynamicInputValues();

			Assert.AreEqual(2, storedValues.GetInt32("General/Number of destinations"), "Expected the numeric input value to be stored as a number.");
			Assert.AreEqual("ENC-A", storedValues.GetString("Destinations/Destination 1/Endpoint"), "Expected the text input value to be stored.");
			Assert.IsTrue(storedValues.TryGetValue("General/Number of destinations", out var count) && count.IsNumber, "Expected the numeric input value to keep its type.");
			Assert.IsInstanceOfType(stored.DynamicInputs.Single(x => x.Path == "Destinations/Destination 1/Format").Reference, typeof(JobNameReference), "Expected the input reference to be stored.");
		}

		[TestMethod]
		public void LiveJobConfigHandler_Confirm_MapsDynamicInputValuesOntoLiveNodeProfileByPath()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			setup.Dms.AddDynamicOrchestrationScript(DynamicScriptName, providedValues => new OrchestrationInputBuilder()
				.AddGroup("General", general => general.AddNumber("Number of destinations"))
				.AddGroup("Destinations", destinations => destinations.AddGroup("Destination 1", destination =>
				{
					destination.AddText("Endpoint");
					destination.AddText("Format");
				}))
				.Build());

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			job.NodeGraph.Nodes.Single().OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				CreateDynamicInputsEvent(DynamicScriptName),
			});

			var confirmedJob = Confirm(setup, setup.Api.Jobs.Update(job));

			var nodeProfile = GetEvent(GetLiveConfiguration(setup, confirmedJob), LiveEnums.EventType.PrerollStart)
				.Configuration.NodeConfigurations.Single().Profile;

			var numberValue = nodeProfile.Values.Single(x => x.Name == "General/Number of destinations");
			Assert.AreEqual(ProfileParameterValue.ValueType.Double, numberValue.Value.Type, "Expected a numeric input to become a double profile value.");
			Assert.AreEqual(2d, numberValue.Value.DoubleValue, "Expected the numeric input value.");

			Assert.AreEqual("ENC-A", nodeProfile.GetInputValues().GetString("Destinations/Destination 1/Endpoint"), "Expected the text input value to reach MediaOps Live.");
			Assert.AreEqual(confirmedJob.Name, nodeProfile.GetInputValues().GetString("Destinations/Destination 1/Format"), "Expected the linked input value to reach MediaOps Live.");
		}

		[TestMethod]
		public void LiveJobConfigHandler_Confirm_FailsWhenLinkedInputsCannotBeEvaluated()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			// The script has no dynamic inputs, so the link has nothing to resolve against.
			job.NodeGraph.Nodes.Single().OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				CreateDynamicInputsEvent(OrchestrationScriptName),
			});

			Confirm(setup, setup.Api.Jobs.Update(job));

			Assert.IsTrue(
				setup.Logger.Errors.Any(x => x.Contains("could not be evaluated, so its linked inputs cannot be resolved")),
				"Expected the confirmation to report that the linked inputs cannot be resolved.");
		}

		[TestMethod]
		public void LiveJobConfigHandler_Confirm_ResolvesReferencedDynamicInputsForTheInputField()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			setup.Dms.AddDynamicOrchestrationScript(DynamicScriptName, providedValues => new OrchestrationInputBuilder()
				.AddText("Label")
				.AddDiscrete("Mode", field => field.AddOption("Unicast", "UC"), "Multicast")
				.Build());

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			job.Name = "Unicast";
			job.NodeGraph.Nodes.Single().OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				new OrchestrationEvent
				{
					EventType = OrchestrationEventType.PrerollStart,
					ExecutionDetails = new ScriptExecutionDetails(DynamicScriptName)
						.AddDynamicInput(new DynamicInputSetting("Label") { Reference = new JobNameReference() })
						.AddDynamicInput(new DynamicInputSetting("Mode") { Reference = new JobNameReference() }),
				},
			});

			var confirmedJob = Confirm(setup, setup.Api.Jobs.Update(job));

			var inputValues = GetEvent(GetLiveConfiguration(setup, confirmedJob), LiveEnums.EventType.PrerollStart)
				.Configuration.NodeConfigurations.Single().Profile.GetInputValues();

			Assert.AreEqual("Unicast", inputValues.GetString("Label"), "Expected a text input to take the referenced value as-is.");
			Assert.AreEqual("UC", inputValues.GetString("Mode"), "Expected a discrete input to take the value of the option whose display text matches.");
		}

		[TestMethod]
		public void DomOrchestrationSettingsHandler_UpdateConfirmedJob_ReportsLinkedDynamicInputThatIsNotAnOption()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			setup.Dms.AddDynamicOrchestrationScript(DynamicScriptName, providedValues => new OrchestrationInputBuilder()
				.AddDiscrete("Mode", field => field.AddOption("Unicast", "UC"), "Multicast")
				.Build());

			var job = Confirm(setup, CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25)));

			// The job name is not one of the options, so the Live event would otherwise be scheduled without the value.
			job.NodeGraph.Nodes.Single().OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				new OrchestrationEvent
				{
					EventType = OrchestrationEventType.PrerollStart,
					ExecutionDetails = new ScriptExecutionDetails(DynamicScriptName)
						.AddDynamicInput(new DynamicInputSetting("Mode") { Reference = new JobNameReference() }),
				},
			});

			var exception = Assert.ThrowsException<MediaOpsException>(() => setup.Api.Jobs.Update(job));

			var error = exception.TraceData.ErrorData.OfType<OrchestrationSettingsUnresolvedReferenceError>().Single();
			StringAssert.Contains(error.ErrorMessage, "which is not one of the options of 'Mode'");
		}

		[TestMethod]
		public void DomJobHandler_Confirm_ReportsLinkedDynamicInputThatIsNotAnOption()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			setup.Dms.AddDynamicOrchestrationScript(DynamicScriptName, providedValues => new OrchestrationInputBuilder()
				.AddDiscrete("Mode", field => field.AddOption("Unicast", "UC"), "Multicast")
				.Build());

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			// A draft job doesn't validate its links, so the job name, which is not one of the options, is only caught when confirming.
			job.NodeGraph.Nodes.Single().OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				new OrchestrationEvent
				{
					EventType = OrchestrationEventType.PrerollStart,
					ExecutionDetails = new ScriptExecutionDetails(DynamicScriptName)
						.AddDynamicInput(new DynamicInputSetting("Mode") { Reference = new JobNameReference() }),
				},
			});

			var tentativeJob = setup.Api.Jobs.SaveAsTentative(setup.Api.Jobs.Update(job));

			var exception = Assert.ThrowsException<MediaOpsException>(() => setup.Api.Jobs.Confirm(tentativeJob));

			var error = exception.TraceData.ErrorData.OfType<JobUnresolvedReferenceError>().Single();
			StringAssert.Contains(error.ErrorMessage, "which is not one of the options of 'Mode'");
			Assert.AreEqual(job.NodeGraph.Nodes.Single().Id, error.NodeId);
			Assert.IsNull(error.SettingId, "An orchestration event reference has no setting.");
			Assert.AreEqual(JobState.Tentative, setup.Api.Jobs.Read(job.Id).State, "Expected the job to stay tentative.");
		}

		[TestMethod]
		public void DomJobHandler_Update_SavesDynamicInputValueChangedOnExistingSetting()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			setup.Dms.AddDynamicOrchestrationScript(DynamicScriptName, providedValues => new OrchestrationInputBuilder()
				.AddText("Label")
				.Build());

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			job.NodeGraph.Nodes.Single().OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				new OrchestrationEvent
				{
					EventType = OrchestrationEventType.PrerollStart,
					ExecutionDetails = new ScriptExecutionDetails(DynamicScriptName)
						.AddDynamicInput(new DynamicInputSetting("Label") { Value = "Before" }),
				},
			});

			var savedJob = setup.Api.Jobs.Update(job);
			savedJob.NodeGraph.Nodes.Single().OrchestrationSettings.OrchestrationEvents.Single().ExecutionDetails.DynamicInputs.Single().Value = "After";
			setup.Api.Jobs.Update(savedJob);

			var storedValue = setup.Api.Jobs.Read(job.Id).NodeGraph.Nodes.Single().OrchestrationSettings.OrchestrationEvents.Single().ExecutionDetails.DynamicInputs.Single().Value;
			Assert.AreEqual((OrchestrationInputValue)"After", storedValue, "Expected the value changed on the existing dynamic input to be saved.");
		}

		[TestMethod]
		[DataRow("Stale")]
		[DataRow(null)]
		public void JobValidator_Validate_ReportsAStaleLinkedDynamicInputOfANodeEvent(string scheduledLabel)
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			setup.Dms.AddDynamicOrchestrationScript(DynamicScriptName, providedValues => new OrchestrationInputBuilder()
				.AddText("Label")
				.Build());

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			job.NodeGraph.Nodes.Single().OrchestrationSettings.SetOrchestrationEvents(new List<OrchestrationEvent>
			{
				new OrchestrationEvent
				{
					EventType = OrchestrationEventType.PrerollStart,
					ExecutionDetails = new ScriptExecutionDetails(DynamicScriptName)
						.AddDynamicInput(new DynamicInputSetting("Label") { Reference = new JobNameReference() }),
				},
			});

			var confirmedJob = Confirm(setup, setup.Api.Jobs.Update(job));
			Assert.IsFalse(setup.Api.Jobs.Validate([confirmedJob]).Single().HasError(LiveEventsMismatchJobValidationError.ErrorCode), "Expected the freshly scheduled live event to match.");

			// Mimic a live event that was scheduled with an older or missing value.
			var liveConfiguration = GetLiveConfiguration(setup, confirmedJob);
			GetEvent(liveConfiguration, LiveEnums.EventType.PrerollStart).Configuration.NodeConfigurations.Single().Profile.SetInputValue("Label", scheduledLabel);
			setup.LiveApi.Orchestration.SaveOrchestrationJobConfiguration(liveConfiguration);

			Assert.IsTrue(setup.Api.Jobs.Validate([confirmedJob]).Single().HasError(LiveEventsMismatchJobValidationError.ErrorCode), "Expected the stale node input to be reported.");
		}

		private static OrchestrationEvent CreateDynamicInputsEvent(string scriptName = OrchestrationScriptName)
		{
			return new OrchestrationEvent
			{
				EventType = OrchestrationEventType.PrerollStart,
				ExecutionDetails = new ScriptExecutionDetails(scriptName)
					.AddDynamicInput(new DynamicInputSetting("General/Number of destinations") { Value = 2 })
					.AddDynamicInput(new DynamicInputSetting("Destinations/Destination 1/Endpoint") { Value = "ENC-A" })
					.AddDynamicInput(new DynamicInputSetting("Destinations/Destination 1/Format") { Reference = new JobNameReference() }),
			};
		}

		[TestMethod]
		public void Delete_ConfirmedJob_RemovesOrchestrationJobAndEvents()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(5),
				start: currentTime.AddMinutes(10),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(25));

			var confirmedJob = Confirm(setup, job);
			Assert.AreEqual(4, GetLiveConfiguration(setup, confirmedJob).OrchestrationEvents.Count, "Expected the confirmed job to have orchestration events.");

			setup.Api.Jobs.Delete(confirmedJob, new JobDeleteOptions { ForceDelete = true });

			Assert.IsNull(setup.Api.Jobs.Read(confirmedJob.Id), "Expected the job to be deleted.");

			var liveConfiguration = GetLiveConfiguration(setup, confirmedJob);
			Assert.AreEqual(0, liveConfiguration?.OrchestrationEvents.Count ?? 0, "Expected the orchestration events of a deleted job to be removed.");
			Assert.AreEqual(0, setup.Dms.SchedulerTasks.Count, "Expected the scheduler tasks of the deleted orchestration events to be removed.");
		}

		[TestMethod]
		[DataRow(false, 6, 3)]
		[DataRow(true, 6, 3)]
		[DataRow(false, 3, 3)]
		[DataRow(true, 3, 3)]
		[DataRow(true, 60, 60)]
		public void SynchronizeLive_EventExecutedEarlyByScheduler_IsNotResetOrDispatchedAgain(bool supportsPreservingEvents, int secondsBeforeAtLoad, int secondsBeforeAtSave)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			SetOrchestrationEventState(setup, originalEvent.ID, LiveEnums.EventState.Completed);
			job.Name += "_Updated";

			var clock = new SequencedClock(job.PreRollStart.AddSeconds(-secondsBeforeAtLoad), job.PreRollStart.AddSeconds(-secondsBeforeAtSave));
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, clock.GetTime, supportsPreservingEvents);

			var storedConfiguration = GetLiveConfiguration(setup, job);
			var storedEvent = GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(job.Name, storedConfiguration.JobInfo.JobName);
			Assert.AreEqual(LiveEnums.EventState.Completed, storedEvent.EventState);
			Assert.AreEqual(originalEvent.EventTime, storedEvent.EventTime);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		[DataRow(6)]
		[DataRow(3)]
		public void SynchronizeLive_EventHandedOffEarly_IsNotResetOrDispatchedAgain(int secondsBefore)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			SetOrchestrationEventState(setup, originalEvent.ID, LiveEnums.EventState.Draft);
			SetOrchestrationEventActualStartTime(setup, originalEvent.ID, job.PreRollStart);
			job.Name += "_Updated";

			var clock = new SequencedClock(job.PreRollStart.AddSeconds(-secondsBefore), job.PreRollStart.AddSeconds(-secondsBefore));
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, clock.GetTime, supportsPreservingEvents: true);

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Draft, storedEvent.EventState);
			Assert.AreEqual(originalEvent.EventTime, storedEvent.EventTime);
			Assert.AreEqual(job.PreRollStart, storedEvent.ActualStartTime);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		public void SynchronizeLive_PreservingSaveUnavailableAndEventHandedOff_FailsWithoutSaving()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			SetOrchestrationEventState(setup, originalEvent.ID, LiveEnums.EventState.Draft);
			SetOrchestrationEventActualStartTime(setup, originalEvent.ID, job.PreRollStart);
			job.Name += "_Updated";

			var clock = new SequencedClock(job.PreRollStart.AddSeconds(-6), job.PreRollStart.AddSeconds(-3));
			Assert.ThrowsException<NotSupportedException>(
				() => LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, clock.GetTime, supportsPreservingEvents: false));

			var storedConfiguration = GetLiveConfiguration(setup, job);
			Assert.AreEqual(originalName, storedConfiguration.JobInfo.JobName, "Expected nothing to be saved.");
			Assert.AreEqual(job.PreRollStart, GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart).ActualStartTime);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		[DataRow(false, 3, 3)]
		[DataRow(true, 3, 3)]
		[DataRow(false, 6, 3)]
		[DataRow(true, 6, 3)]
		public void SynchronizeLive_ScheduledEventAboutToBeExecutedMovedToAnotherTime_FailsWithoutSaving(bool supportsPreservingEvents, int secondsBeforeAtLoad, int secondsBeforeAtSave)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var originalTime = job.PreRollStart;
			job.Name += "_Updated";
			job.PreRollStart = originalTime.AddSeconds(1);

			var clock = new SequencedClock(originalTime.AddSeconds(-secondsBeforeAtLoad), originalTime.AddSeconds(-secondsBeforeAtSave));
			var exception = Assert.ThrowsException<NotSupportedException>(
				() => LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, clock.GetTime, supportsPreservingEvents));

			StringAssert.Contains(exception.Message, nameof(LiveEnums.EventType.PrerollStart));
			var storedConfiguration = GetLiveConfiguration(setup, job);
			var storedEvent = GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(originalName, storedConfiguration.JobInfo.JobName, "Expected nothing to be saved.");
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedEvent.EventState);
			Assert.AreEqual(originalTime, storedEvent.EventTime);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		public void SynchronizeLive_ScheduledEventAboutToBeExecutedMovedIntoThePast_LeavesItToScheduler()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var originalTime = job.PreRollStart;
			job.PreRollStart = originalTime.AddSeconds(-30);

			var clock = new SequencedClock(originalTime.AddSeconds(-3), originalTime.AddSeconds(-3));
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, clock.GetTime, supportsPreservingEvents: true);

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedEvent.EventState);
			Assert.AreEqual(originalTime, storedEvent.EventTime);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		public void SynchronizeLive_ImmediateEventWouldOvertakePendingScheduledEvent_FailsWithoutSaving()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var liveEvents = GetLiveConfiguration(setup, job).OrchestrationEvents.ToDictionary(e => e.EventType);
			var originalTime = job.PreRollStart;

			// A pre-roll without any length: the stop is changed to the same time as the start that Live still has to execute.
			job.Start = originalTime;
			job.Name += "_Updated";

			var syncTime = originalTime.AddSeconds(1);
			Assert.ThrowsException<NotSupportedException>(
				() => LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => syncTime, supportsPreservingEvents: true));

			var storedConfiguration = GetLiveConfiguration(setup, job);
			Assert.AreEqual(originalName, storedConfiguration.JobInfo.JobName, "Expected nothing to be saved.");
			Assert.AreEqual(LiveEnums.EventState.Confirmed, GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStop).EventState);
			Assert.AreEqual(0, GetTriggerCount(setup, liveEvents[LiveEnums.EventType.PrerollStop].ID));
			Assert.AreEqual(0, GetTriggerCount(setup, liveEvents[LiveEnums.EventType.PrerollStart].ID));
		}

		[TestMethod]
		[DataRow(false)]
		[DataRow(true)]
		public void SynchronizeLive_ImmediateEventAfterExecutedEvent_TriggersOnlyTheImmediateEvent(bool supportsPreservingEvents)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var liveEvents = GetLiveConfiguration(setup, job).OrchestrationEvents.ToDictionary(e => e.EventType);
			var originalTime = job.PreRollStart;
			SetOrchestrationEventState(setup, liveEvents[LiveEnums.EventType.PrerollStart].ID, LiveEnums.EventState.Completed);
			job.Start = originalTime;

			var syncTime = originalTime.AddSeconds(1);
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => syncTime, supportsPreservingEvents);

			var storedConfiguration = GetLiveConfiguration(setup, job);
			Assert.AreEqual(LiveEnums.EventState.Completed, GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart).EventState);
			Assert.AreEqual(LiveEnums.EventState.Draft, GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStop).EventState);
			Assert.AreEqual(0, GetTriggerCount(setup, liveEvents[LiveEnums.EventType.PrerollStart].ID));
			Assert.AreEqual(1, GetTriggerCount(setup, liveEvents[LiveEnums.EventType.PrerollStop].ID));
		}

		[TestMethod]
		public void SynchronizeLive_PendingScheduledEventsDue_PreservesAllWithoutTriggering()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(5), now.AddMinutes(20), now.AddMinutes(25)));
			var liveEvents = GetLiveConfiguration(setup, job).OrchestrationEvents.ToDictionary(e => e.EventType);

			var syncTime = job.PreRollStart.AddSeconds(1);
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => syncTime, supportsPreservingEvents: true);

			var storedConfiguration = GetLiveConfiguration(setup, job);
			foreach (var eventType in new[] { LiveEnums.EventType.PrerollStart, LiveEnums.EventType.PrerollStop })
			{
				Assert.AreEqual(LiveEnums.EventState.Confirmed, GetEvent(storedConfiguration, eventType).EventState);
				Assert.AreEqual(0, GetTriggerCount(setup, liveEvents[eventType].ID));
			}
		}

		[TestMethod]
		public void SynchronizeLive_OldTaskBecomesDueBeforeSave_KeepsTaskAndDoesNotHandOff()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var originalTask = GetSchedulerTaskHolding(setup, originalEvent.ID);
			var originalTime = job.PreRollStart;
			job.Name += "_Updated";
			job.PreRollStart = originalTime.AddSeconds(-30);

			// The scheduler task is 7 seconds from being due when the job is loaded, and due when it is saved.
			var clock = new SequencedClock(originalTime.AddSeconds(-7), originalTime.AddSeconds(-3));
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, clock.GetTime, supportsPreservingEvents: true);

			var storedConfiguration = GetLiveConfiguration(setup, job);
			var storedEvent = GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(job.Name, storedConfiguration.JobInfo.JobName);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedEvent.EventState);
			Assert.AreEqual(originalTime, storedEvent.EventTime);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference);
			Assert.AreEqual(originalTask.Id, GetSchedulerTaskHolding(setup, originalEvent.ID)?.Id);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		public void SynchronizeLive_OldTaskBecomesDueBeforeSaveWithoutPreservingSave_FailsWithoutSaving()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var originalTime = job.PreRollStart;
			job.Name += "_Updated";
			job.PreRollStart = originalTime.AddSeconds(-30);

			var clock = new SequencedClock(originalTime.AddSeconds(-7), originalTime.AddSeconds(-3));
			Assert.ThrowsException<NotSupportedException>(
				() => LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, clock.GetTime, supportsPreservingEvents: false));

			var storedConfiguration = GetLiveConfiguration(setup, job);
			var storedEvent = GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(originalName, storedConfiguration.JobInfo.JobName, "Expected nothing to be saved.");
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedEvent.EventState);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference);
			Assert.IsNotNull(GetSchedulerTaskHolding(setup, originalEvent.ID));
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		public void SynchronizeLive_ImmediateEventWhoseOldTaskBecomesDueBeforeSave_KeepsTaskInsteadOfDrafting()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var liveEvents = GetLiveConfiguration(setup, job).OrchestrationEvents.ToDictionary(e => e.EventType);
			var originalEvent = liveEvents[LiveEnums.EventType.PostrollStart];
			var originalTask = GetSchedulerTaskHolding(setup, originalEvent.ID);
			var originalTime = job.End;
			SetOrchestrationEventState(setup, liveEvents[LiveEnums.EventType.PrerollStart].ID, LiveEnums.EventState.Completed);
			SetOrchestrationEventState(setup, liveEvents[LiveEnums.EventType.PrerollStop].ID, LiveEnums.EventState.Completed);
			job.End = originalTime.AddSeconds(-8);

			// The post-roll start is to be triggered right away when the job is loaded, but its task is due when it is saved.
			var clock = new SequencedClock(originalTime.AddSeconds(-7), originalTime.AddSeconds(-3));
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, clock.GetTime, supportsPreservingEvents: true);

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PostrollStart);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedEvent.EventState);
			Assert.AreEqual(originalTime, storedEvent.EventTime);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference);
			Assert.AreEqual(originalTask.Id, GetSchedulerTaskHolding(setup, originalEvent.ID)?.Id);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		public void SynchronizeLive_RequestedTimeDiffersFromDueEventByLessThanASecond_LeavesEventToScheduler()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var originalTask = GetSchedulerTaskHolding(setup, originalEvent.ID);
			var originalTime = job.PreRollStart;

			// MediaOps Live stores whole seconds, so this is the occurrence that already exists.
			job.PreRollStart = originalTime.AddMilliseconds(950);

			var syncTime = originalTime.AddSeconds(-3);
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => syncTime, supportsPreservingEvents: true);

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedEvent.EventState);
			Assert.AreEqual(originalTime, storedEvent.EventTime);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference);
			Assert.AreEqual(originalTask.Id, GetSchedulerTaskHolding(setup, originalEvent.ID)?.Id);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
			Assert.AreEqual(950, job.PreRollStart.Millisecond, "Expected the time that Plan stores to be unchanged.");
		}

		[TestMethod]
		public void SynchronizeLive_RequestedTimeDiffersFromExecutedEventByLessThanASecond_DoesNotResetIt()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var originalTime = job.PreRollStart;
			SetOrchestrationEventState(setup, originalEvent.ID, LiveEnums.EventState.Completed);
			job.PreRollStart = originalTime.AddMilliseconds(950);

			// MediaOps Live may execute an event a few seconds before its time.
			var syncTime = originalTime.AddSeconds(-3);
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => syncTime, supportsPreservingEvents: true);

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Completed, storedEvent.EventState);
			Assert.AreEqual(originalTime, storedEvent.EventTime);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		[DataRow(1, true)]
		[DataRow(10, true)]
		[DataRow(10, false)]
		[DataRow(180, true)]
		public void SynchronizeLive_OverdueEventStillOwnedByOldSchedulerTask_FailsWithoutSaving(int minutesOverdue, bool supportsPreservingEvents)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var oldTime = now.AddMinutes(-minutesOverdue);
			SetOrchestrationEventTimeAndSchedulerTask(setup, originalEvent.ID, oldTime);
			var oldTask = GetSchedulerTaskHolding(setup, originalEvent.ID);
			job.Name += "_Updated";

			// The task of MediaOps Live is due, so it will not be replaced, and it would no longer execute the event at the new time.
			var exception = Assert.ThrowsException<NotSupportedException>(() => LiveJobConfigHandler.SetLiveJobConfigForJob(
				(MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents));

			StringAssert.Contains(exception.Message, nameof(LiveEnums.EventType.PrerollStart));
			var storedConfiguration = GetLiveConfiguration(setup, job);
			var storedEvent = GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(originalName, storedConfiguration.JobInfo.JobName, "Expected nothing to be saved.");
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedEvent.EventState);
			Assert.AreEqual(oldTime, storedEvent.EventTime);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference);
			Assert.AreEqual(oldTask.Id, GetSchedulerTaskHolding(setup, originalEvent.ID)?.Id);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		[DataRow(true)]
		[DataRow(false)]
		public void SynchronizeLive_OverdueEventWithoutOldSchedulerTask_SchedulesItAtTheNewTime(bool staleReference)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var oldTask = GetSchedulerTaskHolding(setup, originalEvent.ID);
			SetOrchestrationEventTime(setup, originalEvent.ID, now.AddMinutes(-10));

			if (staleReference)
			{
				// The reference is to a task that is not in the scheduler of the agent.
				SetOrchestrationEventSchedulerReference(setup, originalEvent.ID, 9999);
			}
			else
			{
				((MediaOpsPlanApi)setup.Api).CoreHelpers.Dms.GetAgent(oldTask.HandlingAgentId).Scheduler.DeleteTask(oldTask.Id);
			}

			job.PreRollStart = now.AddMinutes(6);

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: true);

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedEvent.EventState);
			Assert.AreEqual(job.PreRollStart, storedEvent.EventTime);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));

			var newTask = setup.Dms.SchedulerTasks.Single(x => x.Id == storedEvent.SchedulerReference.TaskId && x.HandlingAgentId == storedEvent.SchedulerReference.DmaId);
			Assert.AreEqual(new DateTimeOffset(job.PreRollStart.UtcDateTime), new DateTimeOffset(newTask.StartTime));
			Assert.IsTrue(GetSchedulerTasksHolding(setup, originalEvent.ID).Any(x => x.Id == newTask.Id));
		}

		[TestMethod]
		public void SynchronizeLive_EventWithOldSchedulerTaskThatIsNotDue_MovesTheTask()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			job.PreRollStart = now.AddMinutes(6);

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: true);

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var tasks = GetSchedulerTasksHolding(setup, originalEvent.ID);
			Assert.AreEqual(job.PreRollStart, storedEvent.EventTime);
			Assert.AreEqual(1, tasks.Count);
			Assert.AreEqual(storedEvent.SchedulerReference.TaskId, tasks[0].Id);
			Assert.AreEqual(new DateTimeOffset(job.PreRollStart.UtcDateTime), new DateTimeOffset(tasks[0].StartTime));
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		[DataRow(LiveEnums.EventState.Confirmed, 240, false)]
		[DataRow(LiveEnums.EventState.Confirmed, 301, false)]
		[DataRow(LiveEnums.EventState.Confirmed, 36000, false)]
		[DataRow(LiveEnums.EventState.Failed, 301, true)]
		[DataRow(LiveEnums.EventState.Failed, 36000, true)]
		public void SynchronizeLive_ImmediatePostrollStartAfterOverduePreRollStart_FollowsWhetherThePreRollIsFinished(LiveEnums.EventState preRollState, int secondsOverdue, bool expectedToBeSaved)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var syncTime = new DateTimeOffset(now);
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var liveEvents = GetLiveConfiguration(setup, job).OrchestrationEvents.ToDictionary(e => e.EventType);
			var preRollStart = liveEvents[LiveEnums.EventType.PrerollStart];
			var postRollStart = liveEvents[LiveEnums.EventType.PostrollStart];
			var overdueTime = syncTime.AddSeconds(-secondsOverdue);
			SetOrchestrationEventTime(setup, preRollStart.ID, overdueTime);
			SetOrchestrationEventState(setup, preRollStart.ID, preRollState);
			SetOrchestrationEventTime(setup, liveEvents[LiveEnums.EventType.PrerollStop].ID, syncTime.AddSeconds(-30));
			SetOrchestrationEventState(setup, liveEvents[LiveEnums.EventType.PrerollStop].ID, LiveEnums.EventState.Completed);
			job.PreRollStart = overdueTime;
			job.Start = syncTime.AddSeconds(-30);
			job.End = syncTime.AddSeconds(-20);
			job.Name += "_Updated";

			// How long the pre-roll start is overdue does not show that its callback cannot still execute it, so only a finished
			// state lets the post-roll start overtake it.
			void Synchronize() => LiveJobConfigHandler.SetLiveJobConfigForJob(
				(MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => syncTime, supportsPreservingEvents: true);

			var storedConfiguration = default(LiveOrchestration.OrchestrationJobConfiguration);
			if (expectedToBeSaved)
			{
				Synchronize();
				storedConfiguration = GetLiveConfiguration(setup, job);
				Assert.AreEqual(job.Name, storedConfiguration.JobInfo.JobName);
				Assert.AreEqual(LiveEnums.EventState.Draft, GetEvent(storedConfiguration, LiveEnums.EventType.PostrollStart).EventState);
				Assert.AreEqual(1, GetTriggerCount(setup, postRollStart.ID));
			}
			else
			{
				Assert.ThrowsException<NotSupportedException>(Synchronize);
				storedConfiguration = GetLiveConfiguration(setup, job);
				Assert.AreEqual(originalName, storedConfiguration.JobInfo.JobName, "Expected nothing to be saved.");
				Assert.AreEqual(LiveEnums.EventState.Confirmed, GetEvent(storedConfiguration, LiveEnums.EventType.PostrollStart).EventState);
				Assert.AreEqual(0, GetTriggerCount(setup, postRollStart.ID));
			}

			// The pre-roll start is left as it was either way: it is never executed again or rewritten.
			var storedPreRollStart = GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(preRollState, storedPreRollStart.EventState);
			Assert.AreEqual(overdueTime, storedPreRollStart.EventTime);
			Assert.AreEqual(preRollStart.SchedulerReference, storedPreRollStart.SchedulerReference);
			Assert.AreEqual(0, GetTriggerCount(setup, preRollStart.ID));
		}

		[TestMethod]
		public void SynchronizeLive_ChangedEventsOldTaskIsDueForMediaOpsLiveOnly_ReportsPartialSaveForScheduledEvent()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var oldTime = now.AddSeconds(3);
			SetOrchestrationEventTimeAndSchedulerTask(setup, originalEvent.ID, oldTime);
			var oldTask = GetSchedulerTaskHolding(setup, originalEvent.ID);
			job.PreRollStart = now.AddMinutes(6);

			// MediaOps Live uses its own clock when saving: the task is not due at the time that Plan decides, but it is for MediaOps Live.
			var exception = Assert.ThrowsException<InvalidOperationException>(() => LiveJobConfigHandler.SetLiveJobConfigForJob(
				(MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow.AddSeconds(-10), supportsPreservingEvents: true));

			StringAssert.Contains(exception.Message, nameof(LiveEnums.EventType.PrerollStart));
			StringAssert.Contains(exception.Message, "partially");
			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference, "Expected MediaOps Live to have kept the old task.");
			Assert.AreEqual(oldTask.Id, GetSchedulerTaskHolding(setup, originalEvent.ID)?.Id);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		public void SynchronizeLive_ImmediateEventWhoseOldTaskIsDueForMediaOpsLiveOnly_ReportsPartialSaveAndDispatchesNothing()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var liveEvents = GetLiveConfiguration(setup, job).OrchestrationEvents.ToDictionary(e => e.EventType);
			var originalEvent = liveEvents[LiveEnums.EventType.PostrollStart];
			SetOrchestrationEventState(setup, liveEvents[LiveEnums.EventType.PrerollStart].ID, LiveEnums.EventState.Completed);
			SetOrchestrationEventState(setup, liveEvents[LiveEnums.EventType.PrerollStop].ID, LiveEnums.EventState.Completed);
			SetOrchestrationEventTimeAndSchedulerTask(setup, originalEvent.ID, now.AddSeconds(3));
			var oldTask = GetSchedulerTaskHolding(setup, originalEvent.ID);
			job.PreRollStart = now.AddSeconds(-60);
			job.Start = now.AddSeconds(-30);
			job.End = now.AddSeconds(-8);

			// The post-roll start is triggered right away according to the clock of Plan, but MediaOps Live finds its task due while saving.
			var exception = Assert.ThrowsException<InvalidOperationException>(() => LiveJobConfigHandler.SetLiveJobConfigForJob(
				(MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow.AddSeconds(-10), supportsPreservingEvents: true));

			StringAssert.Contains(exception.Message, nameof(LiveEnums.EventType.PostrollStart));
			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PostrollStart);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference, "Expected MediaOps Live to have kept the old task.");
			Assert.AreEqual(oldTask.Id, GetSchedulerTaskHolding(setup, originalEvent.ID)?.Id);
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		[DataRow(true)]
		[DataRow(false)]
		public void SynchronizeLive_FailedEventRetainingItsDueTaskMovedToTheFuture_FailsWithoutSaving(bool supportsPreservingEvents)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var oldTime = now.AddMinutes(-10);
			SetOrchestrationEventTimeAndSchedulerTask(setup, originalEvent.ID, oldTime);
			SetOrchestrationEventState(setup, originalEvent.ID, LiveEnums.EventState.Failed);
			var oldTask = GetSchedulerTaskHolding(setup, originalEvent.ID);
			job.Name += "_Updated";
			job.PreRollStart = now.AddMinutes(6);

			Assert.ThrowsException<NotSupportedException>(() => LiveJobConfigHandler.SetLiveJobConfigForJob(
				(MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents));

			var storedConfiguration = GetLiveConfiguration(setup, job);
			var storedEvent = GetEvent(storedConfiguration, LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(originalName, storedConfiguration.JobInfo.JobName, "Expected nothing to be saved.");
			Assert.AreEqual(LiveEnums.EventState.Failed, storedEvent.EventState);
			Assert.AreEqual(oldTime, storedEvent.EventTime);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference);
			Assert.AreEqual(oldTask.Id, GetSchedulerTaskHolding(setup, originalEvent.ID)?.Id);
		}

		[TestMethod]
		public void SynchronizeLive_FailedEventWithoutItsOldTaskMovedToTheFuture_SchedulesItAgain()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var oldTask = GetSchedulerTaskHolding(setup, originalEvent.ID);
			SetOrchestrationEventTime(setup, originalEvent.ID, now.AddMinutes(-10));
			SetOrchestrationEventState(setup, originalEvent.ID, LiveEnums.EventState.Failed);
			((MediaOpsPlanApi)setup.Api).CoreHelpers.Dms.GetAgent(oldTask.HandlingAgentId).Scheduler.DeleteTask(oldTask.Id);
			job.PreRollStart = now.AddMinutes(6);

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: true);

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedEvent.EventState);
			Assert.AreEqual(job.PreRollStart, storedEvent.EventTime);
			var tasks = GetSchedulerTasksHolding(setup, originalEvent.ID);
			Assert.AreEqual(1, tasks.Count);
			Assert.AreEqual(storedEvent.SchedulerReference.TaskId, tasks[0].Id);
			Assert.AreEqual(new DateTimeOffset(job.PreRollStart.UtcDateTime), new DateTimeOffset(tasks[0].StartTime));
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		[TestMethod]
		[DataRow(true)]
		[DataRow(false)]
		public void SynchronizeLive_StaleReferenceWhileIdOnlyCallbackStillListsTheEvent_FailsWithoutSaving(bool supportsPreservingEvents)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalName = job.Name;
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var oldTask = GetSchedulerTaskHolding(setup, originalEvent.ID);
			MakeSchedulerTaskIdOnly(setup, oldTask);
			SetOrchestrationEventSchedulerReference(setup, originalEvent.ID, 9999);
			job.Name += "_Updated";
			job.PreRollStart = now.AddMinutes(6);

			// The callback would execute whatever the event is by then, so the replacement could be executed early or removed.
			Assert.ThrowsException<NotSupportedException>(() => LiveJobConfigHandler.SetLiveJobConfigForJob(
				(MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents));

			var storedConfiguration = GetLiveConfiguration(setup, job);
			Assert.AreEqual(originalName, storedConfiguration.JobInfo.JobName, "Expected nothing to be saved.");
			Assert.AreEqual(1, GetSchedulerTasksHolding(setup, originalEvent.ID).Count);
			Assert.AreEqual(oldTask.Id, GetSchedulerTaskHolding(setup, originalEvent.ID)?.Id);
		}

		[TestMethod]
		public void SynchronizeLive_IdOnlyCallbackThatTheEventReferencesAndIsNotDue_MovesTheEvent()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			MakeSchedulerTaskIdOnly(setup, GetSchedulerTaskHolding(setup, originalEvent.ID));
			job.PreRollStart = now.AddMinutes(6);

			// MediaOps Live removes the event from the callback that it references, so the old callback does not hold the event back.
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: true);

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			var tasks = GetSchedulerTasksHolding(setup, originalEvent.ID);
			Assert.AreEqual(job.PreRollStart, storedEvent.EventTime);
			Assert.AreEqual(1, tasks.Count);
			Assert.AreEqual(storedEvent.SchedulerReference.TaskId, tasks[0].Id);
			Assert.AreEqual(new DateTimeOffset(job.PreRollStart.UtcDateTime), new DateTimeOffset(tasks[0].StartTime));
		}

		[TestMethod]
		[DataRow(true)]
		[DataRow(false)]
		public void SynchronizeLive_ReferencedTaskThatIsNotAnOrchestrationEventTask_DoesNotHoldTheEventBack(bool differentScript)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			SetOrchestrationEventTimeAndSchedulerTask(setup, originalEvent.ID, now.AddMinutes(-10));
			var unrelatedTask = GetSchedulerTaskHolding(setup, originalEvent.ID);

			// The scheduler entry that the event references is overdue and has the same ID, but it is a task of something else.
			ChangeSchedulerTask(setup, unrelatedTask, (builder, action) =>
			{
				if (differentScript)
				{
					builder.WithActions(new[] { DmsSchedulerActionBuilders.CreateScriptAction(action).WithScriptName("Another Script").Build() });
				}
				else
				{
					builder.WithDescription("Another task");
				}
			});

			job.PreRollStart = now.AddMinutes(6);

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, () => DateTimeOffset.UtcNow, supportsPreservingEvents: true);

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(job.PreRollStart, storedEvent.EventTime);
			Assert.AreNotEqual(unrelatedTask.Id, storedEvent.SchedulerReference.TaskId);
			Assert.IsTrue(setup.Dms.SchedulerTasks.Any(x => x.Id == unrelatedTask.Id), "Expected the unrelated task to be left alone.");
			var newTask = setup.Dms.SchedulerTasks.Single(x => x.Id == storedEvent.SchedulerReference.TaskId && x.HandlingAgentId == storedEvent.SchedulerReference.DmaId);
			Assert.AreEqual(new DateTimeOffset(job.PreRollStart.UtcDateTime), new DateTimeOffset(newTask.StartTime));
			Assert.IsTrue(GetSchedulerTasksHolding(setup, originalEvent.ID).Any(x => x.Id == newTask.Id));
			Assert.AreEqual(0, GetTriggerCount(setup, originalEvent.ID));
		}

		private sealed class TestSetup
		{
			public TestSetup(SimulatedDms dms, IConnection connection, IMediaOpsPlanApi api, IMediaOpsLiveApi liveApi, ResourceManagerHelper resourceManagerHelper, ErrorCollectingLogger logger)
			{
				Dms = dms;
				Connection = connection;
				Api = api;
				LiveApi = liveApi;
				ResourceManagerHelper = resourceManagerHelper;
				Logger = logger;
			}

			public SimulatedDms Dms { get; }

			public IConnection Connection { get; }

			public IMediaOpsPlanApi Api { get; }

			public IMediaOpsLiveApi LiveApi { get; }

			public ResourceManagerHelper ResourceManagerHelper { get; }

			public ErrorCollectingLogger Logger { get; }
		}

		private sealed class ErrorCollectingLogger : ILogger
		{
			public List<string> Errors { get; } = new List<string>();

			public void Debug(object callerInstance, string message, object[]? args = null, string methodName = "")
			{
			}

			public void Debug(string message)
			{
			}

			public void Error(object callerInstance, string message, object[]? args = null, string methodName = "")
			{
				Errors.Add(message);
			}

			public void Error(string message)
			{
				Errors.Add(message);
			}

			public void Information(object callerInstance, string message, object[]? args = null, string methodName = "")
			{
			}

			public void Information(string message)
			{
			}

			public void Warning(object callerInstance, string message, object[]? args = null, string methodName = "")
			{
			}

			public void Warning(string message)
			{
			}
		}
	}
}
