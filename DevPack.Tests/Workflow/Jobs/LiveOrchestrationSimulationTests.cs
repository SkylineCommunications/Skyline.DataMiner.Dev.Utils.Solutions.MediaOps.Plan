namespace RT_MediaOps.Plan.Workflow.Jobs
{
	using System;
	using System.Collections.Generic;
	using System.Linq;
	using System.Threading;

	using RT_MediaOps.Plan.Extensions;
	using RT_MediaOps.Plan.Simulation;

	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel.CustomMessages;
	using Skyline.DataMiner.Net.ManagerStore;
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

		private static readonly string ResourceDefinitionId =
			Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Definitions.Resource.Id.ToString();

		// The MediaOps Live storage model is internal, so the event state is addressed by its DOM identifiers.
		private static readonly SectionDefinitionID OrchestrationEventInfoSectionId =
			new SectionDefinitionID(new Guid("43b3a199-8d6d-4cc9-ac63-3504f50e5ee5")) { ModuleId = OrchestrationModuleId };

		private static readonly FieldDescriptorID OrchestrationEventStateFieldId =
			new FieldDescriptorID(new Guid("2d7ececb-585e-4786-8a89-329486b59f92"));

		private static readonly FieldDescriptorID OrchestrationEventActualStartTimeFieldId =
			new FieldDescriptorID(new Guid("b344ff54-e25e-4bac-9d4f-9c8f241e9572"));

		private static readonly FieldDescriptorID OrchestrationEventTimeFieldId =
			new FieldDescriptorID(new Guid("184b3213-2839-472a-8438-84797fcc2e3b"));

		private static readonly TimeSpan NowTolerance = TimeSpan.FromSeconds(60);

		private static TestSetup CreateSetup()
		{
			return CreateSetup(out _);
		}

		private static TestSetup CreateSetup(out CountingConnection planConnection)
		{
			var dms = MediaOpsPlanSimulation.Create(installMediaOpsLive: true);
			dms.AddScript(OrchestrationScriptName, MediaOpsPlanSimulation.OrchestrationScriptFolder);

			var connection = dms.CreateConnection();

			var logger = new ErrorCollectingLogger();
			planConnection = new CountingConnection(connection);
			var api = planConnection.GetMediaOpsPlanApi();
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

		private static Dictionary<LiveEnums.EventType, LiveOrchestration.OrchestrationEventConfiguration> GetConfirmedEventsOfHealthyConfiguration(TestSetup setup, Job job)
		{
			// Guards the tests that expect nothing to be triggered: without scheduled events they would pass vacuously.
			var liveConfiguration = GetLiveConfiguration(setup, job);
			Assert.IsNotNull(liveConfiguration, "Expected an orchestration configuration for the confirmed job.");
			Assert.AreEqual(4, liveConfiguration.OrchestrationEvents.Count, "Expected the four orchestration events of the confirmed job.");

			var events = liveConfiguration.OrchestrationEvents.ToDictionary(x => x.EventType);
			foreach (var eventType in new[] { LiveEnums.EventType.PrerollStart, LiveEnums.EventType.PrerollStop, LiveEnums.EventType.PostrollStart, LiveEnums.EventType.PostrollStop })
			{
				Assert.IsTrue(events.TryGetValue(eventType, out var liveEvent), $"Expected an orchestration event of type {eventType}.");
				Assert.AreEqual(LiveEnums.EventState.Confirmed, liveEvent.EventState, $"Expected the {eventType} event to be scheduled.");
			}

			return events;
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

		private static Job CreateRunningJob(TestSetup setup, bool hasPostRoll)
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			return MakeRunning(setup, Confirm(setup, CreateJob(
				setup,
				preRollStart: currentTime.AddMinutes(-10),
				start: currentTime.AddMinutes(-5),
				end: currentTime.AddMinutes(20),
				postRollEnd: currentTime.AddMinutes(hasPostRoll ? 25 : 20))));
		}

		// Runs the action once, while the stop saves the job: after it captured its time, before it reads MediaOps Live.
		private static void OnJobSave(CountingConnection planConnection, Action action)
		{
			planConnection.FailNextMessageWhen = message =>
			{
				if (message is ManagerStoreBulkCreateOrUpdateRequest<DomInstance> write && write.ModuleId == "(slc)workflow")
				{
					planConnection.FailNextMessageWhen = null;
					action();
				}

				return false;
			};
		}

		// Mirrors MediaOps Live recording the actual start when it begins executing the pre-roll stop event.
		private static DateTimeOffset StartPreRollStopNow(TestSetup setup, Job job)
		{
			// MediaOps Live stores whole seconds and validates against the system clock, so wait for the first second after
			// the one of the stop.
			var nextSecond = TruncateToSecond(DateTimeOffset.UtcNow).AddSeconds(1);
			SpinWait.SpinUntil(() => DateTimeOffset.UtcNow >= nextSecond);

			var actualStart = TruncateToSecond(DateTimeOffset.UtcNow);
			StartPreRollStop(setup, job, actualStart);

			return actualStart;
		}

		private static void StartPreRollStop(TestSetup setup, Job job, DateTimeOffset actualStart)
		{
			var preRollStopId = GetStoredEvents(setup, job)[LiveEnums.EventType.PrerollStop].ID;
			SetOrchestrationEventState(setup, preRollStopId, LiveEnums.EventState.Completed);
			SetOrchestrationEventActualStartTime(setup, preRollStopId, actualStart);
		}

		private static Dictionary<LiveEnums.EventType, LiveOrchestration.OrchestrationEventConfiguration> GetStoredEvents(TestSetup setup, Job job)
		{
			return setup.LiveApi.Orchestration.GetOrchestrationJobConfiguration(job.Id.ToString())
				.OrchestrationEvents.ToDictionary(x => x.EventType);
		}

		// Runs the action once, before the first read of the DOM module, optionally limited to one DOM definition.
		private static void OnRead(CountingConnection planConnection, string moduleId, string? definitionId, Action action)
		{
			planConnection.FailNextMessageWhen = message =>
			{
				var (readModuleId, filter) = message switch
				{
					ManagerStoreReadRequest<DomInstance> read => (read.ModuleId, read.Query?.Filter?.ToString()),
					ManagerStoreStartPagingRequest<DomInstance> paging => (paging.ModuleId, paging.Filter?.Filter?.ToString()),
					_ => (null, null),
				};

				if (readModuleId == moduleId && (definitionId == null || filter?.IndexOf(definitionId, StringComparison.OrdinalIgnoreCase) >= 0))
				{
					planConnection.FailNextMessageWhen = null;
					action();
				}

				return false;
			};
		}

		private static void SynchronizeWithLive(TestSetup setup, Job job, DateTimeOffset currentTime, LiveStopOrderCorrection stopOrderCorrection)
		{
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Running, null, currentTime, stopOrderCorrection);
		}

		private static ReservationInstance GetReservation(TestSetup setup, Guid jobId)
		{
			return setup.ResourceManagerHelper.GetReservationInstances(
				ReservationInstanceExposers.Properties.StringField("Job ID").Equal(Convert.ToString(jobId))).Single();
		}

		private static DateTimeOffset TruncateToSecond(DateTimeOffset time)
		{
			return time.AddTicks(-(time.Ticks % TimeSpan.TicksPerSecond));
		}


		private static void AssertTriggeredOnce(TestSetup setup, LiveOrchestration.OrchestrationEventConfiguration liveEvent, DateTimeOffset expectedTime)
		{
			Assert.AreEqual(expectedTime, liveEvent.EventTime, $"Unexpected time of the {liveEvent.EventType} event.");
			Assert.AreEqual(expectedTime, liveEvent.ActualStartTime, $"Expected the {liveEvent.EventType} event to be handed off at its own time.");
			Assert.AreEqual(LiveEnums.EventState.Draft, liveEvent.EventState);
			Assert.IsNull(liveEvent.SchedulerReference, $"Expected the {liveEvent.EventType} event not to be scheduled as well.");
			Assert.AreEqual(1, GetTriggerCount(setup, liveEvent.ID), $"Expected the {liveEvent.EventType} event to be triggered exactly once.");
		}

		private static void AssertOrderRejectedWithoutChanges(TestSetup setup, Job stoppedJob, Dictionary<LiveEnums.EventType, LiveOrchestration.OrchestrationEventConfiguration> before)
		{
			Assert.AreEqual(1, setup.Logger.Errors.Count, String.Join(Environment.NewLine, setup.Logger.Errors));
			StringAssert.Contains(setup.Logger.Errors[0], $"Failed to synchronize orchestration events for job {stoppedJob.Id}");
			StringAssert.Contains(setup.Logger.Errors[0], "can not be scheduled before an event of type");
			Assert.IsFalse(setup.Logger.Informations.Any(x => x.Contains("Moved the orchestration events")));
			AssertEndEventsUnchanged(setup, stoppedJob, before);
		}

		private static void AssertEndEventsUnchanged(TestSetup setup, Job job, Dictionary<LiveEnums.EventType, LiveOrchestration.OrchestrationEventConfiguration> before)
		{
			var after = GetStoredEvents(setup, job);
			foreach (var eventType in new[] { LiveEnums.EventType.PostrollStart, LiveEnums.EventType.PostrollStop })
			{
				Assert.AreEqual(before[eventType].EventTime, after[eventType].EventTime);
				Assert.AreEqual(before[eventType].ActualStartTime, after[eventType].ActualStartTime);
				Assert.AreEqual(before[eventType].EventState, after[eventType].EventState);
				Assert.AreEqual(before[eventType].SchedulerReference, after[eventType].SchedulerReference);
				Assert.AreEqual(0, GetTriggerCount(setup, after[eventType].ID), $"Expected the {eventType} event not to be triggered.");
			}
		}

		private static string Describe(Job job, Dictionary<LiveEnums.EventType, LiveOrchestration.OrchestrationEventConfiguration> events)
		{
			var requestedTimes = $"Job: PreRollStart={job.PreRollStart:O}, Start={job.Start:O}, End={job.End:O}, PostRollEnd={job.PostRollEnd:O}";
			var storedTimes = events.Values.OrderBy(x => x.EventType)
				.Select(x => $"{x.EventType}: scheduled={x.EventTime:O}, actual={x.ActualStartTime:O}, state={x.EventState}");

			return String.Join(Environment.NewLine, new[] { requestedTimes }.Concat(storedTimes));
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

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, runningJob, JobState.Completed, null, DateTimeOffset.UtcNow);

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
			var eventId = GetConfirmedEventsOfHealthyConfiguration(setup, job)[LiveEnums.EventType.PrerollStart].ID;
			var scheduledTime = now.AddMinutes(-10);
			SetOrchestrationEventTime(setup, eventId, scheduledTime);
			if (failed)
			{
				SetOrchestrationEventState(setup, eventId, LiveEnums.EventState.Failed);
			}

			var originalEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			job.PreRollStart = now.AddMinutes(-1);
			job.Name += "_Updated";

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, DateTimeOffset.UtcNow);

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
			var liveEvents = GetConfirmedEventsOfHealthyConfiguration(setup, job);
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
			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Running, null, DateTimeOffset.UtcNow);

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
			var eventId = GetConfirmedEventsOfHealthyConfiguration(setup, job)[LiveEnums.EventType.PrerollStart].ID;
			SetOrchestrationEventTime(setup, eventId, now.AddMinutes(-10));
			job.PreRollStart = now.AddMinutes(35);
			job.Start = now.AddMinutes(40);
			job.End = now.AddMinutes(50);
			job.PostRollEnd = now.AddMinutes(55);

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, DateTimeOffset.UtcNow);

			var stored = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, stored.EventState);
			Assert.AreEqual(job.PreRollStart, stored.EventTime);
			Assert.IsNotNull(stored.SchedulerReference);
			Assert.AreEqual(0, GetTriggerCount(setup, eventId));
		}

		[TestMethod]
		[DataRow(3, 2)]
		[DataRow(5, 2)]
		[DataRow(8, -2)]
		public void SynchronizeLive_RescheduleInsideLiveCutoff_HandsOffChangedOccurrenceOnce(int secondsAheadAtPlanning, int secondsAheadAtSave)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var eventId = GetConfirmedEventsOfHealthyConfiguration(setup, job)[LiveEnums.EventType.PrerollStart].ID;
			SetOrchestrationEventTime(setup, eventId, now.AddMinutes(-10));
			// Put the changed start and an unchanged stop at the same instant. Live reads its own clock
			// at save time, after Plan's snapshot; neither a sleep nor a lucky subsecond rounding is needed.
			var eventTime = DateTime.UtcNow.RoundToNextSecond().AddSeconds(secondsAheadAtSave);
			var planningTime = eventTime.AddSeconds(-secondsAheadAtPlanning);
			var unchangedStop = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStop);
			SetOrchestrationEventTime(setup, unchangedStop.ID, eventTime);
			job.PreRollStart = job.Start = eventTime;

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, planningTime);

			var stored = GetLiveConfiguration(setup, job);
			Assert.AreEqual(job.PreRollStart, GetEvent(stored, LiveEnums.EventType.PrerollStart).EventTime);
			Assert.AreEqual(1, GetTriggerCount(setup, eventId));
			Assert.AreEqual(LiveEnums.EventState.Confirmed, GetEvent(stored, LiveEnums.EventType.PrerollStop).EventState);
			Assert.AreEqual(unchangedStop.SchedulerReference, GetEvent(stored, LiveEnums.EventType.PrerollStop).SchedulerReference);

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, planningTime);
			Assert.AreEqual(1, GetTriggerCount(setup, eventId), "Repeating synchronization must not hand off the same occurrence twice.");
			Assert.AreEqual(0, GetTriggerCount(setup, unchangedStop.ID), "The unchanged occurrence belongs to the scheduler.");
		}

		[TestMethod]
		[DataRow(3, 2)]
		[DataRow(5, 2)]
		[DataRow(8, -2)]
		public void SynchronizeLive_FirstSaveCrossesLiveCutoff_HandsOffNewOccurrencesOnce(int secondsAheadAtPlanning, int secondsAheadAtSave)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25));
			Assert.AreEqual(0, setup.LiveApi.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(job.Id.ToString()).OrchestrationEvents.Count, "Expected no existing Live configuration.");

			// Live reads its own clock at save time, after Plan's snapshot, so the pre-roll events cross the cutoff
			// while the later events stay scheduled.
			var eventTime = DateTime.UtcNow.RoundToNextSecond().AddSeconds(secondsAheadAtSave);
			var planningTime = eventTime.AddSeconds(-secondsAheadAtPlanning);
			job.PreRollStart = job.Start = eventTime;

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, planningTime);

			var stored = GetLiveConfiguration(setup, job);
			Assert.AreEqual(4, stored.OrchestrationEvents.Count, "Expected the four orchestration events of the job.");
			var preRollStart = GetEvent(stored, LiveEnums.EventType.PrerollStart);
			var preRollStop = GetEvent(stored, LiveEnums.EventType.PrerollStop);
			Assert.AreEqual(eventTime, preRollStart.EventTime?.UtcDateTime);
			Assert.AreEqual(eventTime, preRollStop.EventTime?.UtcDateTime);
			Assert.AreEqual(1, GetTriggerCount(setup, preRollStart.ID));
			Assert.AreEqual(1, GetTriggerCount(setup, preRollStop.ID));
			foreach (var eventType in new[] { LiveEnums.EventType.PostrollStart, LiveEnums.EventType.PostrollStop })
			{
				var laterEvent = GetEvent(stored, eventType);
				Assert.AreEqual(LiveEnums.EventState.Confirmed, laterEvent.EventState);
				Assert.IsNotNull(laterEvent.SchedulerReference);
				Assert.AreEqual(0, GetTriggerCount(setup, laterEvent.ID));
			}

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, planningTime);

			var repeated = GetLiveConfiguration(setup, job);
			CollectionAssert.AreEquivalent(stored.OrchestrationEvents.Select(x => x.ID).ToList(), repeated.OrchestrationEvents.Select(x => x.ID).ToList());
			Assert.AreEqual(1, GetTriggerCount(setup, preRollStart.ID), "Repeating synchronization must not hand off the same occurrence twice.");
			Assert.AreEqual(1, GetTriggerCount(setup, preRollStop.ID), "Repeating synchronization must not hand off the same occurrence twice.");
			Assert.AreEqual(0, GetTriggerCount(setup, GetEvent(repeated, LiveEnums.EventType.PostrollStart).ID));
			Assert.AreEqual(0, GetTriggerCount(setup, GetEvent(repeated, LiveEnums.EventType.PostrollStop).ID));
		}

		[TestMethod]
		public void AddLockManagerElement_ExplicitAddressInUse_Throws()
		{
			var dms = MediaOpsPlanSimulation.Create();
			dms.AddLockManagerElement("A", 1, 900);

			Assert.ThrowsException<ArgumentException>(() => dms.AddLockManagerElement("B", 1, 900));
			dms.AddLockManagerElement("B", 2, 900);
		}

		[TestMethod]
		public void SynchronizeLive_ScheduledEventWithinImmediateThreshold_LeavesItToScheduler()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(5), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(25)));
			var originalEvent = GetConfirmedEventsOfHealthyConfiguration(setup, job)[LiveEnums.EventType.PrerollStart];

			LiveJobConfigHandler.SetLiveJobConfigForJob((MediaOpsPlanApi)setup.Api, job, JobState.Confirmed, null, job.PreRollStart.AddSeconds(-3));

			var storedEvent = GetEvent(GetLiveConfiguration(setup, job), LiveEnums.EventType.PrerollStart);
			Assert.AreEqual(LiveEnums.EventState.Confirmed, storedEvent.EventState);
			Assert.AreEqual(originalEvent.SchedulerReference, storedEvent.SchedulerReference);
			Assert.AreEqual(0, GetTriggerCount(setup, storedEvent.ID));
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
			GetConfirmedEventsOfHealthyConfiguration(setup, job);
			var before = GetTriggeredEventIds(setup).ToArray();
			SetInterruptedReservationTimeRange(setup, job.Id, now.AddMinutes(startMinutes), now.AddMinutes(stopMinutes));

			var result = setup.Api.Jobs.SynchronizeStateWithResult([job.Id]).Single();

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

			var error = Assert.ThrowsException<JobStateSynchronizationException>(() => setup.Api.Jobs.SynchronizeState(job.Id));

			Assert.IsTrue(error.Result.TraceDataPerItem[job.Id].ErrorData.OfType<JobInvalidStateError>().Any());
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

			var error = Assert.ThrowsException<JobStateSynchronizationException>(() => setup.Api.Jobs.SynchronizeState(job.Id));

			Assert.IsTrue(error.Result.TraceDataPerItem[job.Id].ErrorData.OfType<JobReservationNotFoundError>().Any());
			Assert.AreEqual(JobState.Confirmed, setup.Api.Jobs.Read(job.Id).State);
			Assert.AreEqual(0, GetTriggeredEventIds(setup).Count);
		}

		[TestMethod]
		public void SynchronizeState_DuplicateReservationsWithConflictingStatuses_ReportsFailureWithoutChangingTheJob()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(10), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(20)));
			SetReservationStatus(setup, job.Id, ReservationStatus.Confirmed);
			var original = setup.ResourceManagerHelper.GetReservationInstances(
				ReservationInstanceExposers.Properties.StringField("Job ID").Equal(Convert.ToString(job.Id))).Single();

			// Without a resource, so that the duplicate is accepted next to the original reservation.
			var duplicate = new ReservationInstance(new Skyline.DataMiner.Net.Time.TimeRangeUtc(original.TimeRange.Start, original.TimeRange.Stop))
			{
				ID = Guid.NewGuid(),
				Name = $"{original.Name}_Duplicate",
				Status = ReservationStatus.Ended,
			};
			duplicate.Properties.AddOrUpdate("Job ID", Convert.ToString(job.Id));
			setup.ResourceManagerHelper.AddOrUpdateReservationInstances(duplicate);

			var reservations = setup.ResourceManagerHelper.GetReservationInstances(
				ReservationInstanceExposers.Properties.StringField("Job ID").Equal(Convert.ToString(job.Id)));
			Assert.AreEqual(2, reservations.Count(), "Expected two core reservations for the job.");
			Assert.AreEqual(1, reservations.Count(x => x.Status == ReservationStatus.Confirmed));
			Assert.AreEqual(1, reservations.Count(x => x.Status == ReservationStatus.Ended));

			var storedBefore = setup.Api.Jobs.Read(job.Id);
			var eventStatesBefore = GetConfirmedEventsOfHealthyConfiguration(setup, job).ToDictionary(x => x.Key, x => (x.Value.ID, x.Value.EventState, x.Value.EventTime));

			var error = Assert.ThrowsException<JobStateSynchronizationException>(() => setup.Api.Jobs.SynchronizeState(job.Id));

			Assert.IsTrue(error.Result.TraceDataPerItem[job.Id].ErrorData.OfType<JobReservationNotFoundError>().Any(), "Expected a typed failure about the reservations of the job.");
			var storedAfter = setup.Api.Jobs.Read(job.Id);
			Assert.AreEqual(JobState.Confirmed, storedAfter.State);
			Assert.AreEqual(storedBefore.Name, storedAfter.Name);
			Assert.AreEqual(storedBefore.Start, storedAfter.Start);
			Assert.AreEqual(storedBefore.End, storedAfter.End);
			CollectionAssert.AreEquivalent(
				eventStatesBefore.ToList(),
				GetConfirmedEventsOfHealthyConfiguration(setup, job).ToDictionary(x => x.Key, x => (x.Value.ID, x.Value.EventState, x.Value.EventTime)).ToList(),
				"Expected the orchestration of the job to be untouched.");
			Assert.AreEqual(0, GetTriggeredEventIds(setup).Count, "Recovery must not execute orchestration.");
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

		[DataRow(true)]
		[DataRow(false)]
		[TestMethod]
		public void SynchronizeState_JobsChangeWhileAnEarlierJobIsSynchronized_UsesTheStateReadUnderLock(bool withResult)
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var first = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ongoing);
			var confirmed = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ongoing);
			var draft = CreateJob(setup, now.AddMinutes(10), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(20));
			var connection = new CountingConnection(setup.Dms.CreateConnection());
			var api = connection.GetMediaOpsPlanApi();
			var changed = false;
			connection.FailNextMessageWhen = message =>
			{
				// Another client changes the other jobs after the shared read, while the first job is locked.
				if (!changed && IsReadOfOnlyJob(message, first.Id, draft.Id))
				{
					changed = true;
					setup.Api.Jobs.SynchronizeState(confirmed.Id);
					Confirm(setup, draft);
					SetReservationStatus(setup, draft.Id, ReservationStatus.Ongoing);
				}

				return false;
			};
			Guid[] ids = [first.Id, confirmed.Id, draft.Id];

			if (withResult)
			{
				var results = api.Jobs.SynchronizeStateWithResult(ids);

				CollectionAssert.AreEqual(new[] { JobState.Confirmed, JobState.Running, JobState.Confirmed }, results.Select(x => x.PreviousState).ToArray());
				CollectionAssert.AreEqual(new[] { true, false, true }, results.Select(x => x.Changed).ToArray());
			}
			else
			{
				var jobs = api.Jobs.SynchronizeState(ids);

				Assert.IsTrue(jobs.All(x => x.State == JobState.Running), "Expected every job to be read again under its own lock.");
			}

			Assert.IsTrue(changed);
			Assert.IsTrue(ids.All(x => setup.Api.Jobs.Read(x).State == JobState.Running));
			Assert.AreEqual(0, GetTriggeredEventIds(setup).Count, "Recovery must not execute orchestration.");
		}

		[TestMethod]
		public void SynchronizeStateWithResult_MultipleJobs_ReturnsOneResultPerJobInInputOrder()
		{
			var setup = CreateSetup();
			var completed = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ended);
			var unchanged = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Confirmed);
			var running = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ongoing);

			var results = setup.Api.Jobs.SynchronizeStateWithResult([running.Id, completed.Id, running.Id, unchanged.Id]).ToList();

			CollectionAssert.AreEqual(new[] { running.Id, completed.Id, unchanged.Id }, results.Select(x => x.Job.Id).ToArray());
			CollectionAssert.AreEqual(new[] { JobState.Running, JobState.Completed, JobState.Confirmed }, results.Select(x => x.Job.State).ToArray());
			CollectionAssert.AreEqual(new[] { true, true, false }, results.Select(x => x.Changed).ToArray());
			Assert.IsTrue(results.All(x => x.PreviousState == JobState.Confirmed));
			CollectionAssert.AreEqual(
				new[] { JobState.Running, JobState.Completed, JobState.Confirmed },
				results.Select(x => setup.Api.Jobs.Read(x.Job.Id).State).ToArray());
			Assert.AreEqual(0, GetTriggeredEventIds(setup).Count, "Recovery must not execute orchestration.");
		}

		[TestMethod]
		public void SynchronizeState_MultipleJobs_ReadsEachJobUnderItsLockAfterOneSharedQuery()
		{
			var setup = CreateSetup();
			var now = DateTime.UtcNow.RoundToNextSecond();
			var ids = Enumerable.Range(0, 3)
				.Select(_ => CreateJob(setup, now.AddMinutes(10), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(20)).Id)
				.ToList();
			var connection = new CountingConnection(setup.Dms.CreateConnection());
			var api = connection.GetMediaOpsPlanApi();
			var readIds = new List<List<Guid>>();
			connection.FailNextMessageWhen = message =>
			{
				var filter = GetDomReadFilter(message);
				if (ids.Any(x => filter.Contains(x.ToString())))
				{
					readIds.Add(ids.Where(x => filter.Contains(x.ToString())).ToList());
				}

				return false;
			};
			connection.Reset();

			var jobs = api.Jobs.SynchronizeState(ids);

			CollectionAssert.AreEqual(ids, jobs.Select(x => x.Id).ToList());
			Assert.AreEqual(4, connection.JobReads, "Expected one query for all jobs, and one read under the lock of each job.");
			Assert.AreEqual(4, readIds.Count);
			CollectionAssert.AreEqual(ids, readIds[0], "Expected the first query to be shared by all jobs.");
			CollectionAssert.AreEqual(ids, readIds.Skip(1).Select(x => x.Single()).ToList());
		}

		[TestMethod]
		public void SynchronizeState_SharedReadFails_ThrowsTheReadFailureWithoutSynchronizingAnyJob()
		{
			var setup = CreateSetup();
			var first = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ongoing);
			var second = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ended);
			var connection = new CountingConnection(setup.Dms.CreateConnection());
			var api = connection.GetMediaOpsPlanApi();
			connection.FailNextMessageWhen = message =>
				GetDomReadFilter(message).Contains(first.Id.ToString()) && GetDomReadFilter(message).Contains(second.Id.ToString());

			Assert.ThrowsException<TimeoutException>(() => api.Jobs.SynchronizeState([first.Id, second.Id]));

			Assert.IsTrue(connection.FailureTriggered);
			Assert.AreEqual(JobState.Confirmed, setup.Api.Jobs.Read(first.Id).State);
			Assert.AreEqual(JobState.Confirmed, setup.Api.Jobs.Read(second.Id).State);
		}

		[TestMethod]
		public void SynchronizeState_StoredJobCannotBeParsed_SynchronizesTheOtherJobs()
		{
			var setup = CreateSetup();
			var first = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ongoing);
			var malformed = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ongoing);
			var last = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ended);

			// Written straight to DOM: the API doesn't store a job without a start time.
			var domHelper = ((MediaOpsPlanApi)setup.Api).DomHelpers.SlcWorkflowHelper;
			var instance = domHelper.DomHelper.DomInstances.Read(DomInstanceExposers.Id.Equal(malformed.Id)).Single();
			var jobInfo = new JobInfoSection(instance.Sections.Single(x => SlcWorkflowIds.Sections.JobInfo.Id.Equals(x.SectionDefinitionID)));
			jobInfo.JobStart = null;
			domHelper.DomHelper.DomInstances.Update(instance);
			Assert.IsNull(domHelper.GetJobs([malformed.Id]).Single().JobInfo.JobStart, "Expected the stored job to have no start time.");

			var exception = Assert.ThrowsException<JobStateSynchronizationException>(() => setup.Api.Jobs.SynchronizeState([first.Id, malformed.Id, last.Id]));

			CollectionAssert.AreEqual(new[] { malformed.Id }, exception.Result.UnsuccessfulIds.ToArray());
			Assert.AreEqual(1, exception.Result.TraceDataPerItem[malformed.Id].ErrorData.Count);
			CollectionAssert.AreEqual(new[] { first.Id, last.Id }, exception.SuccessfulResults.Select(x => x.Job.Id).ToArray());
			Assert.AreEqual(JobState.Running, setup.Api.Jobs.Read(first.Id).State);
			Assert.AreEqual(JobState.Completed, setup.Api.Jobs.Read(last.Id).State);
		}

		[DataRow(true)]
		[DataRow(false)]
		[TestMethod]
		public void SynchronizeState_SomeJobsFail_ReportsFailuresPerJobAndSynchronizesTheOthers(bool withResult)
		{
			var setup = CreateSetup();
			var first = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ongoing);
			var canceled = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Canceled);
			var unexpected = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ongoing);
			var last = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ended);
			var unknownId = Guid.NewGuid();
			var connection = new CountingConnection(setup.Dms.CreateConnection());
			var api = connection.GetMediaOpsPlanApi();
			connection.FailNextMessageWhen = message => IsReadOfOnlyJob(message, unexpected.Id, first.Id);
			Guid[] ids = [unknownId, first.Id, canceled.Id, unexpected.Id, last.Id];

			var exception = Assert.ThrowsException<JobStateSynchronizationException>(() =>
			{
				if (withResult)
				{
					api.Jobs.SynchronizeStateWithResult(ids);
				}
				else
				{
					api.Jobs.SynchronizeState(ids);
				}
			});

			Assert.IsTrue(connection.FailureTriggered);
			CollectionAssert.AreEqual(new[] { first.Id, last.Id }, exception.SuccessfulResults.Select(x => x.Job.Id).ToArray());
			CollectionAssert.AreEqual(new[] { JobState.Running, JobState.Completed }, exception.SuccessfulResults.Select(x => x.Job.State).ToArray());
			Assert.IsTrue(exception.SuccessfulResults.All(x => x.PreviousState == JobState.Confirmed && x.Changed));
			CollectionAssert.AreEqual(new[] { first.Id, last.Id }, exception.Result.SuccessfulIds.ToArray());
			CollectionAssert.AreEquivalent(new[] { unknownId, canceled.Id, unexpected.Id }, exception.Result.UnsuccessfulIds.ToArray());
			Assert.IsInstanceOfType(exception.Result.TraceDataPerItem[unknownId].ErrorData.Single(), typeof(JobNotFoundError));
			Assert.IsInstanceOfType(exception.Result.TraceDataPerItem[canceled.Id].ErrorData.Single(), typeof(JobInvalidStateError));
			StringAssert.Contains(exception.Result.TraceDataPerItem[unexpected.Id].ErrorData.Single().ErrorMessage, nameof(TimeoutException));
			Assert.AreEqual(JobState.Running, setup.Api.Jobs.Read(first.Id).State);
			Assert.AreEqual(JobState.Confirmed, setup.Api.Jobs.Read(canceled.Id).State);
			Assert.AreEqual(JobState.Confirmed, setup.Api.Jobs.Read(unexpected.Id).State);
			Assert.AreEqual(JobState.Completed, setup.Api.Jobs.Read(last.Id).State);
		}

		[TestMethod]
		public void SynchronizeState_InvalidInput_Throws()
		{
			var setup = CreateSetup();
			var job = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ended);

			Assert.ThrowsException<ArgumentNullException>(() => setup.Api.Jobs.SynchronizeState(null!));
			Assert.ThrowsException<ArgumentNullException>(() => setup.Api.Jobs.SynchronizeStateWithResult(null!));
			Assert.ThrowsException<ArgumentException>(() => setup.Api.Jobs.SynchronizeState([job.Id, Guid.Empty]));
			Assert.ThrowsException<ArgumentException>(() => setup.Api.Jobs.SynchronizeStateWithResult([job.Id, Guid.Empty]));
			Assert.ThrowsException<ArgumentException>(() => setup.Api.Jobs.SynchronizeState(Guid.Empty));
			Assert.ThrowsException<ArgumentException>(() => setup.Api.Jobs.SynchronizeStateWithResult(Guid.Empty));
			Assert.AreEqual(JobState.Confirmed, setup.Api.Jobs.Read(job.Id).State, "Expected invalid input not to synchronize any job.");
		}

		[TestMethod]
		public void SynchronizeState_NoJobs_ReturnsEmptyResult()
		{
			var setup = CreateSetup();

			Assert.AreEqual(0, setup.Api.Jobs.SynchronizeState([]).Count);
			Assert.AreEqual(0, setup.Api.Jobs.SynchronizeStateWithResult([]).Count);
		}

		[TestMethod]
		public void SynchronizeState_SingleUnknownJob_ThrowsBulkExceptionFromEveryOverload()
		{
			var jobs = CreateSetup().Api.Jobs;
			var unknownId = Guid.NewGuid();
			Action[] calls =
			[
				() => jobs.SynchronizeState(unknownId),
				() => jobs.SynchronizeState([unknownId]),
				() => jobs.SynchronizeStateWithResult(unknownId),
				() => jobs.SynchronizeStateWithResult([unknownId]),
			];

			foreach (var call in calls)
			{
				var exception = Assert.ThrowsException<JobStateSynchronizationException>(call);

				Assert.AreEqual(0, exception.SuccessfulResults.Count);
				CollectionAssert.AreEqual(new[] { unknownId }, exception.Result.UnsuccessfulIds.ToArray());
				Assert.IsInstanceOfType(exception.Result.TraceDataPerItem[unknownId].ErrorData.Single(), typeof(JobNotFoundError));
			}
		}

