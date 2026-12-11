namespace RT_MediaOps.Plan.Simulation
{
	using System.Collections.Concurrent;
	using System.Diagnostics;
	using System.Threading.Tasks;

	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi;
	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi.InterApp.Messages.Locking;
	using Skyline.DataMiner.ConnectorAPI.SkylineLockManager.ConnectorApi.InterApp.Messages.Unlocking;
	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Connection;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	/// <summary>
	/// Verifies that the simulated Skyline Lock Manager element behaves towards the real connector API clients
	/// (the ones MediaOps Live uses) like the real element does.
	/// </summary>
	[TestClass]
	[TestCategory("UnitTest")]
	public sealed class SimulatedLockManagerTests
	{
		private const string LockManagerElementName = "MOL Lock Manager";
		private const int UnlockedObjectsParameterId = 200;
		private const string ObjectId = "Job/1";
		private const string OtherObjectId = "Job/2";

		private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

		[TestMethod]
		public void Unlock_PublishesTheReleasedObjectsAsSemicolonSeparatedList()
		{
			var dms = MediaOpsPlanSimulation.Create(installMediaOpsLive: true);
			using (var observer = new UnlockObserver(dms))
			using (var client = new SkylineLockManagerConnectorApi(dms.CreateConnection(), LockManagerElementName))
			{
				Assert.IsTrue(client.LockObjects(new[] { CreateRequest(ObjectId), CreateRequest(OtherObjectId) }).LockInfosPerObjectId.Values.All(x => x.IsGranted));

				client.UnlockObjects(new[] { new UnlockObjectRequest { ObjectId = ObjectId }, new UnlockObjectRequest { ObjectId = OtherObjectId } });

				var unlocked = observer.WaitForUnlocked(2);
				CollectionAssert.AreEquivalent(new[] { ObjectId, OtherObjectId }, unlocked);
			}
		}

		[TestMethod]
		public void Unlock_WaitingClient_IsWokenByTheUnlock()
		{
			var dms = MediaOpsPlanSimulation.Create(installMediaOpsLive: true);
			var waiterConnection = dms.CreateConnection();
			using (var holder = new SkylineLockManagerConnectorApi(dms.CreateConnection(), LockManagerElementName))
			using (var waiter = new SkylineLockManagerConnectorApi(waiterConnection, LockManagerElementName))
			{
				Assert.IsTrue(holder.LockObject(CreateRequest(ObjectId)).LockInfosPerObjectId[ObjectId].IsGranted);

				var waiting = Task.Run(() => waiter.LockObject(CreateRequest(ObjectId), Timeout));

				// The waiting client subscribes to the unlock notifications of the lock manager once its lock was denied.
				SpinWait.SpinUntil(() => waiterConnection.SubscriptionCount > 0, Timeout);
				var stopwatch = Stopwatch.StartNew();
				holder.UnlockObject(new UnlockObjectRequest { ObjectId = ObjectId });

				Assert.IsTrue(waiting.Wait(TimeSpan.FromSeconds(10)), "Expected the waiting client to be woken by the unlock instead of running into its maximum waiting time.");
				Assert.IsTrue(waiting.Result.LockInfosPerObjectId[ObjectId].IsGranted);
				Assert.IsTrue(stopwatch.Elapsed < TimeSpan.FromSeconds(10));
			}
		}

		[TestMethod]
		public void LockLease_Expires_ReleasesTheLockAndPublishesIt()
		{
			var dms = MediaOpsPlanSimulation.Create(installMediaOpsLive: true);
			using (var observer = new UnlockObserver(dms))
			using (var holder = new SkylineLockManagerConnectorApi(dms.CreateConnection(), LockManagerElementName))
			using (var other = new SkylineLockManagerConnectorApi(dms.CreateConnection(), LockManagerElementName))
			{
				var request = CreateRequest(ObjectId);
				request.AutoUnlockTimeSpan = TimeSpan.FromMilliseconds(100);
				Assert.IsTrue(holder.LockObject(request).LockInfosPerObjectId[ObjectId].IsGranted);

				// Nobody sends another request, so only the expiry of the lease itself can release the lock and notify the waiting clients.
				CollectionAssert.AreEqual(new[] { ObjectId }, observer.WaitForUnlocked(1));

				Assert.IsTrue(other.LockObject(CreateRequest(ObjectId)).LockInfosPerObjectId[ObjectId].IsGranted, "Expected the expired lease to have been released.");
			}
		}

		[TestMethod]
		public void LockLease_LongerThanTheMaximumTimerInterval_IsGrantedAndHeldForTheFullLease()
		{
			var dms = MediaOpsPlanSimulation.Create(installMediaOpsLive: true);
			using (var holder = new SkylineLockManagerConnectorApi(dms.CreateConnection(), LockManagerElementName))
			using (var other = new SkylineLockManagerConnectorApi(dms.CreateConnection(), LockManagerElementName))
			{
				var request = CreateRequest(ObjectId);
				request.AutoUnlockTimeSpan = TimeSpan.FromDays(60);

				Assert.IsTrue(holder.LockObject(request).LockInfosPerObjectId[ObjectId].IsGranted);
				Assert.IsFalse(other.LockObject(CreateRequest(ObjectId)).LockInfosPerObjectId[ObjectId].IsGranted, "Expected the lock to be held for the full lease.");
			}
		}

		[TestMethod]
		public void LockLease_LongerThanTheTimerInterval_ExpiresAtTheEndOfTheLeaseAndNotAtTheEndOfTheInterval()
		{
			var dms = MediaOpsPlanSimulation.Create(installMediaOpsLive: true);
			foreach (var lockManager in dms.LockManagers)
			{
				lockManager.MaxTimerInterval = TimeSpan.FromMilliseconds(50);
			}

			using (var observer = new UnlockObserver(dms))
			using (var holder = new SkylineLockManagerConnectorApi(dms.CreateConnection(), LockManagerElementName))
			using (var other = new SkylineLockManagerConnectorApi(dms.CreateConnection(), LockManagerElementName))
			{
				var request = CreateRequest(ObjectId);
				request.AutoUnlockTimeSpan = TimeSpan.FromMilliseconds(1500);
				var stopwatch = Stopwatch.StartNew();
				Assert.IsTrue(holder.LockObject(request).LockInfosPerObjectId[ObjectId].IsGranted);

				// The timer fired several times before the lease ended, which must not have released the lock.
				Thread.Sleep(300);
				Assert.IsFalse(other.LockObject(CreateRequest(ObjectId)).LockInfosPerObjectId[ObjectId].IsGranted);

				CollectionAssert.AreEqual(new[] { ObjectId }, observer.WaitForUnlocked(1));
				Assert.IsTrue(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(1400), "Expected the lease not to be shortened to the timer interval.");
			}
		}

		[TestMethod]
		public void LockAndUnlock_ManyRequests_KeepOneConnectionPerElement()
		{
			var dms = MediaOpsPlanSimulation.Create(installMediaOpsLive: true);
			using (var client = new SkylineLockManagerConnectorApi(dms.CreateConnection(), LockManagerElementName))
			{
				var connectionCount = dms.ConnectionCount;

				for (var i = 0; i < 25; i++)
				{
					Assert.IsTrue(client.LockObject(CreateRequest(ObjectId)).LockInfosPerObjectId[ObjectId].IsGranted);
					client.UnlockObject(new UnlockObjectRequest { ObjectId = ObjectId });
				}

				Assert.AreEqual(connectionCount, dms.ConnectionCount, "Expected the lock requests not to register a connection each.");
			}
		}

		private static LockObjectRequest CreateRequest(string objectId)
		{
			return new LockObjectRequest { ObjectId = objectId };
		}

		// Listens to the parameter on which the lock manager element publishes the released objects.
		private sealed class UnlockObserver : IDisposable
		{
			private readonly SimulatedConnection _connection;
			private readonly BlockingCollection<string> _unlocked = new BlockingCollection<string>();

			public UnlockObserver(SimulatedDms dms)
			{
				_connection = dms.CreateConnection();
				_connection.OnNewMessage += OnNewMessage;
				_connection.AddSubscription("unlocks", new SubscriptionFilterParameter(typeof(ParameterChangeEventMessage), 1, 2, UnlockedObjectsParameterId));
			}

			public List<string> WaitForUnlocked(int count)
			{
				var unlocked = new List<string>();
				while (unlocked.Count < count)
				{
					Assert.IsTrue(_unlocked.TryTake(out var objectId, Timeout), "Expected the released objects to be published.");
					unlocked.Add(objectId);
				}

				return unlocked;
			}

			public void Dispose()
			{
				_connection.OnNewMessage -= OnNewMessage;
			}

			private void OnNewMessage(object sender, NewMessageEventArgs e)
			{
				if (e.Message is ParameterChangeEventMessage change && change.ParameterID == UnlockedObjectsParameterId)
				{
					foreach (var objectId in change.NewValue.StringValue.Split(';'))
					{
						_unlocked.Add(objectId);
					}
				}
			}
		}
	}
}
