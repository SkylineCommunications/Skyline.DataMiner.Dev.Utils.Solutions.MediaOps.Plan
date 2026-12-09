namespace RT_MediaOps.Plan.RST.Resources
{
	using System;
	using System.Linq;

	using RT_MediaOps.Plan.Extensions;
	using RT_MediaOps.Plan.RegressionTests;

	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Net.ResourceManager.Objects.ResourceAvailability;
	using Skyline.DataMiner.Net.Time;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;

	using Resource = Skyline.DataMiner.Solutions.MediaOps.Plan.API.Resource;
	using ResourcePool = Skyline.DataMiner.Solutions.MediaOps.Plan.API.ResourcePool;

	[TestClass]
	[TestCategory("IntegrationTest")]
	public sealed class DeprecatedStateTests : IDisposable
	{
		private readonly TestObjectCreator objectCreator;

		public DeprecatedStateTests()
		{
			objectCreator = new TestObjectCreator(TestContext);
		}

		private static IntegrationTestContext TestContext => TestContextManager.SharedTestContext;

		public void Dispose()
		{
			objectCreator.Dispose();
		}

		[TestMethod]
		public void UpdateNameThrowsException()
		{
			var prefix = Guid.NewGuid();
			var name = $"{prefix}_Resource";

			var unmanagedResource = new UnmanagedResource()
			{
				Name = name,
			};

			var resource = objectCreator.CreateResource(unmanagedResource) as Resource;
			Assert.IsNotNull(resource);
			Assert.AreEqual(name, resource.Name);

			// Complete
			resource = TestContext.Api.Resources.Complete(resource.Id);
			var coreResourceId = resource.CoreResourceId;
			Assert.AreNotEqual(Guid.Empty, coreResourceId);

			var coreResource = TestContext.ResourceManagerHelper.GetResource(resource.CoreResourceId);
			Assert.IsNotNull(coreResource);
			Assert.AreEqual(name, coreResource.Name);

			// Deprecate
			var beforeDeprecate = DateTimeOffset.UtcNow;
			resource = TestContext.Api.Resources.Deprecate(resource.Id);
			var afterDeprecate = DateTimeOffset.UtcNow;

			Assert.AreEqual(coreResourceId, resource.CoreResourceId);
			coreResource = TestContext.ResourceManagerHelper.GetResource(resource.CoreResourceId);
			CoreResourceAvailabilityAssert.IsDeprecated(coreResource, beforeDeprecate, afterDeprecate);
			Assert.AreEqual(name, coreResource.Name);

			// Update name
			var updatedName = $"{name}_Updated";
			resource.Name = updatedName;

			MediaOpsException? expectedException = null;
			try
			{
				resource = TestContext.Api.Resources.Update(resource);
			}
			catch (MediaOpsException ex)
			{
				expectedException = ex;
			}

			Assert.IsNotNull(expectedException, "Expected exception was not thrown.");

			var errorMessage = "Not allowed to update a resource in Deprecated state.";
			Assert.AreEqual(errorMessage, expectedException.Message);

			Assert.AreEqual(1, expectedException.TraceData.ErrorData.Count);
			var resourceError = expectedException.TraceData.ErrorData.OfType<ResourceError>().SingleOrDefault();
			Assert.IsNotNull(resourceError);

			var resourceInvalidStateError = resourceError as ResourceInvalidStateError;
			Assert.IsNotNull(resourceInvalidStateError);
			Assert.AreEqual(resource.Id, resourceInvalidStateError.Id);
			Assert.AreEqual(errorMessage, resourceInvalidStateError.ErrorMessage);
		}

		[TestMethod]
		public void DeprecateWithoutCoreResourceThrowsException()
		{
			var prefix = Guid.NewGuid();

			var unmanagedResource = new UnmanagedResource()
			{
				Name = $"{prefix}_Resource",
			};

			var resource = objectCreator.CreateResource(unmanagedResource) as Resource;
			Assert.IsNotNull(resource);

			// Complete
			resource = TestContext.Api.Resources.Complete(resource.Id);
			var coreResourceId = resource.CoreResourceId;
			Assert.AreNotEqual(Guid.Empty, coreResourceId);

			// Remove the CORE resource, the DOM resource keeps its reference to it.
			TestContext.ResourceManagerHelper.RemoveResources(new Skyline.DataMiner.Net.Messages.Resource(coreResourceId));
			Assert.IsNull(TestContext.ResourceManagerHelper.GetResource(coreResourceId));

			// Deprecate
			MediaOpsException? expectedException = null;
			try
			{
				TestContext.Api.Resources.Deprecate(resource.Id);
			}
			catch (MediaOpsException ex)
			{
				expectedException = ex;
			}

			Assert.IsNotNull(expectedException, "Expected exception was not thrown.");

			var errorMessage = $"The linked CORE resource with ID '{coreResourceId}' no longer exists.";
			Assert.AreEqual(errorMessage, expectedException.Message);

			Assert.AreEqual(1, expectedException.TraceData.ErrorData.Count);
			var resourceNotFoundError = expectedException.TraceData.ErrorData.OfType<ResourceNotFoundError>().SingleOrDefault();
			Assert.IsNotNull(resourceNotFoundError);
			Assert.AreEqual(resource.Id, resourceNotFoundError.Id);
			Assert.AreEqual(errorMessage, resourceNotFoundError.ErrorMessage);
		}

		[TestMethod]
		public void BulkDeprecateWithoutCoreResourceThrowsException()
		{
			var prefix = Guid.NewGuid();

			var firstResource = objectCreator.CreateResource(new UnmanagedResource() { Name = $"{prefix}_Resource_1" }) as Resource;
			var secondResource = objectCreator.CreateResource(new UnmanagedResource() { Name = $"{prefix}_Resource_2" }) as Resource;
			Assert.IsNotNull(firstResource);
			Assert.IsNotNull(secondResource);

			// Complete
			var completedResources = TestContext.Api.Resources.Complete(new[] { firstResource.Id, secondResource.Id });
			Assert.AreEqual(2, completedResources.Count);

			var validResource = completedResources.Single(x => x.Id == firstResource.Id);
			var invalidResource = completedResources.Single(x => x.Id == secondResource.Id);

			var coreResourceId = invalidResource.CoreResourceId;
			Assert.AreNotEqual(Guid.Empty, coreResourceId);

			// Remove the CORE resource of one of the resources, the DOM resource keeps its reference to it.
			TestContext.ResourceManagerHelper.RemoveResources(new Skyline.DataMiner.Net.Messages.Resource(coreResourceId));
			Assert.IsNull(TestContext.ResourceManagerHelper.GetResource(coreResourceId));

			// Deprecate
			MediaOpsBulkException<Guid>? expectedException = null;
			try
			{
				TestContext.Api.Resources.Deprecate(new[] { validResource.Id, invalidResource.Id });
			}
			catch (MediaOpsBulkException<Guid> ex)
			{
				expectedException = ex;
			}

			Assert.IsNotNull(expectedException, "Expected exception was not thrown.");

			var errorMessage = $"The linked CORE resource with ID '{coreResourceId}' no longer exists.";
			Assert.AreEqual(errorMessage, expectedException.Message);

			Assert.AreEqual(1, expectedException.Result.UnsuccessfulIds.Count);
			Assert.AreEqual(invalidResource.Id, expectedException.Result.UnsuccessfulIds.Single());

			Assert.AreEqual(1, expectedException.Result.SuccessfulIds.Count);
			Assert.AreEqual(validResource.Id, expectedException.Result.SuccessfulIds.Single());

			Assert.AreEqual(1, expectedException.Result.TraceDataPerItem.Count);
			var traceData = expectedException.Result.TraceDataPerItem[invalidResource.Id];
			Assert.AreEqual(1, traceData.ErrorData.Count);

			var resourceNotFoundError = traceData.ErrorData.OfType<ResourceNotFoundError>().SingleOrDefault();
			Assert.IsNotNull(resourceNotFoundError);
			Assert.AreEqual(invalidResource.Id, resourceNotFoundError.Id);
			Assert.AreEqual(errorMessage, resourceNotFoundError.ErrorMessage);

			// The resource with a valid CORE resource is deprecated, the other one is untouched.
			Assert.AreEqual(ResourceState.Deprecated, TestContext.Api.Resources.Read(validResource.Id).State);
			Assert.AreEqual(ResourceState.Complete, TestContext.Api.Resources.Read(invalidResource.Id).State);
		}

		[TestMethod]
		public void BulkDeprecateWithoutAnyCoreResourceThrowsException()
		{
			var prefix = Guid.NewGuid();

			var firstResource = objectCreator.CreateResource(new UnmanagedResource() { Name = $"{prefix}_Resource_1" }) as Resource;
			var secondResource = objectCreator.CreateResource(new UnmanagedResource() { Name = $"{prefix}_Resource_2" }) as Resource;
			Assert.IsNotNull(firstResource);
			Assert.IsNotNull(secondResource);

			// Complete
			var completedResources = TestContext.Api.Resources.Complete(new[] { firstResource.Id, secondResource.Id });
			Assert.AreEqual(2, completedResources.Count);

			// Remove all CORE resources, the DOM resources keep their reference to them.
			foreach (var completedResource in completedResources)
			{
				Assert.AreNotEqual(Guid.Empty, completedResource.CoreResourceId);
				TestContext.ResourceManagerHelper.RemoveResources(new Skyline.DataMiner.Net.Messages.Resource(completedResource.CoreResourceId));
				Assert.IsNull(TestContext.ResourceManagerHelper.GetResource(completedResource.CoreResourceId));
			}

			// Deprecate
			MediaOpsBulkException<Guid>? expectedException = null;
			try
			{
				TestContext.Api.Resources.Deprecate(completedResources.Select(x => x.Id).ToList());
			}
			catch (MediaOpsBulkException<Guid> ex)
			{
				expectedException = ex;
			}

			Assert.IsNotNull(expectedException, "Expected exception was not thrown.");

			Assert.AreEqual(0, expectedException.Result.SuccessfulIds.Count);
			CollectionAssert.AreEquivalent(
				completedResources.Select(x => x.Id).ToList(),
				expectedException.Result.UnsuccessfulIds.ToList());

			// Reading the message of a bulk exception with more than one failure must not recurse into ToString().
			var message = expectedException.Message;

			foreach (var completedResource in completedResources)
			{
				var traceData = expectedException.Result.TraceDataPerItem[completedResource.Id];
				var resourceNotFoundError = traceData.ErrorData.OfType<ResourceNotFoundError>().SingleOrDefault();
				Assert.IsNotNull(resourceNotFoundError);
				Assert.AreEqual(completedResource.Id, resourceNotFoundError.Id);
				Assert.AreEqual($"The linked CORE resource with ID '{completedResource.CoreResourceId}' no longer exists.", resourceNotFoundError.ErrorMessage);

				StringAssert.Contains(message, resourceNotFoundError.ErrorMessage);

				Assert.AreEqual(ResourceState.Complete, TestContext.Api.Resources.Read(completedResource.Id).State);
			}
		}

		[TestMethod]
		public void RestoreWithoutCoreResourceThrowsException()
		{
			var prefix = Guid.NewGuid();

			var unmanagedResource = new UnmanagedResource()
			{
				Name = $"{prefix}_Resource",
			};

			var resource = objectCreator.CreateResource(unmanagedResource) as Resource;
			Assert.IsNotNull(resource);

			// Complete & deprecate
			resource = TestContext.Api.Resources.Complete(resource.Id);
			var coreResourceId = resource.CoreResourceId;
			Assert.AreNotEqual(Guid.Empty, coreResourceId);

			resource = TestContext.Api.Resources.Deprecate(resource.Id);
			Assert.AreEqual(ResourceState.Deprecated, resource.State);

			// Remove the CORE resource, the DOM resource keeps its reference to it.
			TestContext.ResourceManagerHelper.RemoveResources(new Skyline.DataMiner.Net.Messages.Resource(coreResourceId));
			Assert.IsNull(TestContext.ResourceManagerHelper.GetResource(coreResourceId));

			// Restore
			MediaOpsException? expectedException = null;
			try
			{
				TestContext.Api.Resources.Restore(resource.Id);
			}
			catch (MediaOpsException ex)
			{
				expectedException = ex;
			}

			Assert.IsNotNull(expectedException, "Expected exception was not thrown.");

			var errorMessage = $"The linked CORE resource with ID '{coreResourceId}' no longer exists.";
			Assert.AreEqual(errorMessage, expectedException.Message);

			Assert.AreEqual(1, expectedException.TraceData.ErrorData.Count);
			var resourceNotFoundError = expectedException.TraceData.ErrorData.OfType<ResourceNotFoundError>().SingleOrDefault();
			Assert.IsNotNull(resourceNotFoundError);
			Assert.AreEqual(resource.Id, resourceNotFoundError.Id);
			Assert.AreEqual(errorMessage, resourceNotFoundError.ErrorMessage);
		}

		[TestMethod]
		public void UpdateConcurrencyThrowsException()
		{
			var prefix = Guid.NewGuid();

			var unmanagedResource = new UnmanagedResource()
			{
				Name = $"{prefix}_Resource",
			};
			var resource = objectCreator.CreateResource(unmanagedResource) as Resource;
			Assert.IsNotNull(resource);
			Assert.AreEqual(1, resource.Concurrency);

			// Complete
			resource = TestContext.Api.Resources.Complete(resource.Id);
			var coreResourceId = resource.CoreResourceId;
			Assert.AreNotEqual(Guid.Empty, coreResourceId);

			var coreResource = TestContext.ResourceManagerHelper.GetResource(resource.CoreResourceId);
			Assert.IsNotNull(coreResource);
			Assert.AreEqual(1, coreResource.MaxConcurrency);

			// Deprecate
			var beforeDeprecate = DateTimeOffset.UtcNow;
			resource = TestContext.Api.Resources.Deprecate(resource.Id);
			var afterDeprecate = DateTimeOffset.UtcNow;

			Assert.AreEqual(coreResourceId, resource.CoreResourceId);
			coreResource = TestContext.ResourceManagerHelper.GetResource(resource.CoreResourceId);
			CoreResourceAvailabilityAssert.IsDeprecated(coreResource, beforeDeprecate, afterDeprecate);
			Assert.AreEqual(1, coreResource.MaxConcurrency);

			// Update concurrency
			resource.Concurrency = 2;

			MediaOpsException? expectedException = null;
			try
			{
				resource = TestContext.Api.Resources.Update(resource);
			}
			catch (MediaOpsException ex)
			{
				expectedException = ex;
			}

			Assert.IsNotNull(expectedException, "Expected exception was not thrown.");

			var errorMessage = "Not allowed to update a resource in Deprecated state.";
			Assert.AreEqual(errorMessage, expectedException.Message);

			Assert.AreEqual(1, expectedException.TraceData.ErrorData.Count);
			var resourceError = expectedException.TraceData.ErrorData.OfType<ResourceError>().SingleOrDefault();
			Assert.IsNotNull(resourceError);

			var resourceInvalidStateError = resourceError as ResourceInvalidStateError;
			Assert.IsNotNull(resourceInvalidStateError);
			Assert.AreEqual(resource.Id, resourceInvalidStateError.Id);
			Assert.AreEqual(errorMessage, resourceInvalidStateError.ErrorMessage);
		}

		[TestMethod]
		public void DeprecatedResourceIsNotEligibleUntilRestored()
		{
			var prefix = Guid.NewGuid();
			var resource = CreateCompleteResource($"{prefix}_Resource");
			var timeRange = new TimeRangeUtc(DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddHours(2));

			Assert.IsTrue(IsEligible(resource.CoreResourceId, timeRange), "Expected the completed resource to be eligible.");

			TestContext.Api.Resources.Deprecate(resource.Id);
			Assert.IsFalse(IsEligible(resource.CoreResourceId, timeRange), "Expected the deprecated resource not to be eligible.");

			TestContext.Api.Resources.Restore(resource.Id);
			Assert.IsTrue(IsEligible(resource.CoreResourceId, timeRange), "Expected the restored resource to be eligible again.");
		}

		[TestMethod]
		public void ReservationOnDeprecatedResourceIsNotBooked()
		{
			var prefix = Guid.NewGuid();
			var resource = CreateCompleteResource($"{prefix}_Resource");
			TestContext.Api.Resources.Deprecate(resource.Id);

			var reservation = CreateReservation($"{prefix}_Reservation", resource.CoreResourceId, DateTime.UtcNow.AddHours(1));
			try
			{
				TestContext.ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);

				// Depending on the Agent the reservation is refused or stored in quarantine; it never gets the resource.
				var stored = TestContext.ResourceManagerHelper.GetReservationInstance(reservation.ID);
				Assert.IsTrue(
					stored == null || !stored.ResourcesInReservationInstance.Any(x => x.GUID == resource.CoreResourceId),
					"Expected the deprecated resource not to be booked.");
			}
			finally
			{
				RemoveReservation(reservation.ID);
			}
		}

		[TestMethod]
		public void DeprecateResourceWithEndedReservationKeepsReservation()
		{
			var prefix = Guid.NewGuid();
			var resource = CreateCompleteResource($"{prefix}_Resource");

			var reservation = CreateReservation($"{prefix}_Reservation", resource.CoreResourceId, DateTime.UtcNow.AddHours(-2));
			try
			{
				// A dedicated helper keeps the trace data of this submission, as other tests share the context's helper.
				var submitHelper = TestContext.CreateResourceManagerHelper();
				submitHelper.AddOrUpdateReservationInstances(reservation);
				var submitTraceData = submitHelper.GetTraceDataLastCall();
				if (TestContext.ResourceManagerHelper.GetReservationInstance(reservation.ID) == null)
				{
					Assert.IsTrue(TestContext.UseRealDma, "Expected the simulation to book a reservation in the past.");
					Assert.IsTrue((submitTraceData?.ErrorData?.Count ?? 0) > 0, "Expected the Agent to report why the reservation in the past was not booked.");
					Assert.Inconclusive($"The Agent does not allow booking a reservation in the past: {String.Join("; ", submitTraceData.ErrorData)}");
				}

				// The window ends at the deprecation, so a booking that already ended stays within it.
				resource = TestContext.Api.Resources.Deprecate(resource.Id);
				Assert.AreEqual(ResourceState.Deprecated, resource.State);

				var stored = TestContext.ResourceManagerHelper.GetReservationInstance(reservation.ID);
				Assert.IsNotNull(stored, "Expected the ended reservation to be kept.");
				Assert.IsFalse(stored.IsQuarantined, "Expected the ended reservation not to be quarantined.");
				Assert.IsTrue(stored.ResourcesInReservationInstance.Any(x => x.GUID == resource.CoreResourceId), "Expected the ended reservation to keep the resource.");
			}
			finally
			{
				RemoveReservation(reservation.ID);
			}
		}

		[TestMethod]
		public void DeprecateResourceInUseByReservationOutsidePlanThrowsException()
		{
			var prefix = Guid.NewGuid();
			var resource = CreateCompleteResource($"{prefix}_Resource");

			var reservation = CreateReservation($"{prefix}_Reservation", resource.CoreResourceId, DateTime.UtcNow.AddHours(1));
			try
			{
				TestContext.ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);
				Assert.IsNotNull(TestContext.ResourceManagerHelper.GetReservationInstance(reservation.ID), "Expected the reservation to be booked.");

				// Plan does not know the reservation, so SRM refuses to close the availability window.
				var ex = Assert.ThrowsException<MediaOpsException>(() => TestContext.Api.Resources.Deprecate(resource.Id));
				var error = ex.TraceData.ErrorData.OfType<ResourceUpdateWouldQuarantineJobsError>().SingleOrDefault();
				Assert.IsNotNull(error, $"Expected the update to be refused because of the reservation, but got: {ex.Message}");
				Assert.AreEqual(resource.Id, error.Id);

				Assert.AreEqual(ResourceState.Complete, TestContext.Api.Resources.Read(resource.Id).State);
				CoreResourceAvailabilityAssert.IsAvailable(TestContext.ResourceManagerHelper.GetResource(resource.CoreResourceId));
				Assert.IsFalse(TestContext.ResourceManagerHelper.GetReservationInstance(reservation.ID).IsQuarantined, "Expected the reservation not to be quarantined.");
			}
			finally
			{
				RemoveReservation(reservation.ID);
			}
		}

		[TestMethod]
		public void DeprecateResourceUsedByCanceledFutureJob()
		{
			if (!TestContext.IgnoresCanceledReservationsOnResourceUpdate)
			{
				Assert.Inconclusive("Before DataMiner 10.7.1, SRM refuses to update a resource that is used by a canceled reservation.");
			}

			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = TestContext.Api.ResourcePools.Complete(objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" }));
			var resource = TestContext.Api.Resources.Complete(objectCreator.CreateResource(new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool)));

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime.AddHours(1),
				End = currentTime.AddHours(2),
				PreRollStart = currentTime.AddHours(1),
				PostRollEnd = currentTime.AddHours(2),
			};
			job.NodeGraph.Add(new JobResourceNode(pool, resource));
			job = TestContext.Api.Jobs.SaveAsTentative(objectCreator.CreateJob(job));
			TestContext.Api.Jobs.Cancel(job);

			var beforeDeprecate = DateTimeOffset.UtcNow;
			resource = TestContext.Api.Resources.Deprecate(resource.Id);
			var afterDeprecate = DateTimeOffset.UtcNow;

			Assert.AreEqual(ResourceState.Deprecated, resource.State);
			CoreResourceAvailabilityAssert.IsDeprecated(TestContext.ResourceManagerHelper.GetResource(resource.CoreResourceId), beforeDeprecate, afterDeprecate);
		}

		[TestMethod]
		public void RestoreResourceDeprecatedWithUnavailableMode()
		{
			var prefix = Guid.NewGuid();
			var resource = CreateCompleteResource($"{prefix}_Resource");
			resource = TestContext.Api.Resources.Deprecate(resource.Id);

			// Older versions deprecated a resource by putting its CORE resource in the obsolete Unavailable mode.
			var coreResource = TestContext.ResourceManagerHelper.GetResource(resource.CoreResourceId);
			coreResource.Mode = Skyline.DataMiner.Net.Messages.ResourceMode.Unavailable;
			coreResource.AvailabilityWindow = null;
			var setupHelper = TestContext.CreateResourceManagerHelper();
			setupHelper.AddOrUpdateResources(coreResource);
			var setupTraceData = setupHelper.GetTraceDataLastCall();

			// Without the legacy state, the restore below would only reopen the window and not test the legacy path.
			var legacyCoreResource = TestContext.ResourceManagerHelper.GetResource(resource.CoreResourceId);
			var hasLegacyState = legacyCoreResource.Mode == Skyline.DataMiner.Net.Messages.ResourceMode.Unavailable
				&& (legacyCoreResource.AvailabilityWindow is not BasicAvailabilityWindow window || window.AvailableUntil == DateTimeOffset.MaxValue);
			if (!hasLegacyState)
			{
				Assert.IsTrue(TestContext.UseRealDma, "Expected the simulation to store the obsolete Unavailable mode without an availability window.");
				Assert.Inconclusive($"The Agent does not store the obsolete Unavailable mode, so it cannot hold resources deprecated by older versions: {(setupTraceData == null ? "no trace data" : String.Join("; ", setupTraceData.ErrorData))}");
			}

			resource = TestContext.Api.Resources.Restore(resource.Id);

			Assert.AreEqual(ResourceState.Complete, resource.State);
			CoreResourceAvailabilityAssert.IsAvailable(TestContext.ResourceManagerHelper.GetResource(resource.CoreResourceId));
		}

		private static bool IsEligible(Guid coreResourceId, TimeRangeUtc timeRange)
		{
			var result = TestContext.ResourceManagerHelper.GetEligibleResources(new EligibleResourceContext
			{
				TimeRange = timeRange,
				ResourceFilter = Skyline.DataMiner.Net.Messages.ResourceExposers.ID.Equal(coreResourceId),
			});

			return result.EligibleResources.Any(x => x.ID == coreResourceId);
		}

		private static ReservationInstance CreateReservation(string name, Guid coreResourceId, DateTime start)
		{
			var reservation = new ReservationInstance(new TimeRangeUtc(start, start.AddHours(1)))
			{
				ID = Guid.NewGuid(),
				Name = name,
				Status = ReservationStatus.Pending,
			};

			reservation.ResourcesInReservationInstance.Add(new ServiceResourceUsageDefinition
			{
				GUID = coreResourceId,
				ServiceDefinitionNodeID = 1,
			});

			return reservation;
		}

		private static void RemoveReservation(Guid reservationId)
		{
			var reservation = TestContext.ResourceManagerHelper.GetReservationInstance(reservationId);
			if (reservation != null)
			{
				TestContext.ResourceManagerHelper.RemoveReservationInstances(reservation);
			}
		}

		private Resource CreateCompleteResource(string name)
		{
			var resource = objectCreator.CreateResource(new UnmanagedResource { Name = name });
			return TestContext.Api.Resources.Complete(resource.Id);
		}
	}
}