#pragma warning disable CS0436 // The stand-in for ScriptAbortException is used on purpose.
		// The script can be aborted at any call to the system: before the transition, during it, or while the start actions
		// failure is removed afterwards.
		[DataRow(nameof(ManagerStoreStartPagingRequest<DomInstance>), JobState.Confirmed)]
		[DataRow(nameof(DomInstanceStatusTransitionRequestMessage), JobState.Confirmed)]
		[DataRow(nameof(ManagerStoreBulkCreateOrUpdateRequest<DomInstance>), JobState.Running)]
		[TestMethod]
		public void SynchronizeState_ScriptAborted_StopsWithoutReportingAJobFailure(string abortedMessage, JobState expectedState)
		{
			var setup = CreateSetup();
			var aborted = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Confirmed);
			setup.Api.Jobs.ReportStartActionsFailure(aborted.Id, [new StartActionsFailure("UnexpectedException")]);
			SetReservationStatus(setup, aborted.Id, ReservationStatus.Ongoing);
			var next = CreateConfirmedJobWithReservationStatus(setup, ReservationStatus.Ongoing);
			var connection = new CountingConnection(setup.Dms.CreateConnection());
			var api = connection.GetMediaOpsPlanApi();
			connection.FailureException = new Skyline.DataMiner.Automation.ScriptAbortException();
			connection.FailNextMessageWhen = message => abortedMessage == nameof(ManagerStoreStartPagingRequest<DomInstance>)
				? IsReadOfOnlyJob(message, aborted.Id, next.Id)
				: message.GetType().Name.Split('`')[0] == abortedMessage;

			Assert.ThrowsException<Skyline.DataMiner.Automation.ScriptAbortException>(() => api.Jobs.SynchronizeState([aborted.Id, next.Id]));

			Assert.AreEqual(expectedState, setup.Api.Jobs.Read(aborted.Id).State);
			Assert.AreEqual(JobState.Confirmed, setup.Api.Jobs.Read(next.Id).State, "Expected the remaining jobs not to be handled once the script is aborted.");
		}
