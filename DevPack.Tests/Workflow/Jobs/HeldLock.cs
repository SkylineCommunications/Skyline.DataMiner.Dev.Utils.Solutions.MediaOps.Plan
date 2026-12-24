namespace RT_MediaOps.Plan.Workflow.Jobs
{
	using System;
	using System.Threading;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Holds the lock of an object on a separate thread. In-memory locks belong to one <see cref="MediaOpsPlanApi"/>
	/// instance, so the operation under test must use the same instance to be blocked.
	/// </summary>
	internal sealed class HeldLock : IDisposable
	{
		private readonly ManualResetEventSlim release = new ManualResetEventSlim();
		private readonly Thread thread;

		public HeldLock(MediaOpsPlanApi planApi, ApiObject apiObject, TimeSpan? holdTime = null)
		{
			using (var acquired = new ManualResetEventSlim())
			{
				thread = new Thread(() => planApi.LockManager.LockAndExecute([apiObject], _ =>
				{
					acquired.Set();
					release.Wait(holdTime ?? Timeout.InfiniteTimeSpan);
					ReleasedAt = DateTimeOffset.UtcNow;
				}))
				{
					IsBackground = true,
				};

				thread.Start();
				Assert.IsTrue(acquired.Wait(TimeSpan.FromMinutes(1)), "Expected the lock to be acquired.");
			}
		}

		public DateTimeOffset ReleasedAt { get; private set; }

		public void Release()
		{
			release.Set();
			Assert.IsTrue(thread.Join(TimeSpan.FromMinutes(1)), "Expected the lock to be released.");
		}

		public void Dispose()
		{
			Release();
			release.Dispose();
		}
	}
}
