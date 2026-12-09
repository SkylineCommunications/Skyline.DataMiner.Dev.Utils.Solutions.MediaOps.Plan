namespace RT_MediaOps.Plan.Simulation
{
	using System;
	using System.Linq;

	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.ResourceManager.Helpers;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Net.ResourceManager.Objects.ResourceAvailability;
	using Skyline.DataMiner.Net.ResponseErrorData;
	using Skyline.DataMiner.Net.SRM.Quarantine;
	using Skyline.DataMiner.Net.Time;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	/// <summary>
	/// Guards that the simulated Resource Manager applies the availability window of a resource the way a real DataMiner
	/// Agent does: a resource can only be booked within its fixed boundaries and, when configured, its rolling window.
	/// </summary>
	[TestClass]
	public sealed class ResourceManagerStoreAvailabilityWindowTests
	{
		[TestMethod]
		public void ReservationOutsideWindowIsRefusedWithQuarantineError()
		{
			var helper = CreateHelper();
			var resourceId = CreateResource(helper, new BasicAvailabilityWindow { AvailableUntil = DateTimeOffset.UtcNow.AddMinutes(-1) });
			var reservation = CreateReservation(resourceId, DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddHours(2));

			helper.AddOrUpdateReservationInstances(reservation);
			var traceData = helper.GetTraceDataLastCall();

			Assert.IsNull(helper.GetReservationInstance(reservation.ID), "Expected the reservation not to be stored.");

			var error = traceData.ErrorData.OfType<ResourceManagerErrorData>().Single();
			Assert.AreEqual(ResourceManagerErrorData.Reason.ReservationUpdateCausedReservationsToGoToQuarantine, error.ErrorReason);

			var quarantined = error.MustBeMovedToQuarantine.Single();
			Assert.AreEqual(reservation.ID, quarantined.ReservationInstance.ID);

			var usage = quarantined.QuarantinedUsages.Single();
			Assert.AreEqual(resourceId, usage.QuarantinedResourceUsage.GUID);

			var trigger = usage.QuarantineTriggers.Single();
			Assert.AreEqual(QuarantineTrigger.Reason.ReservationInstanceUpdated, trigger.QuarantineReason);
			Assert.AreEqual(QuarantineTrigger.ReservationConflictReason.OutsideResourceAvailabilityWindow, trigger.ReservationConflictType);
			Assert.AreEqual(reservation.ID, trigger.ReservationUpdateTrigger.ReservationId);
		}

		[DataTestMethod]
		[DataRow(2d, null, null, 3d, 4d, true, DisplayName = "After AvailableFrom")]
		[DataRow(2d, null, null, 1d, 3d, false, DisplayName = "Starts before AvailableFrom")]
		[DataRow(null, 3d, 5d, 1d, 2d, true, DisplayName = "Fixed end first, range before it")]
		[DataRow(null, 3d, 5d, 1d, 4d, false, DisplayName = "Fixed end first, range past it")]
		[DataRow(null, 5d, 3d, 1d, 2d, true, DisplayName = "Rolling end first, range before it")]
		[DataRow(null, 5d, 3d, 1d, 4d, false, DisplayName = "Rolling end first, range past it")]
		public void UsageIsOnlyAllowedWithinWindow(double? fromHours, double? untilHours, double? rollingHours, double startHours, double endHours, bool expectedAvailable)
		{
			var now = DateTimeOffset.UtcNow;
			var window = new BasicAvailabilityWindow();
			if (fromHours.HasValue)
			{
				window.AvailableFrom = now.AddHours(fromHours.Value);
			}

			if (untilHours.HasValue)
			{
				window.AvailableUntil = now.AddHours(untilHours.Value);
			}

			if (rollingHours.HasValue)
			{
				window.RollingWindowConfiguration = new RollingWindowConfiguration(TimeSpan.FromHours(rollingHours.Value));
			}

			var helper = CreateHelper();
			var resourceId = CreateResource(helper, window);
			var start = now.UtcDateTime.AddHours(startHours);
			var end = now.UtcDateTime.AddHours(endHours);

			var eligible = helper.GetEligibleResources(new EligibleResourceContext
			{
				TimeRange = new TimeRangeUtc(start, end),
				ResourceFilter = ResourceExposers.ID.Equal(resourceId),
			});
			Assert.AreEqual(expectedAvailable, eligible.EligibleResources.Any(x => x.ID == resourceId), "Unexpected eligibility.");

			var reservation = CreateReservation(resourceId, start, end);
			helper.AddOrUpdateReservationInstances(reservation);
			Assert.AreEqual(expectedAvailable, helper.GetReservationInstance(reservation.ID) != null, "Unexpected outcome of the booking.");
		}

		[TestMethod]
		public void RollingWindowIsEvaluatedAtOneMomentPerSubmission()
		{
			var dms = MediaOpsPlanSimulation.Create();
			var helper = new ResourceManagerHelper(dms.CreateConnection().HandleSingleResponseMessage);
			var resourceId = CreateResource(helper, new BasicAvailabilityWindow { RollingWindowConfiguration = new RollingWindowConfiguration(TimeSpan.FromHours(1)) });

			// Every read of the clock moves it a second forward, so a second read within one submission would move the
			// rolling end past the reservation and contradict the first one.
			var now = DateTimeOffset.UtcNow;
			dms.ResourceManagerUtcNow = () => now = now.AddSeconds(1);
			var reservationEnd = now.AddSeconds(1).AddHours(1).AddMilliseconds(500).UtcDateTime;
			var reservation = CreateReservation(resourceId, reservationEnd.AddHours(-1), reservationEnd);

			helper.AddOrUpdateReservationInstances(reservation);
			var traceData = helper.GetTraceDataLastCall();

			Assert.IsNull(helper.GetReservationInstance(reservation.ID), "Expected the reservation past the rolling end not to be stored.");
			Assert.AreEqual(
				ResourceManagerErrorData.Reason.ReservationUpdateCausedReservationsToGoToQuarantine,
				traceData.ErrorData.OfType<ResourceManagerErrorData>().Single().ErrorReason);
		}

		private static Guid CreateResource(ResourceManagerHelper helper, BasicAvailabilityWindow window)
		{
			var resource = new Resource(Guid.NewGuid())
			{
				Name = "Resource",
				MaxConcurrency = 1,
				AvailabilityWindow = window,
			};

			helper.AddOrUpdateResources(resource);
			return resource.ID;
		}

		private static ReservationInstance CreateReservation(Guid resourceId, DateTime start, DateTime end)
		{
			var reservation = new ReservationInstance(new TimeRangeUtc(start, end))
			{
				ID = Guid.NewGuid(),
				Name = "Reservation",
				Status = ReservationStatus.Pending,
			};

			reservation.ResourcesInReservationInstance.Add(new ServiceResourceUsageDefinition
			{
				GUID = resourceId,
				ServiceDefinitionNodeID = 1,
			});

			return reservation;
		}

		private static ResourceManagerHelper CreateHelper()
		{
			var connection = MediaOpsPlanSimulation.Create().CreateConnection();

			return new ResourceManagerHelper(connection.HandleSingleResponseMessage);
		}
	}
}
