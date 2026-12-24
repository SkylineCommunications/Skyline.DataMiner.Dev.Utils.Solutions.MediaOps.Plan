namespace RT_MediaOps.Plan.Workflow.Jobs
{
	using System;
	using System.Linq;

	using RT_MediaOps.Plan.Extensions;

	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	using ResourcePool = Skyline.DataMiner.Solutions.MediaOps.Plan.API.ResourcePool;

	/// <summary>
	/// Simulation-backed tests for stopping and completing a job while another operation holds the lock of that job.
	/// </summary>
	[TestClass]
	public sealed class JobLockWaitSimulationTests
	{
		private sealed class Context
		{
			public Context()
			{
				Dms = MediaOpsPlanSimulation.Create();
				var connection = Dms.CreateConnection();
				PlanApi = (MediaOpsPlanApi)connection.GetMediaOpsPlanApi();
				ResourceManagerHelper = new ResourceManagerHelper(connection.HandleSingleResponseMessage);
			}

			public SimulatedDms Dms { get; }

			public MediaOpsPlanApi PlanApi { get; }

			public ResourceManagerHelper ResourceManagerHelper { get; }

			public ReservationInstance GetReservation(Guid jobId)
			{
				return ResourceManagerHelper.GetReservationInstances(
					ReservationInstanceExposers.Properties.StringField("Job ID").Equal(Convert.ToString(jobId))).Single();
			}

			public void SetReservationStatus(Guid jobId, ReservationStatus status)
			{
				var reservation = GetReservation(jobId);
				reservation.Status = status;
				ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);
			}

			public Job CreateStartedJob(bool withPostRoll = true)
			{
				var prefix = Guid.NewGuid();
				var currentTime = DateTime.UtcNow.RoundToNextSecond();

				var pool = PlanApi.ResourcePools.Complete(PlanApi.ResourcePools.Create(new ResourcePool { Name = $"{prefix}_Pool" }));
				var resource = PlanApi.Resources.Complete(PlanApi.Resources.Create(new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool)));

				var job = new Job
				{
					Name = $"{prefix}_Job",
					Start = currentTime.AddMinutes(10),
					End = currentTime.AddMinutes(20),
					PreRollStart = currentTime.AddMinutes(10),
					PostRollEnd = currentTime.AddMinutes(withPostRoll ? 30 : 20),
				};
				job.NodeGraph.Add(new JobResourceNode(pool, resource));

				var startedJob = PlanApi.Jobs.Start(PlanApi.Jobs.Confirm(PlanApi.Jobs.SaveAsTentative(PlanApi.Jobs.Create(job))));

				// The simulation has no SRM engine, so the reservation is marked as ongoing like SRM does on a live agent.
				SetReservationStatus(startedJob.Id, ReservationStatus.Ongoing);

				return startedJob;
			}

			public Job CreateRunningJob(bool withPostRoll = true)
			{
				return PlanApi.Jobs.TransitionToRunning(CreateStartedJob(withPostRoll));
			}
		}

		[TestMethod]
		public void Stop_LockReleasedAfterDefaultRetries_StopsJobAtRequestedTime()
		{
			var context = new Context();
			var runningJob = context.CreateRunningJob();

			using var heldLock = new HeldLock(context.PlanApi, runningJob, TimeSpan.FromSeconds(4));

			var stoppedJob = context.PlanApi.Jobs.Stop(runningJob);

			Assert.IsTrue(stoppedJob.End < heldLock.ReleasedAt, "Expected the end to be the time the stop was requested, not the time the lock was granted.");
			Assert.AreEqual(runningJob.PostRollEnd, stoppedJob.PostRollEnd, "Expected the configured post-roll end to be kept.");
			Assert.AreEqual(stoppedJob.End, context.PlanApi.Jobs.Read(runningJob.Id).End, "Expected the new end to be stored.");
		}

		[TestMethod]
		public void Stop_WithoutPostRoll_LockReleasedAfterDefaultRetries_EndsReservationAtRequestedTime()
		{
			var context = new Context();
			var runningJob = context.CreateRunningJob(withPostRoll: false);

			using var heldLock = new HeldLock(context.PlanApi, runningJob, TimeSpan.FromSeconds(4));

			context.PlanApi.Jobs.Stop(runningJob);

			var reservationEnd = context.GetReservation(runningJob.Id).End;
			Assert.IsTrue(reservationEnd < heldLock.ReleasedAt.UtcDateTime, "Expected the reservation to end when the stop was requested, not when the lock was granted.");

			var storedJob = context.PlanApi.Jobs.Read(runningJob.Id);
			Assert.AreEqual(reservationEnd, storedJob.End.UtcDateTime, "Expected the stored end to be the reservation end.");
			Assert.AreEqual(reservationEnd, storedJob.PostRollEnd.UtcDateTime, "Expected the stored post-roll end to be the reservation end.");
		}

		[TestMethod]
		public void TransitionToCompleted_LockReleasedAfterDefaultRetries_CompletesJob()
		{
			var context = new Context();
			var runningJob = context.CreateRunningJob();
			context.SetReservationStatus(runningJob.Id, ReservationStatus.Ended);

			using var heldLock = new HeldLock(context.PlanApi, runningJob, TimeSpan.FromSeconds(4));

			Assert.AreEqual(JobState.Completed, context.PlanApi.Jobs.TransitionToCompleted(runningJob).State);
			Assert.AreEqual(JobState.Completed, context.PlanApi.Jobs.Read(runningJob.Id).State, "Expected the stored job to be completed.");
		}

		[TestMethod]
		[DataRow(1.7, DisplayName = "Within the guard time when the lock is granted")]
		[DataRow(6.5, DisplayName = "In the past when the lock is granted")]
		public void Stop_NewPostRollEndNoLongerValidWhenLockIsGranted_ThrowsInvalidPostRollError(double holdSeconds)
		{
			var context = new Context();
			var runningJob = context.CreateRunningJob();
			var reservationEnd = context.GetReservation(runningJob.Id).End;

			using var heldLock = new HeldLock(context.PlanApi, runningJob, TimeSpan.FromSeconds(holdSeconds));

			// The guard time is 5 seconds, so this end is valid when the stop is requested.
			var options = new JobStopOptions { NewPostRollEnd = DateTimeOffset.UtcNow.AddSeconds(6) };

			var exception = Assert.ThrowsException<MediaOpsException>(() => context.PlanApi.Jobs.Stop(runningJob, options));
			Assert.IsTrue(
				exception.TraceData.ErrorData.OfType<JobInvalidPostRollError>().Any(),
				$"Expected a JobInvalidPostRollError, but got: {exception}");

			var storedJob = context.PlanApi.Jobs.Read(runningJob.Id);
			Assert.AreEqual(runningJob.End, storedJob.End, "Expected the job end not to be changed.");
			Assert.AreEqual(runningJob.PostRollEnd, storedJob.PostRollEnd, "Expected the job post-roll end not to be changed.");
			Assert.AreEqual(reservationEnd, context.GetReservation(runningJob.Id).End, "Expected the reservation end not to be changed.");
		}

		// Minimum waits measured for Stop calls that failed on the lock in an immediate-stop stress run, and the longest
		// time TransitionToRunning held the lock in that run.
		[TestMethod]
		[DataRow(6.93)]
		[DataRow(6.08)]
		[DataRow(5.76)]
		[DataRow(3.62)]
		[DataRow(5.33)]
		[DataRow(2.66)]
		[DataRow(11.57)]
		public void Stop_LockHeldForMeasuredTime_StopsJob(double holdSeconds)
		{
			var context = new Context();
			var runningJob = context.CreateRunningJob();

			using var heldLock = new HeldLock(context.PlanApi, runningJob);
			var clock = new FakeLockClock(context.PlanApi, TimeSpan.FromSeconds(holdSeconds), heldLock.Release);

			var stoppedJob = context.PlanApi.Jobs.Stop(runningJob);

			Assert.IsTrue(stoppedJob.End < runningJob.End, "Expected the job to be stopped.");
			Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(holdSeconds + 0.5), "Expected the lock to be granted at the first attempt after its release.");
		}

		// Same stress run as above, for completing a job.
		[TestMethod]
		[DataRow(8.98)]
		[DataRow(4.43)]
		[DataRow(2.66)]
		[DataRow(2.62)]
		[DataRow(4.60)]
		[DataRow(11.57)]
		public void TransitionToCompleted_LockHeldForMeasuredTime_CompletesJob(double holdSeconds)
		{
			var context = new Context();
			var runningJob = context.CreateRunningJob();
			context.SetReservationStatus(runningJob.Id, ReservationStatus.Ended);

			using var heldLock = new HeldLock(context.PlanApi, runningJob);
			var clock = new FakeLockClock(context.PlanApi, TimeSpan.FromSeconds(holdSeconds), heldLock.Release);

			Assert.AreEqual(JobState.Completed, context.PlanApi.Jobs.TransitionToCompleted(runningJob).State);
			Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(holdSeconds + 0.5), "Expected the lock to be granted at the first attempt after its release.");
		}

		[TestMethod]
		public void Stop_LockNotReleased_FailsAfterFifteenSeconds()
		{
			var context = new Context();
			var runningJob = context.CreateRunningJob();

			using var heldLock = new HeldLock(context.PlanApi, runningJob);
			var clock = new FakeLockClock(context.PlanApi);

			var exception = Assert.ThrowsException<MediaOpsException>(() => context.PlanApi.Jobs.Stop(runningJob));

			AssertFailedToLock(exception, runningJob);
			Assert.AreEqual(TimeSpan.FromSeconds(15), clock.Elapsed);
			Assert.AreEqual(runningJob.End, context.PlanApi.Jobs.Read(runningJob.Id).End, "Expected the job not to be stopped.");
		}

		[TestMethod]
		public void TransitionToCompleted_LockNotReleased_FailsAfterFifteenSeconds()
		{
			var context = new Context();
			var runningJob = context.CreateRunningJob();
			context.SetReservationStatus(runningJob.Id, ReservationStatus.Ended);

			using var heldLock = new HeldLock(context.PlanApi, runningJob);
			var clock = new FakeLockClock(context.PlanApi);

			var exception = Assert.ThrowsException<MediaOpsException>(() => context.PlanApi.Jobs.TransitionToCompleted(runningJob));

			AssertFailedToLock(exception, runningJob);
			Assert.AreEqual(TimeSpan.FromSeconds(15), clock.Elapsed);
			Assert.AreEqual(JobState.Running, context.PlanApi.Jobs.Read(runningJob.Id).State, "Expected the job not to be completed.");
		}

		[TestMethod]
		public void TransitionToRunning_LockNotReleased_KeepsDefaultRetries()
		{
			var context = new Context();
			var startedJob = context.CreateStartedJob();

			using var heldLock = new HeldLock(context.PlanApi, startedJob);
			var clock = new FakeLockClock(context.PlanApi);

			var exception = Assert.ThrowsException<MediaOpsException>(() => context.PlanApi.Jobs.TransitionToRunning(startedJob));

			AssertFailedToLock(exception, startedJob);
			Assert.AreEqual(TimeSpan.FromSeconds(2.5), clock.Elapsed);
		}

		[TestMethod]
		public void Stop_JobCompletedWhileWaitingForLock_ThrowsInvalidStateError()
		{
			var context = new Context();
			var runningJob = context.CreateRunningJob();
			context.SetReservationStatus(runningJob.Id, ReservationStatus.Ended);

			// In-memory locks belong to one API instance, so another instance can complete the job while its lock is held.
			var otherPlanApi = context.Dms.CreateConnection().GetMediaOpsPlanApi();

			using var heldLock = new HeldLock(context.PlanApi, runningJob);
			var clock = new FakeLockClock(context.PlanApi, TimeSpan.FromSeconds(8), () =>
			{
				otherPlanApi.Jobs.TransitionToCompleted(otherPlanApi.Jobs.Read(runningJob.Id));
				heldLock.Release();
			});

			var isStopped = DomJobHandler.TryStop(context.PlanApi, [runningJob], out var result);

			Assert.IsFalse(isStopped);
			Assert.IsTrue(clock.Elapsed >= TimeSpan.FromSeconds(8), "Expected the stop to wait for the lock.");
			Assert.IsInstanceOfType<JobInvalidStateError>(result.TraceDataPerItem[runningJob.Id].ErrorData.Single());

			var storedJob = context.PlanApi.Jobs.Read(runningJob.Id);
			Assert.AreEqual(JobState.Completed, storedJob.State);
			Assert.AreEqual(runningJob.End, storedJob.End, "Expected the job end not to be changed.");
		}

		private static void AssertFailedToLock(MediaOpsException exception, Job job)
		{
			var error = exception.TraceData.ErrorData.Single();
			Assert.AreEqual($"Failed to lock JobsInstance {job.Id}.", error.ErrorMessage);
		}
	}
}
