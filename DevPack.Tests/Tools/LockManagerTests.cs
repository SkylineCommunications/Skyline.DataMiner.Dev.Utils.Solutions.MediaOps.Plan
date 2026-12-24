namespace RT_MediaOps.Plan.Tools
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using RT_MediaOps.Plan.Workflow.Jobs;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	[TestClass]
	public sealed class LockManagerTests
	{
		private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(500);

		private readonly MediaOpsPlanApi planApi = (MediaOpsPlanApi)MediaOpsPlanSimulation.Create().CreateConnection().GetMediaOpsPlanApi();
		private readonly Job job = new Job { Name = "Job" };
		private readonly Job otherJob = new Job { Name = "Other job" };

		[TestMethod]
		public void LockAndExecute_LockNotReleased_StopsAfterFiveAttempts()
		{
			using var heldLock = new HeldLock(planApi, job);
			var clock = new FakeLockClock(planApi);

			var result = planApi.LockManager.LockAndExecute([job], _ => Assert.Fail("Expected the action not to be executed."));

			Assert.AreSame(job, result.FailedToLockObjects.Single());
			CollectionAssert.AreEqual(Enumerable.Repeat(RetryInterval, 5).ToList(), clock.Sleeps, "Expected a sleep after each of the 5 attempts.");
		}

		[TestMethod]
		public void LockAndExecute_MaxWait_LimitsLastSleepToTimeLeft()
		{
			using var heldLock = new HeldLock(planApi, job);
			var clock = new FakeLockClock(planApi);

			var result = planApi.LockManager.LockAndExecute([job], _ => Assert.Fail("Expected the action not to be executed."), TimeSpan.FromSeconds(1.2));

			Assert.AreSame(job, result.FailedToLockObjects.Single());
			CollectionAssert.AreEqual(
				new List<TimeSpan> { RetryInterval, RetryInterval, TimeSpan.FromMilliseconds(200) },
				clock.Sleeps,
				"Expected a last attempt at the end of the maximum wait, without a sleep after it.");
		}

		[TestMethod]
		public void LockAndExecute_MaxWait_LockReleasedAtEndOfWait_ExecutesAction()
		{
			using var heldLock = new HeldLock(planApi, job);
			var clock = new FakeLockClock(planApi, TimeSpan.FromSeconds(1.2), heldLock.Release);
			var isExecuted = false;

			var result = planApi.LockManager.LockAndExecute([job], _ => isExecuted = true, TimeSpan.FromSeconds(1.2));

			Assert.IsTrue(result.AllLocksGranted);
			Assert.IsTrue(isExecuted);
		}

		[TestMethod]
		[DataRow(0.02, true, DisplayName = "Shortly after the end of the wait")]
		[DataRow(10, false, DisplayName = "Long after the end of the wait")]
		public void LockAndExecute_MaxWait_LastSleepEndsLate_OnlyRetriesShortlyAfterEndOfWait(double secondsLate, bool isRetryExpected)
		{
			using var heldLock = new HeldLock(planApi, job);
			FakeLockClock? clock = null;
			clock = new FakeLockClock(planApi, TimeSpan.FromSeconds(1.2), () =>
			{
				clock!.Advance(TimeSpan.FromSeconds(secondsLate));
				heldLock.Release();
			});
			var isExecuted = false;

			var result = planApi.LockManager.LockAndExecute([job], _ => isExecuted = true, TimeSpan.FromSeconds(1.2));

			Assert.AreEqual(isRetryExpected, isExecuted);
			Assert.AreEqual(isRetryExpected, result.AllLocksGranted);
		}

		[TestMethod]
		public void LockAndExecute_MaxWait_PartOfObjectsLocked_RetriesOnlyOthersWithoutHoldingLocks()
		{
			using var heldLock = new HeldLock(planApi, otherJob);
			var isLockFreeDuringWait = false;
			var clock = new FakeLockClock(planApi, RetryInterval, () =>
			{
				// The nested call makes its only attempt at once, so it fails when the lock is still held during the wait.
				isLockFreeDuringWait = planApi.LockManager.LockAndExecute([job], _ => { }, TimeSpan.Zero).AllLocksGranted;
				heldLock.Release();
			});
			var handledJobs = new List<Job>();

			var result = planApi.LockManager.LockAndExecute([job, otherJob], handledJobs.AddRange, TimeSpan.FromSeconds(15));

			Assert.IsTrue(result.AllLocksGranted);
			Assert.IsTrue(isLockFreeDuringWait, "Expected no lock to be held while waiting.");
			CollectionAssert.AreEqual(new[] { job, otherJob }, handledJobs, "Expected every job to be handled once.");
			Assert.AreEqual(1, clock.Sleeps.Count);
		}

		[TestMethod]
		public void LockAndExecute_MaxWait_IncludesTimeSpentInAction()
		{
			using var heldLock = new HeldLock(planApi, otherJob);
			var clock = new FakeLockClock(planApi);

			var result = planApi.LockManager.LockAndExecute([job, otherJob], _ => clock.Advance(TimeSpan.FromSeconds(14.8)), TimeSpan.FromSeconds(15));

			Assert.AreSame(otherJob, result.FailedToLockObjects.Single());
			CollectionAssert.AreEqual(new List<TimeSpan> { TimeSpan.FromMilliseconds(200) }, clock.Sleeps);
		}

		[TestMethod]
		public void LockAndExecute_MaxWait_ActionThrows_ReleasesLockWithoutRetry()
		{
			var clock = new FakeLockClock(planApi);
			var executions = 0;

			Assert.ThrowsException<InvalidOperationException>(() => planApi.LockManager.LockAndExecute(
				[job],
				_ =>
				{
					executions++;
					throw new InvalidOperationException();
				},
				TimeSpan.FromSeconds(15)));

			Assert.AreEqual(1, executions);
			Assert.AreEqual(0, clock.Sleeps.Count);
			Assert.IsTrue(planApi.LockManager.LockAndExecute([job], _ => { }, TimeSpan.Zero).AllLocksGranted, "Expected the lock to be released.");
		}
	}
}
