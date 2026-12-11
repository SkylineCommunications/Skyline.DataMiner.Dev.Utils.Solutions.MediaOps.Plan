namespace Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation
{
	using System;
	using System.Collections.Generic;

	using Microsoft.Extensions.Logging.Abstractions;

	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi.InterApp.Messages.Locking;
	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi.InterApp.Receiving;
	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.LockManager;
	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.Messages;

	/// <summary>
	/// Simulates the Skyline Lock Manager element that MediaOps Live uses to coordinate orchestration events.
	/// The lock requests sent over InterApp are handled by the same lock manager engine and InterApp receiver
	/// the real element is built with; only the transport (parameter writes on the element) is simulated.
	/// </summary>
	internal sealed class SimulatedLockManager : IReporter
	{
		private const int RequestParameterId = 9000000;
		private const int ResponseParameterId = 9000001;

		private readonly object _syncRoot = new object();
		private readonly SimulatedElement _element;
		private readonly SimulatedDms _dms;
		private readonly ILockManager _lockManager = new Skyline.DataMiner.ConnectorAPI.SkylineLockManager.LockManager.LockManager(logger: NullLogger<Skyline.DataMiner.ConnectorAPI.SkylineLockManager.LockManager.LockManager>.Instance);
		private readonly IInterAppReceiver _receiver = InterAppReceiverFactory.Create();

		public SimulatedLockManager(SimulatedDms dms, SimulatedElement element)
		{
			_dms = dms ?? throw new ArgumentNullException(nameof(dms));
			_element = element ?? throw new ArgumentNullException(nameof(element));
		}

		internal bool TryHandle(SetParameterMessage message, out IEnumerable<DMSMessage> responses)
		{
			responses = Array.Empty<DMSMessage>();

			if (message.DataMinerID != _element.DmaId || message.ElId != _element.ElementId)
			{
				return false;
			}

			switch (message.ParameterId)
			{
				case RequestParameterId:
					lock (_syncRoot)
					{
						_receiver.HandleIncomingInterAppMessage(
							message.Value.StringValue,
							_lockManager,
							this,
							NullLogger.Instance,
							_dms.CreateConnection());
					}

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
			// The simulated element has no listeners that need to know about unlocks.
		}
	}
}
