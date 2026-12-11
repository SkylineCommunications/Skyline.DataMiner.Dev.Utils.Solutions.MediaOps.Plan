namespace Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation
{
	using System;
	using System.Collections.Generic;
	using System.Linq;
	using System.Runtime.ExceptionServices;
	using System.Threading;

	using Microsoft.Extensions.Logging.Abstractions;

	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi.InterApp.Messages.Locking;
	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi.InterApp.Receiving;
	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.LockManager;
	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Connection;

	/// <summary>
	/// Simulates the Skyline Lock Manager element that MediaOps Live uses to coordinate orchestration events.
	/// The lock requests sent over InterApp are handled by the same lock manager engine and InterApp receiver
	/// the real element is built with; only the transport (parameter writes on the element) is simulated.
	/// </summary>
	internal sealed class SimulatedLockManager : IReporter
	{
		private const int RequestParameterId = 9000000;
		private const int ResponseParameterId = 9000001;
		private const int UnlockedObjectsParameterId = 200;

		private readonly object _syncRoot = new object();
		private readonly SimulatedElement _element;
		private readonly SimulatedDms _dms;
		private readonly Dictionary<string, LockedObject> _lockedObjects = new Dictionary<string, LockedObject>();
		private readonly ILockManager _lockManager;
		private readonly IInterAppReceiver _receiver = InterAppReceiverFactory.Create();

		// The receiver only uses this connection to send its responses, so one connection serves every request.
		private readonly SimulatedConnection _connection;

		private readonly List<string> _unlockedObjectIds = new List<string>();

		private Timer _expiryTimer;
		private ExceptionDispatchInfo _expiryFailure;

		public SimulatedLockManager(SimulatedDms dms, SimulatedElement element)
		{
			_dms = dms ?? throw new ArgumentNullException(nameof(dms));
			_element = element ?? throw new ArgumentNullException(nameof(element));
			_connection = new SimulatedConnection(dms);
			_lockManager = new Skyline.DataMiner.ConnectorAPI.SkylineLockManager.LockManager.LockManager(_lockedObjects, NullLogger<Skyline.DataMiner.ConnectorAPI.SkylineLockManager.LockManager.LockManager>.Instance);
		}

		/// <summary>
		/// Gets or sets the longest interval the expiry timer is armed for. A timer cannot be armed for longer than about 49 days,
		/// while a lock lease can be longer: the timer then fires early and re-arms itself for the time that is left.
		/// </summary>
		internal TimeSpan MaxTimerInterval { get; set; } = TimeSpan.FromDays(30);

		internal bool TryHandle(SetParameterMessage message, out IEnumerable<DMSMessage> responses)
		{
			responses = Array.Empty<DMSMessage>();

			// A failure on the timer thread has no caller to be reported to, so it is reported by the next request.
			Interlocked.Exchange(ref _expiryFailure, null)?.Throw();

			if (message.DataMinerID != _element.DmaId || message.ElId != _element.ElementId)
			{
				return false;
			}

			switch (message.ParameterId)
			{
				case RequestParameterId:
					lock (_syncRoot)
					{
						ReleaseExpiredLocks();

						_receiver.HandleIncomingInterAppMessage(
							message.Value.StringValue,
							_lockManager,
							this,
							NullLogger.Instance,
							_connection);

						ScheduleNextExpiry();
					}

					PublishUnlockedObjects();
					return true;

				case ResponseParameterId:
					_dms.NotifySubscriptions(new ParameterChangeEventMessage(_element.DmaId, _element.ElementId, ResponseParameterId)
					{
						NewValue = message.Value,
					});

					return true;

				default:
					return false;
			}
		}

		void IReporter.ReportLockObjectRequest(LockObjectRequest lockObjectRequest)
		{
			// The simulated element has no listeners that need to know about lock requests.
		}

		void IReporter.ReportUnlockedObjects(IEnumerable<string> unlockedObjectIds)
		{
			// Called while the request is being handled, so the clients are notified once the lock is released.
			_unlockedObjectIds.AddRange(unlockedObjectIds);
		}

		private static void OnExpiryTimer(object state)
		{
			if (((WeakReference<SimulatedLockManager>)state).TryGetTarget(out var lockManager))
			{
				lockManager.ReleaseExpiredLocksAndNotify();
			}
		}

		private void ReleaseExpiredLocksAndNotify()
		{
			try
			{
				lock (_syncRoot)
				{
					ReleaseExpiredLocks();
					ScheduleNextExpiry();
				}

				PublishUnlockedObjects();
			}
			catch (Exception ex)
			{
				// Runs on a thread pool thread, where an unhandled exception would take down the test host.
				Interlocked.Exchange(ref _expiryFailure, ExceptionDispatchInfo.Capture(ex));
			}
		}

		private void ReleaseExpiredLocks()
		{
			var lockedBefore = _lockedObjects.Keys.ToList();
			if (lockedBefore.Count == 0)
			{
				return;
			}

			_lockManager.UnlockExpiredObjects();

			_unlockedObjectIds.AddRange(lockedBefore.Where(x => !_lockedObjects.ContainsKey(x)));
		}

		// The one-shot timer is only armed while locks are outstanding and holds the lock manager weakly,
		// so nothing keeps running (or keeps the simulation alive) once the locks are gone.
		private void ScheduleNextExpiry()
		{
			if (_lockedObjects.Count == 0)
			{
				_expiryTimer?.Dispose();
				_expiryTimer = null;
				return;
			}

			var delay = _lockedObjects.Values.Min(x => x.AutoUnlockTimestamp) - DateTime.Now + TimeSpan.FromMilliseconds(1);
			if (delay < TimeSpan.Zero)
			{
				delay = TimeSpan.Zero;
			}
			else if (delay > MaxTimerInterval)
			{
				delay = MaxTimerInterval;
			}

			if (_expiryTimer == null)
			{
				_expiryTimer = new Timer(OnExpiryTimer, new WeakReference<SimulatedLockManager>(this), delay, Timeout.InfiniteTimeSpan);
			}
			else
			{
				_expiryTimer.Change(delay, Timeout.InfiniteTimeSpan);
			}
		}

		private void PublishUnlockedObjects()
		{
			string unlockedObjectIds;

			lock (_syncRoot)
			{
				if (_unlockedObjectIds.Count == 0)
				{
					return;
				}

				unlockedObjectIds = String.Join(";", _unlockedObjectIds);
				_unlockedObjectIds.Clear();
			}

			// The lock manager element publishes released objects as a semicolon separated list on this parameter.
			_dms.NotifySubscriptions(new ParameterChangeEventMessage(_element.DmaId, _element.ElementId, UnlockedObjectsParameterId)
			{
				NewValue = new ParameterValue { ValueType = ParameterValueType.String, StringValue = unlockedObjectIds },
			});
		}
	}
}
