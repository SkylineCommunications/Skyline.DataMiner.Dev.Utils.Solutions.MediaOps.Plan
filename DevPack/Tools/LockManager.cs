namespace Skyline.DataMiner.Solutions.MediaOps.Plan.Tools
{
	using System;
	using System.Collections.Generic;
	using System.Diagnostics;
	using System.Linq;
	using System.Threading;

	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi;
	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi.InterApp.Messages.Locking;
	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi.InterApp.Messages.Unlocking;
	using Skyline.DataMiner.Net.ToolsSpace.Collections;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Logging;

	internal class LockManager
	{
		private const string LockManagerElementName = "MOP Lock Manager";
		private const int MaxLockAttempts = 5;

		private readonly TimeSpan _sleepTime = TimeSpan.FromMilliseconds(500);
		private readonly SkylineLockManagerConnectorApi _lockapi;
		private readonly ILogger _logger;
		private readonly bool useInMemoryLocks;

		private readonly ConcurrentHashSet<string> lockedObjectIds = new ConcurrentHashSet<string>(); // Only used for Integration Testing outside of a DataMiner Agent

		public LockManager(MediaOpsPlanApi planApi)
		{
			if (planApi == null)
			{
				throw new ArgumentNullException(nameof(planApi));
			}

			_logger = planApi.Logger;
			useInMemoryLocks = !DataMinerAgentHelper.IsRunningOnDataMinerAgent(_logger);
			if (!useInMemoryLocks)
			{
				_lockapi = new SkylineLockManagerConnectorApi(planApi.Connection, LockManagerElementName, new LockManagerLoggerFactory(planApi.Logger));
			}
		}

		// Replaced in tests to run LockAndExecute without real waits. The elapsed time must never go backwards.
		internal Func<TimeSpan> GetElapsedTime { get; set; } = () => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);

		internal Action<TimeSpan> Sleep { get; set; } = Thread.Sleep;

		/// <summary>
		/// Locks the objects and executes the action on the ones that were locked. Objects that could not be locked are
		/// retried, without holding any lock in between and without repeating the action for objects already handled.
		/// </summary>
		/// <param name="apiObjects">The objects to lock.</param>
		/// <param name="action">The action to execute on the locked objects. Its exceptions are not retried.</param>
		/// <param name="maxWait">
		/// The time to keep retrying, including the time spent executing the action. A last attempt is made at the end of
		/// this time, unless the wait before it ends more than one retry interval late. By default, the number of
		/// attempts is limited instead.
		/// </param>
		public LockResult<T> LockAndExecute<T>(ICollection<T> apiObjects, Action<ICollection<T>> action, TimeSpan? maxWait = null) where T : ApiObject
		{
			var result = LockAndExecuteInternal(apiObjects, lockedObjects =>
			{
				action(lockedObjects);
				return (ICollection<object>)null;
			}, maxWait);

			return new LockResult<T>(result.FailedToLockObjects);
		}

		/// <summary>
		/// Locks all provided objects at the same time and only executes the action when every lock was granted.
		/// Partially granted locks are released before a new attempt is made.
		/// </summary>
		public LockResult<T> LockAllAndExecute<T>(ICollection<T> apiObjects, Action action) where T : ApiObject
		{
			if (apiObjects == null)
			{
				throw new ArgumentNullException(nameof(apiObjects));
			}

			if (action == null)
			{
				throw new ArgumentNullException(nameof(action));
			}

			if (!apiObjects.Any())
			{
				action();
				return new LockResult<T>(Array.Empty<T>());
			}

			int attempts = 0;
			ICollection<T> failedToLockObjects;

			do
			{
				var lockResult = LockObjects(apiObjects);
				failedToLockObjects = lockResult.FailedToLockObjects;

				try
				{
					if (!failedToLockObjects.Any())
					{
						action();
						return new LockResult<T>(Array.Empty<T>());
					}
				}
				catch (Exception e)
				{
					_logger.Error(this, $"An error occurred while executing action with locked objects: {e}");
					throw;
				}
				finally
				{
					// Release granted locks, also when only part of the objects could be locked.
					UnlockObjects(lockResult.LockedObjects);
				}

				attempts++;

				if (attempts < MaxLockAttempts)
				{
					Thread.Sleep(_sleepTime);
				}
			}
			while (attempts < MaxLockAttempts);

			_logger.Error(this, "Failed to lock all {0} objects after {1} attempts. Remaining objects: {2}", [typeof(T).Name, MaxLockAttempts, string.Join(", ", failedToLockObjects.Select(x => x.Id))]);

			return new LockResult<T>(failedToLockObjects);
		}

		public LockResult<T, K> LockAndExecute<T, K>(ICollection<T> apiObjects, Func<ICollection<T>, ICollection<K>> action) where T : ApiObject
		{
			var result = LockAndExecuteInternal(apiObjects, action);
			return new LockResult<T, K>(result.FailedToLockObjects, result.ActionResults);
		}

		/// <summary>
		/// Locks the objects per group and executes the action on the groups of which every object was locked. A group
		/// that is only partially locked is released and retried as a whole, so the action never sees part of a group.
		/// </summary>
		public LockResult<T> LockGroupsAndExecute<T>(ICollection<ICollection<T>> groups, Action<ICollection<T>> action) where T : ApiObject
		{
			if (groups == null)
			{
				throw new ArgumentNullException(nameof(groups));
			}

			if (action == null)
			{
				throw new ArgumentNullException(nameof(action));
			}

			var remainingGroups = groups.Where(x => x.Count > 0).ToList();
			int attempts = 0;

			while (remainingGroups.Count > 0 && attempts < MaxLockAttempts)
			{
				if (attempts > 0)
				{
					Thread.Sleep(_sleepTime);
				}

				attempts++;

				var lockResult = LockObjects(remainingGroups.SelectMany(x => x).ToList());
				var lockedIds = new HashSet<string>(lockResult.LockedObjects.Select(x => x.LockId));
				var lockedGroups = remainingGroups.Where(x => x.All(y => lockedIds.Contains(y.LockId))).ToList();

				try
				{
					if (lockedGroups.Count > 0)
					{
						action(lockedGroups.SelectMany(x => x).ToList());
					}
				}
				catch (Exception e)
				{
					_logger.Error(this, $"An error occurred while executing action with locked objects: {e}");
					throw;
				}
				finally
				{
					UnlockObjects(lockResult.LockedObjects);
				}

				remainingGroups = remainingGroups.Except(lockedGroups).ToList();
			}

			var failedToLockObjects = remainingGroups.SelectMany(x => x).ToList();
			if (failedToLockObjects.Count > 0)
			{
				_logger.Error(this, "Failed to lock all {0} objects after {1} attempts. Remaining objects: {2}", [typeof(T).Name, MaxLockAttempts, string.Join(", ", failedToLockObjects.Select(x => x.Id))]);
			}

			return new LockResult<T>(failedToLockObjects);
		}

		private LockAndExecuteResult<T, K> LockAndExecuteInternal<T, K>(ICollection<T> apiObjects, Func<ICollection<T>, ICollection<K>> action, TimeSpan? maxWait = null) where T : ApiObject
		{
			var startTime = GetElapsedTime();
			int attempts = 0;
			bool canRetry;
			List<T> remainingObjectsToHandle = new List<T>(apiObjects);
			List<K> allResults = new List<K>();

			do
			{
				var lockResult = LockObjects(remainingObjectsToHandle);
				if (lockResult.LockedObjects.Any())
				{
					try
					{
						var actionResult = action(lockResult.LockedObjects);
						if (actionResult != null)
						{
							allResults.AddRange(actionResult);
						}

						remainingObjectsToHandle = remainingObjectsToHandle.Except(lockResult.LockedObjects).ToList();
					}
					catch (Exception e)
					{
						_logger.Error(this, $"An error occurred while executing action with locked objects: {e}");
						throw;
					}
					finally
					{
						// Release granted locks
						UnlockObjects(lockResult.LockedObjects);
					}
				}

				attempts++;

				// Without a maximum wait, the last attempt is also followed by a sleep.
				var timeLeft = maxWait.HasValue ? startTime + maxWait.Value - GetElapsedTime() : _sleepTime;
				canRetry = maxWait.HasValue ? timeLeft > TimeSpan.Zero : attempts < MaxLockAttempts;

				if (remainingObjectsToHandle.Any() && timeLeft > TimeSpan.Zero)
				{
					// if any remaining objects to lock, wait before retrying
					Sleep(timeLeft < _sleepTime ? timeLeft : _sleepTime);

					// A sleep normally ends slightly late, which must not prevent the last attempt. On an overloaded system
					// it can end so late that the caller no longer expects the action to be executed.
					if (maxWait.HasValue && GetElapsedTime() - startTime > maxWait.Value + _sleepTime)
					{
						canRetry = false;
					}
				}
			}
			while (canRetry && remainingObjectsToHandle.Any());

			if (remainingObjectsToHandle.Any())
			{
				_logger.Error(this, "Failed to lock all {0} objects after {1} attempts. Remaining objects: {2}", [typeof(T).Name, attempts, string.Join(", ", remainingObjectsToHandle.Select(x => x.Id))]);
			}

			return new LockAndExecuteResult<T, K>(remainingObjectsToHandle, allResults);
		}

		private LockManagerApiResult<T> LockObjects<T>(ICollection<T> objectsToLock) where T : ApiObject
		{
			if (!useInMemoryLocks)
			{
				var lockRequests = objectsToLock.Select(x => new LockObjectRequest
				{
					ObjectId = x.LockId,
				});

				var result = _lockapi.LockObjects(lockRequests);
				return new LockManagerApiResult<T>(objectsToLock, result);
			}
			else
			{
				List<string> grantedObjectLocks = new List<string>();
				foreach (var objectToLock in objectsToLock)
				{
					if (lockedObjectIds.TryAdd(objectToLock.LockId))
					{
						grantedObjectLocks.Add(objectToLock.LockId);
					}
				}

				return new LockManagerApiResult<T>(objectsToLock, grantedObjectLocks);
			}
		}

		private void UnlockObjects<T>(ICollection<T> lockedObjects) where T : ApiObject
		{
			if (!useInMemoryLocks)
			{
				var unlockRequests = lockedObjects.Select(x => new UnlockObjectRequest
				{
					ObjectId = x.LockId,
				});

				_lockapi.UnlockObjects(unlockRequests);
			}
			else
			{
				foreach (var lockedObject in lockedObjects)
				{
					lockedObjectIds.TryRemove(lockedObject.LockId);
				}
			}
		}

		public class LockResult<T> where T : ApiObject
		{
			public LockResult(ICollection<T> failedToLockObjects)
			{
				FailedToLockObjects = failedToLockObjects;
			}

			public bool AllLocksGranted => !FailedToLockObjects.Any();

			public ICollection<T> FailedToLockObjects { get; }
		}

		public class LockResult<T, K> : LockResult<T> where T : ApiObject
		{
			public LockResult(ICollection<T> failedToLockObjects, ICollection<K> actionResults) : base(failedToLockObjects)
			{
				ActionResults = actionResults;
			}

			public ICollection<K> ActionResults { get; }
		}

		private sealed class LockAndExecuteResult<T, K> where T : ApiObject
		{
			public LockAndExecuteResult(ICollection<T> failedToLockObjects, ICollection<K> actionResults)
			{
				FailedToLockObjects = failedToLockObjects;
				ActionResults = actionResults;
			}

			public ICollection<T> FailedToLockObjects { get; }

			public ICollection<K> ActionResults { get; }
		}

		private sealed class LockManagerApiResult<T> where T : ApiObject
		{
			public LockManagerApiResult(ICollection<T> objectsToLock, ICollection<string> lockedObjectIds)
			{
				if (objectsToLock == null) throw new ArgumentNullException(nameof(objectsToLock));
				if (lockedObjectIds == null) throw new ArgumentNullException(nameof(lockedObjectIds));

				LockedObjects = objectsToLock.Where(x => lockedObjectIds.Contains(x.LockId)).ToList();
				FailedToLockObjects = objectsToLock.Except(LockedObjects).ToList();
			}

			public LockManagerApiResult(ICollection<T> objectsToLock, ILockObjectsResult result)
			{
				if (objectsToLock == null) throw new ArgumentNullException(nameof(objectsToLock));
				if (result == null) throw new ArgumentNullException(nameof(result));

				LockedObjects = objectsToLock.Where(x => result.LockInfosPerObjectId.TryGetValue(x.LockId.ToString(), out var lockInfo) && lockInfo.IsGranted).ToList();
				FailedToLockObjects = objectsToLock.Except(LockedObjects).ToList();
			}

			public ICollection<T> LockedObjects { get; private set; }

			public ICollection<T> FailedToLockObjects { get; private set; }
		}

		private sealed class LockManagerLoggerFactory : Microsoft.Extensions.Logging.ILoggerFactory
		{
			private readonly ILogger _logger;

			public LockManagerLoggerFactory(ILogger logger)
			{
				_logger = logger ?? throw new ArgumentNullException(nameof(logger));
			}

			public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider)
			{
				// No-op: logging is delegated to the existing _logger instance.
			}

			public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName)
			{
				// Always return the existing logger so all logging goes through _logger.
				return new ApiLogger(_logger);
			}

			public void Dispose()
			{
				// Nothing to dispose.
			}

			private sealed class ApiLogger : Microsoft.Extensions.Logging.ILogger
			{
				private readonly ILogger logger;

				public ApiLogger(ILogger logger)
				{
					this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
				}

				public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
				{
					if (!IsEnabled(logLevel))
					{
						return;
					}

					if (formatter == null)
					{
						throw new ArgumentNullException(nameof(formatter));
					}

					string message = formatter(state, exception);

					if (string.IsNullOrEmpty(message) && exception == null)
					{
						return;
					}

					if (exception != null)
					{
						message = string.IsNullOrEmpty(message)
							? $"Exception: {exception}"
							: $"{message} with exception:{Environment.NewLine}{exception}";
					}

					switch (logLevel)
					{
						case Microsoft.Extensions.Logging.LogLevel.Trace:
						case Microsoft.Extensions.Logging.LogLevel.Debug:
							logger.Debug(message);
							break;
						case Microsoft.Extensions.Logging.LogLevel.Information:
							logger.Information(message);
							break;
						case Microsoft.Extensions.Logging.LogLevel.Warning:
							logger.Warning(message);
							break;
						case Microsoft.Extensions.Logging.LogLevel.Critical:
						case Microsoft.Extensions.Logging.LogLevel.Error:
							logger.Error(message);
							break;
						default:
							// Don't log anything for LogLevel.None
							break;
					}
				}

				public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel)
				{
					return logLevel != Microsoft.Extensions.Logging.LogLevel.None;
				}

				public IDisposable BeginScope<TState>(TState state)
				{
					return NullScope.Instance;
				}

				private sealed class NullScope : IDisposable
				{
					private NullScope()
					{
					}

					public static NullScope Instance { get; } = new NullScope();

					public void Dispose()
					{
					}
				}
			}
		}
	}
}