#pragma warning restore CS0436

		private static Job CreateConfirmedJobWithReservationStatus(TestSetup setup, ReservationStatus status)
		{
			var now = DateTime.UtcNow.RoundToNextSecond();
			var job = Confirm(setup, CreateJob(setup, now.AddMinutes(10), now.AddMinutes(10), now.AddMinutes(20), now.AddMinutes(20)));
			SetReservationStatus(setup, job.Id, status);
			return job;
		}

		// Matches the read of a job under its own lock, and not the shared read that also contains the other job.
		private static bool IsReadOfOnlyJob(DMSMessage message, Guid jobId, Guid otherJobId)
		{
			var filter = GetDomReadFilter(message);
			return filter.Contains(jobId.ToString()) && !filter.Contains(otherJobId.ToString());
		}

		private static string GetDomReadFilter(DMSMessage message)
		{
			return (message as ManagerStoreStartPagingRequest<DomInstance>)?.Filter?.Filter?.ToString() ?? String.Empty;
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
		public void Stop_StoppedJobChangedWhileWaitingForLockOfOtherJob_KeepsChangedPostRollStop()
		{
			var setup = CreateSetup();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var runningJobs = Enumerable.Range(0, 2)
				.Select(_ => MakeRunning(setup, Confirm(setup, CreateJob(
					setup,
					preRollStart: currentTime.AddMinutes(-10),
					start: currentTime.AddMinutes(-5),
					end: currentTime.AddMinutes(20),
					postRollEnd: currentTime.AddMinutes(25)))))
				.ToList();
			var firstJob = runningJobs[0];
			var lockedJob = runningJobs[1];
			var changedPostRollEnd = currentTime.AddMinutes(40);

			var planApi = (MediaOpsPlanApi)setup.Api;
			using var heldLock = new HeldLock(planApi, lockedJob);
			_ = new FakeLockClock(planApi, TimeSpan.FromMilliseconds(500), () =>
			{
				// The first job is stopped and no longer locked at this point, so another user can change it.
				var stoppedJob = planApi.Jobs.Read(firstJob.Id);
				Assert.IsTrue(stoppedJob.End < firstJob.End, "Expected the first job to be stopped.");
				stoppedJob.PostRollEnd = changedPostRollEnd;
				planApi.Jobs.Update(stoppedJob);
				heldLock.Release();
			});

			planApi.Jobs.Stop(runningJobs);

			Assert.AreEqual(changedPostRollEnd, planApi.Jobs.Read(firstJob.Id).PostRollEnd.UtcDateTime, "Expected the changed post-roll end to be stored.");
			Assert.AreEqual(
				changedPostRollEnd,
				GetEvent(GetLiveConfiguration(setup, firstJob), LiveEnums.EventType.PostrollStop).EventTime?.UtcDateTime,
				"Expected the post-roll stop event to follow the changed post-roll end.");
			Assert.AreEqual(
				LiveEnums.EventState.Draft,
				GetEvent(GetLiveConfiguration(setup, lockedJob), LiveEnums.EventType.PostrollStart).EventState,
				"Expected the job that was stopped later to be synchronized as well.");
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
		public void Stop_PreRollStopStartsLateDuringStopWithoutPostRoll_TriggersBothEndEventsOnce()
		{
			var setup = CreateSetup(out var planConnection);
			var runningJob = CreateRunningJob(setup, hasPostRoll: false);
			DateTimeOffset actualStart = default;
			OnJobSave(planConnection, () => actualStart = StartPreRollStopNow(setup, runningJob));

			var stoppedJob = setup.Api.Jobs.Stop(runningJob);

			var events = GetStoredEvents(setup, stoppedJob);
			Assert.IsTrue(stoppedJob.End < actualStart, "Expected the pre-roll stop to have started after the persisted job end.");
			Assert.AreEqual(0, setup.Logger.Errors.Count, $"{Describe(stoppedJob, events)}{Environment.NewLine}{String.Join(Environment.NewLine, setup.Logger.Errors)}");

			AssertTriggeredOnce(setup, events[LiveEnums.EventType.PostrollStart], actualStart);
			AssertTriggeredOnce(setup, events[LiveEnums.EventType.PostrollStop], actualStart);
			Assert.AreEqual(actualStart, events[LiveEnums.EventType.PrerollStop].ActualStartTime, "Expected the actual start of the pre-roll stop to be kept.");
			Assert.AreEqual(LiveEnums.EventState.Completed, events[LiveEnums.EventType.PrerollStop].EventState);

			var correction = setup.Logger.Informations.Single(x => x.Contains("Moved the orchestration events"));
			StringAssert.Contains(correction, stoppedJob.Id.ToString());
			var liveEnd = TruncateToSecond(stoppedJob.End);
			StringAssert.Contains(correction, $"PostrollStart from {liveEnd:O} to {actualStart:O}");
			StringAssert.Contains(correction, $"PostrollStop from {liveEnd:O} to {actualStart:O}");

			// Only MediaOps Live is corrected: the job and its reservation keep the end of the stop.
			Assert.AreEqual(stoppedJob.End, stoppedJob.PostRollEnd);
			var reservation = GetReservation(setup, stoppedJob.Id);
			Assert.AreEqual(stoppedJob.PostRollEnd.UtcDateTime, reservation.End, "Expected the reservation end to match the persisted post-roll end.");

			// The transition that follows a stop must not hand the corrected events off again.
			SetReservationStatus(setup, stoppedJob.Id, ReservationStatus.Ended);
			var completedJob = setup.Api.Jobs.TransitionToCompleted(stoppedJob);
			events = GetStoredEvents(setup, completedJob);
			Assert.AreEqual(stoppedJob.End, completedJob.End);
			AssertTriggeredOnce(setup, events[LiveEnums.EventType.PostrollStart], actualStart);
			AssertTriggeredOnce(setup, events[LiveEnums.EventType.PostrollStop], actualStart);
		}

		[TestMethod]
		public void Stop_PreRollStopStartsAfterLiveConfigurationWasRead_UsesStoredActualStart()
		{
			var setup = CreateSetup(out var planConnection);
			var runningJob = CreateRunningJob(setup, hasPostRoll: false);
			DateTimeOffset actualStart = default;
			OnJobSave(planConnection, () => OnRead(planConnection, OrchestrationModuleId, null, () =>
				OnRead(planConnection, "(slc)resource_studio", ResourceDefinitionId, () => actualStart = StartPreRollStopNow(setup, runningJob))));

			var stoppedJob = setup.Api.Jobs.Stop(runningJob);

			Assert.AreNotEqual(default, actualStart, "Expected the pre-roll stop to start during the synchronization.");
			var events = GetStoredEvents(setup, stoppedJob);
			Assert.AreEqual(0, setup.Logger.Errors.Count, $"{Describe(stoppedJob, events)}{Environment.NewLine}{String.Join(Environment.NewLine, setup.Logger.Errors)}");
			AssertTriggeredOnce(setup, events[LiveEnums.EventType.PostrollStart], actualStart);
			AssertTriggeredOnce(setup, events[LiveEnums.EventType.PostrollStop], actualStart);
			Assert.AreEqual(actualStart, events[LiveEnums.EventType.PrerollStop].ActualStartTime);
		}

		[TestMethod]
		[DataRow(false)]
		[DataRow(true)]
		public void Stop_PreRollStopStartsLateWithFixedPostRollEnd_MovesOnlyPostRollStart(bool explicitEnd)
		{
			var setup = CreateSetup(out var planConnection);
			var runningJob = CreateRunningJob(setup, hasPostRoll: !explicitEnd);
			var postRollEnd = explicitEnd ? runningJob.End.AddMinutes(-5) : runningJob.PostRollEnd;
			DateTimeOffset actualStart = default;
			OnJobSave(planConnection, () => actualStart = StartPreRollStopNow(setup, runningJob));

			var stoppedJob = setup.Api.Jobs.Stop(runningJob, new JobStopOptions { NewPostRollEnd = explicitEnd ? postRollEnd : null });

			var events = GetStoredEvents(setup, stoppedJob);
			Assert.AreEqual(0, setup.Logger.Errors.Count, String.Join(Environment.NewLine, setup.Logger.Errors));
			AssertTriggeredOnce(setup, events[LiveEnums.EventType.PostrollStart], actualStart);

			var postRollStop = events[LiveEnums.EventType.PostrollStop];
			Assert.AreEqual(postRollEnd, postRollStop.EventTime, "Expected the post-roll end to stay fixed.");
			Assert.AreEqual(LiveEnums.EventState.Confirmed, postRollStop.EventState);
			Assert.IsNotNull(postRollStop.SchedulerReference);
			Assert.AreEqual(0, GetTriggerCount(setup, postRollStop.ID));

			Assert.IsTrue(stoppedJob.End < actualStart);
			Assert.AreEqual(postRollEnd, stoppedJob.PostRollEnd);
			Assert.AreEqual(postRollEnd.UtcDateTime, GetReservation(setup, stoppedJob.Id).End);
			Assert.IsFalse(setup.Logger.Informations.Single(x => x.Contains("Moved the orchestration events")).Contains("PostrollStop from"));
		}

		[TestMethod]
		public void Stop_ExplicitEndCrossesSchedulingCutoff_TriggersPostRollStopWithoutMovingIt()
		{
			var setup = CreateSetup();
			var runningJob = CreateRunningJob(setup, hasPostRoll: false);

			// The end was still schedulable when the stop started 10 seconds ago, but is no longer when MediaOps Live is saved.
			var actualStart = TruncateToSecond(DateTimeOffset.UtcNow);
			var stopTime = actualStart.AddSeconds(-10);
			var postRollEnd = actualStart.AddSeconds(4);
			StartPreRollStop(setup, runningJob, actualStart);
			runningJob.End = stopTime;
			runningJob.PostRollEnd = postRollEnd;

			SynchronizeWithLive(setup, runningJob, stopTime, LiveStopOrderCorrection.PostRollStartOnly);

			var events = GetStoredEvents(setup, runningJob);
			AssertTriggeredOnce(setup, events[LiveEnums.EventType.PostrollStart], actualStart);
			AssertTriggeredOnce(setup, events[LiveEnums.EventType.PostrollStop], postRollEnd);
		}

		[TestMethod]
		public void Stop_PreRollStopStartsAfterExplicitEnd_KeepsValidationErrorWithoutPartialChanges()
		{
			var setup = CreateSetup();
			var runningJob = CreateRunningJob(setup, hasPostRoll: false);
			var before = GetStoredEvents(setup, runningJob);
			var actualStart = TruncateToSecond(DateTimeOffset.UtcNow);
			var stopTime = actualStart.AddSeconds(-10);
			StartPreRollStop(setup, runningJob, actualStart);
			runningJob.End = stopTime;
			runningJob.PostRollEnd = actualStart.AddSeconds(-1);

			var exception = Assert.ThrowsException<InvalidOperationException>(
				() => SynchronizeWithLive(setup, runningJob, stopTime, LiveStopOrderCorrection.PostRollStartOnly));

			StringAssert.Contains(exception.Message, "PostrollStart can not be scheduled before an event of type PrerollStop");
			AssertEndEventsUnchanged(setup, runningJob, before);
		}

		[TestMethod]
		public void Stop_PreRollStopStartIsNotDue_KeepsValidationErrorWithoutPartialChanges()
		{
			var setup = CreateSetup();
			var runningJob = CreateRunningJob(setup, hasPostRoll: false);
			var before = GetStoredEvents(setup, runningJob);
			SetOrchestrationEventActualStartTime(setup, before[LiveEnums.EventType.PrerollStop].ID, DateTimeOffset.UtcNow.AddMinutes(5));

			var stoppedJob = setup.Api.Jobs.Stop(runningJob);

			AssertOrderRejectedWithoutChanges(setup, stoppedJob, before);
		}

		[TestMethod]
		[DataRow(LiveEnums.EventType.PostrollStart)]
		[DataRow(LiveEnums.EventType.PostrollStop)]
		public void Stop_EndEventAlreadyStartedBeforePreRollStop_KeepsValidationErrorWithoutPartialChanges(LiveEnums.EventType startedEventType)
		{
			var setup = CreateSetup(out var planConnection);
			var runningJob = CreateRunningJob(setup, hasPostRoll: false);
			var startedEvent = GetStoredEvents(setup, runningJob)[startedEventType];
			var startedAt = TruncateToSecond(DateTimeOffset.UtcNow);
			SetOrchestrationEventState(setup, startedEvent.ID, LiveEnums.EventState.Completed);
			SetOrchestrationEventActualStartTime(setup, startedEvent.ID, startedAt);
			var before = GetStoredEvents(setup, runningJob);
			OnJobSave(planConnection, () => StartPreRollStopNow(setup, runningJob));

			var stoppedJob = setup.Api.Jobs.Stop(runningJob);

			AssertOrderRejectedWithoutChanges(setup, stoppedJob, before);
		}

		[TestMethod]
		[DataRow(0)]
		[DataRow(-60)]
		public void Stop_PreRollStopStartedNoLaterThanEnd_DoesNotCorrectOrReadMore(int offsetInSeconds)
		{
			var readsWithoutStop = SynchronizeValidEnd(offsetInSeconds, LiveStopOrderCorrection.None);
			var readsWithStop = SynchronizeValidEnd(offsetInSeconds, LiveStopOrderCorrection.PostRollStartAndStop);

			Assert.IsTrue(readsWithoutStop > 0);
			Assert.AreEqual(readsWithoutStop, readsWithStop, "Expected a stop with a valid order not to read MediaOps Live again.");
		}

		private static int SynchronizeValidEnd(int offsetInSeconds, LiveStopOrderCorrection stopOrderCorrection)
		{
			var setup = CreateSetup(out var planConnection);
			var runningJob = CreateRunningJob(setup, hasPostRoll: false);
			var currentTime = DateTimeOffset.UtcNow;
			var preRollStop = GetStoredEvents(setup, runningJob)[LiveEnums.EventType.PrerollStop];
			SetOrchestrationEventActualStartTime(setup, preRollStop.ID, TruncateToSecond(currentTime).AddSeconds(offsetInSeconds));
			runningJob.End = currentTime;
			runningJob.PostRollEnd = currentTime;

			var liveReads = 0;
			planConnection.FailNextMessageWhen = message =>
			{
				if (message is ManagerStoreReadRequest<DomInstance> { ModuleId: OrchestrationModuleId }
					or ManagerStoreStartPagingRequest<DomInstance> { ModuleId: OrchestrationModuleId })
				{
					liveReads++;
				}

				return false;
			};

			SynchronizeWithLive(setup, runningJob, currentTime, stopOrderCorrection);
			planConnection.FailNextMessageWhen = null;

			var events = GetStoredEvents(setup, runningJob);
			AssertTriggeredOnce(setup, events[LiveEnums.EventType.PostrollStart], TruncateToSecond(currentTime));
			AssertTriggeredOnce(setup, events[LiveEnums.EventType.PostrollStop], TruncateToSecond(currentTime));
			Assert.IsFalse(setup.Logger.Informations.Any(x => x.Contains("Moved the orchestration events")));

			return liveReads;
		}

		[TestMethod]
		public void SynchronizeRunningJob_NotStopped_DoesNotCorrectInvalidOrder()
		{
			var setup = CreateSetup();
			var runningJob = CreateRunningJob(setup, hasPostRoll: false);
			var before = GetStoredEvents(setup, runningJob);
			var actualStart = TruncateToSecond(DateTimeOffset.UtcNow);
			var currentTime = actualStart.AddSeconds(-1);
			StartPreRollStop(setup, runningJob, actualStart);
			runningJob.End = currentTime;
			runningJob.PostRollEnd = currentTime;

			var exception = Assert.ThrowsException<InvalidOperationException>(
				() => SynchronizeWithLive(setup, runningJob, currentTime, LiveStopOrderCorrection.None));

			StringAssert.Contains(exception.Message, "PostrollStart can not be scheduled before an event of type PrerollStop");
			AssertEndEventsUnchanged(setup, runningJob, before);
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

			public List<string> Informations { get; } = new List<string>();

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
				Informations.Add(message);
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
