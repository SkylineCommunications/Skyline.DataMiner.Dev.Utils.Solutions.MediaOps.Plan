namespace RT_MediaOps.Plan.Simulation
{
	using System;
	using System.Collections.Concurrent;
	using System.Linq;
	using System.Threading;
	using System.Threading.Tasks;

	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.ResourceManager.Helpers;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Net.Time;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	/// <summary>
	/// Guards that the simulated Resource Manager handles concurrent messages like a real DataMiner Agent, which handles
	/// them one at a time. Tests share one simulated agent and run in parallel.
	/// </summary>
	[TestClass]
	public sealed class ResourceManagerStoreConcurrencyTests
	{
		[TestMethod]
		public void ForcedQuarantineWhileOtherReservationsAreSaved_DoesNotFail()
		{
			var dms = MediaOpsPlanSimulation.Create();
			var quarantiningHelper = new ResourceManagerHelper(dms.CreateConnection().HandleSingleResponseMessage);
			var bookingHelper = new ResourceManagerHelper(dms.CreateConnection().HandleSingleResponseMessage);

			var resource = new Resource(Guid.NewGuid()) { Name = "Resource", MaxConcurrency = 1000 };
			quarantiningHelper.AddOrUpdateResources(resource);

			var start = DateTime.UtcNow.AddHours(1);
			var failures = new ConcurrentQueue<Exception>();
			var duration = TimeSpan.FromSeconds(3);

			// Both workers wait for each other before the timed window starts, so a worker that the thread pool starts
			// late does not leave the other one running alone.
			using var ready = new Barrier(2);

			// Forcing a lower concurrency moves the usages of the stored reservation to quarantine, which removes them
			// from its usage list. The other thread enumerates those lists to check its own reservations for conflicts.
			var quarantining = Task.Run(() => Run(ready, failures, duration, () =>
			{
				quarantiningHelper.AddOrUpdateReservationInstances(CreateReservation(resource.ID, start, usageCount: 50));
				resource.MaxConcurrency = 1;
				quarantiningHelper.AddOrUpdateResources(true, [resource]);
				resource.MaxConcurrency = 1000;
				quarantiningHelper.AddOrUpdateResources(true, [resource]);
			}));

			var booking = Task.Run(() => Run(ready, failures, duration, () =>
			{
				var reservation = CreateReservation(resource.ID, start, usageCount: 1);
				bookingHelper.AddOrUpdateReservationInstances(reservation);
				bookingHelper.GetReservationInstance(reservation.ID);
			}));

			Task.WaitAll(quarantining, booking);

			Assert.AreEqual(0, failures.Count, String.Join(Environment.NewLine, failures.Take(3)));
			Assert.IsTrue(quarantining.Result > 0, "The quarantining worker did not run.");
			Assert.IsTrue(booking.Result > 0, "The booking worker did not run.");
		}

		private static int Run(Barrier ready, ConcurrentQueue<Exception> failures, TimeSpan duration, Action action)
		{
			ready.SignalAndWait();

			var stop = DateTime.UtcNow + duration;
			var iterations = 0;
			while (DateTime.UtcNow < stop && failures.IsEmpty)
			{
				try
				{
					action();
					iterations++;
				}
				catch (Exception ex)
				{
					failures.Enqueue(ex);
				}
			}

			return iterations;
		}

		private static ReservationInstance CreateReservation(Guid resourceId, DateTime start, int usageCount)
		{
			var reservation = new ReservationInstance(new TimeRangeUtc(start, start.AddHours(1)))
			{
				ID = Guid.NewGuid(),
				Name = "Reservation",
				Status = ReservationStatus.Pending,
			};

			for (int i = 1; i <= usageCount; i++)
			{
				reservation.ResourcesInReservationInstance.Add(new ServiceResourceUsageDefinition
				{
					GUID = resourceId,
					ServiceDefinitionNodeID = i,
				});
			}

			return reservation;
		}
	}
}
