namespace Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation
{
	using System;
	using System.Collections.Generic;
	using System.Globalization;

	using Microsoft.Extensions.Logging;

	using Newtonsoft.Json;

	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi;
	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi.InterApp.Messages.Locking;
	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi.InterApp.Receiving;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Connection;

	using ConnectorLockManager = Skyline.DataMiner.ConnectorAPI.SkylineLockManager.LockManager.LockManager;

	/// <summary>
	/// Plays the role of a Skyline Lock Manager element. The InterApp messages that <see cref="SkylineLockManagerConnectorApi"/>
	/// sends to the element are handled by the receiver and the lock logic that the Skyline Lock Manager connector uses itself.
	/// </summary>
	internal sealed class SimulatedLockManager
	{
		internal const string ProtocolName = "Skyline Lock Manager";

		// Parameters of the Skyline Lock Manager connector.
		private const int InterAppReceiveParameterId = 9000000;
		private const int UnlockedObjectIdsParameterId = 200;
		private const int IncomingLockRequestsParameterId = 201;

		private readonly object _syncRoot = new object();

		private readonly SimulatedDms _dms;
		private readonly SimulatedElement _element;

		// Replies are sent as a parameter set on the element of the requester, like the connector does.
		private readonly SimulatedConnection _replyConnection;
		private readonly ConnectorLockManager _lockManager = new ConnectorLockManager();
		private readonly IReporter _reporter;

		public SimulatedLockManager(SimulatedDms dms, SimulatedElement element)
		{
			_dms = dms ?? throw new ArgumentNullException(nameof(dms));
			_element = element ?? throw new ArgumentNullException(nameof(element));

			_replyConnection = dms.CreateConnection();
			_reporter = new Reporter(this);
		}

		/// <summary>
		/// Handles a parameter set on the Lock Manager element.
		/// </summary>
		/// <returns><see langword="false"/> when the parameter set is not meant for this element.</returns>
		public bool TryHandle(SetParameterMessage message)
		{
			if (message.DataMinerID != _element.DmaId || message.ElId != _element.ElementId)
			{
				return false;
			}

			var value = Convert.ToString(message.Value?.InteropValue, CultureInfo.InvariantCulture);

			Publish(message.ParameterId, value);

			if (message.ParameterId == InterAppReceiveParameterId)
			{
				HandleInterAppCall(value);
			}

			return true;
		}

		private void HandleInterAppCall(string rawInterAppCall)
		{
			var logger = new ErrorCapturingLogger();

			lock (_syncRoot)
			{
				// The connector releases the locks whose lease ended on a timer.
				_lockManager.UnlockExpiredObjects();

				InterAppReceiverFactory.Create().HandleIncomingInterAppMessage(rawInterAppCall, _lockManager, _reporter, logger, _replyConnection);
			}

			// The receiver only logs failures, which would make the requester wait for a reply that never comes.
			if (logger.Error != null)
			{
				throw new InvalidOperationException("The simulated Lock Manager could not handle the incoming InterApp message.", logger.Error);
			}
		}

		private void Publish(int parameterId, string value)
		{
			_dms.NotifySubscriptions(new ParameterChangeEventMessage
			{
				DataMinerID = _element.DmaId,
				ElementID = _element.ElementId,
				ParameterID = parameterId,
				NewValue = new ParameterValue(value),
			});
		}

		private sealed class Reporter : IReporter
		{
			private readonly SimulatedLockManager _owner;

			public Reporter(SimulatedLockManager owner)
			{
				_owner = owner;
			}

			public void ReportLockObjectRequest(LockObjectRequest lockObjectRequest)
			{
				_owner.Publish(IncomingLockRequestsParameterId, JsonConvert.SerializeObject(lockObjectRequest));
				_owner.Publish(IncomingLockRequestsParameterId, String.Empty);
			}

			public void ReportUnlockedObjects(IEnumerable<string> unlockedObjectIds)
			{
				_owner.Publish(UnlockedObjectIdsParameterId, String.Join(";", unlockedObjectIds));
				_owner.Publish(UnlockedObjectIdsParameterId, String.Empty);
			}
		}

		private sealed class ErrorCapturingLogger : ILogger
		{
			public Exception Error { get; private set; }

			public IDisposable BeginScope<TState>(TState state) => NullScope.Instance;

			public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

			public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
			{
				if (logLevel >= LogLevel.Error && Error == null)
				{
					Error = exception ?? new InvalidOperationException(formatter(state, exception));
				}
			}

			private sealed class NullScope : IDisposable
			{
				public static readonly NullScope Instance = new NullScope();

				public void Dispose()
				{
				}
			}
		}
	}
}
