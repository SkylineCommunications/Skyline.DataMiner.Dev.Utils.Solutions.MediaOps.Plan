namespace RT_MediaOps.Plan.Workflow.Jobs
{
	using System;
	using System.Collections.Generic;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Replaces the clock and the sleeps of the lock manager, so waiting for a lock takes no real time.
	/// </summary>
	internal sealed class FakeLockClock
	{
		private readonly TimeSpan? callbackTime;
		private readonly Action? callback;
		private bool isCallbackExecuted;

		/// <param name="planApi">The API of which the lock manager is replaced.</param>
		/// <param name="callbackTime">The elapsed time at which the callback is executed.</param>
		/// <param name="callback">For example, releases a lock that is held by another thread.</param>
		public FakeLockClock(MediaOpsPlanApi planApi, TimeSpan? callbackTime = null, Action? callback = null)
		{
			this.callbackTime = callbackTime;
			this.callback = callback;

			planApi.LockManager.GetElapsedTime = () => Elapsed;
			planApi.LockManager.Sleep = Sleep;
		}

		public TimeSpan Elapsed { get; private set; }

		public List<TimeSpan> Sleeps { get; } = new List<TimeSpan>();

		public void Advance(TimeSpan time)
		{
			Elapsed += time;
		}

		private void Sleep(TimeSpan time)
		{
			Sleeps.Add(time);
			Advance(time);

			if (!isCallbackExecuted && Elapsed >= callbackTime)
			{
				isCallbackExecuted = true;
				callback?.Invoke();
			}
		}
	}
}
