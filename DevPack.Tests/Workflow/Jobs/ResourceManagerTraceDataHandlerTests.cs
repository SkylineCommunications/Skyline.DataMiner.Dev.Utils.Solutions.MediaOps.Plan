namespace RT_MediaOps.Plan.Workflow.Jobs
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.ResourceManager;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.ResourceManager.Helpers;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Net.ResponseErrorData;
	using Skyline.DataMiner.Net.SRM.Capabilities;
	using Skyline.DataMiner.Net.SRM.Capacities;
	using Skyline.DataMiner.Net.SRM.Quarantine;
	using Skyline.DataMiner.Net.Time;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.Core;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	using RT_MediaOps.Plan.Simulation;

	using ResourcePool = Skyline.DataMiner.Solutions.MediaOps.Plan.API.ResourcePool;
	using PlanResource = Skyline.DataMiner.Solutions.MediaOps.Plan.API.Resource;
	using CoreReservation = Skyline.DataMiner.Net.ResourceManager.Objects.ReservationInstance;

	/// <summary>
	/// Deterministic, simulation-backed tests for translating core ResourceManager errors into DevPack job resource errors.
	/// A real Resource Studio resource is created so the handler can resolve the core resource id to its DOM counterpart.
	/// </summary>
	[TestClass]
	public sealed class ResourceManagerTraceDataHandlerTests
	{
		private static (IMediaOpsPlanApi Api, PlanResource Resource) CreateContextWithResource()
		{
			var (api, resources) = CreateContextWithResources(1);

			return (api, resources[0]);
		}

		private static (IMediaOpsPlanApi Api, IReadOnlyList<PlanResource> Resources) CreateContextWithResources(int count, int concurrency = 1)
		{
			var dms = MediaOpsPlanSimulation.Create();
			var connection = dms.CreateConnection();
			var api = connection.GetMediaOpsPlanApi();

			var prefix = Guid.NewGuid();

			var pool = api.ResourcePools.Create(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = api.ResourcePools.Complete(pool);

			var resources = new List<PlanResource>();
			for (var i = 0; i < count; i++)
			{
				var resource = new UnmanagedResource { Name = $"{prefix}_Resource{i}", Concurrency = concurrency }.AssignToPool(pool);
				resource = api.Resources.Create(resource);
				resources.Add(api.Resources.Complete(resource));
			}

			return (api, resources);
		}

		private static ResourceManagerErrorData CreateQuarantineError(params QuarantinedUsagesOnSingleReservation[] impactedReservations)
		{
			// The core software leaves SubjectId empty for this reason; everything is reported through MustBeMovedToQuarantine.
			return new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ReservationUpdateCausedReservationsToGoToQuarantine,
				(Guid?)null,
				(Guid?)null,
				new List<Guid>())
			{
				MustBeMovedToQuarantine = impactedReservations.ToList(),
			};
		}

		private static QuarantinedUsagesOnSingleReservation CreateQuarantinedReservation(Guid reservationId, params QuarantinedResourceUsageDefinition[] usages)
		{
			return new QuarantinedUsagesOnSingleReservation
			{
				ReservationInstance = new CoreReservation { ID = reservationId },
				QuarantinedUsages = usages.ToList(),
			};
		}

		private static QuarantinedResourceUsageDefinition CreateQuarantinedUsage(Guid coreResourceId, params Guid[] triggerReservationIds)
		{
			return new QuarantinedResourceUsageDefinition
			{
				QuarantinedResourceUsage = new ResourceUsageDefinition(coreResourceId),
				QuarantineTriggers = triggerReservationIds
					.Select(x => new QuarantineTrigger { ReservationUpdateTrigger = new ReservationDifference { ReservationId = x } })
					.ToList(),
			};
		}

		/// <summary>
		/// Covers use cases 1 and 3, where the core software reports each updated reservation as the one going to quarantine.
		/// Both use cases produce an identical payload.
		/// </summary>
		[TestMethod]
		public void Translate_Quarantine_TriggerIsTheQuarantinedReservation_ReportsResourcePerUpdatedReservation()
		{
			var (api, resources) = CreateContextWithResources(2);

			var jobBReservationId = Guid.NewGuid();
			var jobCReservationId = Guid.NewGuid();

			var error = CreateQuarantineError(
				CreateQuarantinedReservation(jobBReservationId, CreateQuarantinedUsage(resources[0].CoreResourceId, jobBReservationId)),
				CreateQuarantinedReservation(jobCReservationId, CreateQuarantinedUsage(resources[1].CoreResourceId, jobCReservationId)));

			var handler = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api);

			var result = handler.Translate(new[] { error });

			CollectionAssert.AreEquivalent(
				new[] { jobBReservationId, jobCReservationId },
				result.Keys.ToArray(),
				"Expected the translated errors to be keyed by the reservation being updated.");

			Assert.AreEqual(
				resources[0].Id,
				result[jobBReservationId].ErrorData.OfType<JobResourceNotAvailableError>().Single().ResourceId,
				"Expected the DOM resource id to be reported.");
			Assert.AreEqual(
				$"Resource '{resources[0].Name}' is not available during the requested time range.",
				result[jobBReservationId].ErrorData.OfType<JobResourceNotAvailableError>().Single().ErrorMessage,
				"Expected an error message mentioning the unavailable resource.");
			Assert.AreEqual(
				resources[1].Id,
				result[jobCReservationId].ErrorData.OfType<JobResourceNotAvailableError>().Single().ResourceId,
				"Expected the DOM resource id to be reported.");
		}

		/// <summary>
		/// Covers use case 2, where the core software reports a single overlapping reservation that is not being updated.
		/// The unavailable resources still have to be reported on the reservations that are being updated.
		/// </summary>
		[TestMethod]
		public void Translate_Quarantine_TriggerIsAnotherReservation_ReportsResourcePerUpdatedReservation()
		{
			var (api, resources) = CreateContextWithResources(2);

			var jobAReservationId = Guid.NewGuid();
			var jobBReservationId = Guid.NewGuid();
			var jobCReservationId = Guid.NewGuid();

			var error = CreateQuarantineError(
				CreateQuarantinedReservation(
					jobAReservationId,
					CreateQuarantinedUsage(resources[0].CoreResourceId, jobBReservationId),
					CreateQuarantinedUsage(resources[1].CoreResourceId, jobCReservationId)));

			var handler = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api);

			var result = handler.Translate(new[] { error });

			CollectionAssert.AreEquivalent(
				new[] { jobBReservationId, jobCReservationId },
				result.Keys.ToArray(),
				"Expected the translated errors to be keyed by the reservations being updated, not by the quarantined one.");

			Assert.AreEqual(
				resources[0].Id,
				result[jobBReservationId].ErrorData.OfType<JobResourceNotAvailableError>().Single().ResourceId,
				"Expected the DOM resource id to be reported.");
			Assert.AreEqual(
				resources[1].Id,
				result[jobCReservationId].ErrorData.OfType<JobResourceNotAvailableError>().Single().ResourceId,
				"Expected the DOM resource id to be reported.");
		}

		[TestMethod]
		public void Translate_QuarantineErrorWithoutTrigger_FallsBackToSubjectId()
		{
			var (api, resource) = CreateContextWithResource();
			var reservationId = Guid.NewGuid();

			var error = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ReservationUpdateCausedReservationsToGoToQuarantine,
				reservationId,
				(Guid?)null,
				new List<Guid>())
			{
				MustBeMovedToQuarantine = new List<QuarantinedUsagesOnSingleReservation>
				{
					new QuarantinedUsagesOnSingleReservation
					{
						QuarantinedUsages = new List<QuarantinedResourceUsageDefinition>
						{
							new QuarantinedResourceUsageDefinition
							{
								QuarantinedResourceUsage = new ResourceUsageDefinition(resource.CoreResourceId),
							},
						},
					},
				},
			};

			var handler = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api);

			var result = handler.Translate(new[] { error });

			Assert.IsTrue(result.ContainsKey(reservationId), "Expected the translated errors to be keyed by the reservation id.");
			var notAvailable = result[reservationId].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			Assert.AreEqual(resource.Id, notAvailable.ResourceId, "Expected the DOM resource id to be reported.");
		}

		[TestMethod]
		[DataRow(null, DisplayName = "Name field absent")]
		[DataRow("   ", DisplayName = "Name field whitespace")]
		public void Translate_Quarantine_ResourceWithoutName_ReportsResourceIdInErrorMessage(string storedName)
		{
			var (api, resource) = CreateContextWithResource();
			var planApi = (MediaOpsPlanApi)api;
			var reservationId = Guid.NewGuid();

			var domHelper = planApi.DomHelpers.SlcResourceStudioHelper.DomHelper;
			var instance = new ResourceInstance(domHelper.DomInstances.Read(DomInstanceExposers.Id.Equal(resource.Id)).Single());
			instance.ResourceInfo.Name = storedName;
			domHelper.DomInstances.Update(instance.ToInstance());

			var error = CreateQuarantineError(
				CreateQuarantinedReservation(reservationId, CreateQuarantinedUsage(resource.CoreResourceId, reservationId)));

			var result = new ResourceManagerTraceDataHandler(planApi).Translate(new[] { error });

			var notAvailable = result[reservationId].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			Assert.AreEqual(resource.Id, notAvailable.ResourceId, "Expected the DOM resource id to be reported.");
			Assert.AreEqual(
				$"Resource '{resource.Id}' is not available during the requested time range.",
				notAvailable.ErrorMessage,
				"Expected the error message to fall back to the DOM resource id.");
		}

		[TestMethod]
		public void Translate_Quarantine_ConflictingReservationsInPayload_ReportsOneErrorWithConflictingJobs()
		{
			var (api, resource) = CreateContextWithResource();
			var updatedReservationId = Guid.NewGuid();
			var conflictingJobId = Guid.NewGuid();

			var jobReservation = new CoreReservation { ID = Guid.NewGuid() };
			jobReservation.Properties.Add(new KeyValuePair<string, object>("Job ID", conflictingJobId.ToString()));
			var otherReservation = new CoreReservation { ID = Guid.NewGuid() };

			var error = CreateQuarantineError(
				new QuarantinedUsagesOnSingleReservation
				{
					ReservationInstance = jobReservation,
					QuarantinedUsages = new List<QuarantinedResourceUsageDefinition> { CreateQuarantinedUsage(resource.CoreResourceId, updatedReservationId) },
				},
				new QuarantinedUsagesOnSingleReservation
				{
					ReservationInstance = otherReservation,
					QuarantinedUsages = new List<QuarantinedResourceUsageDefinition> { CreateQuarantinedUsage(resource.CoreResourceId, updatedReservationId) },
				});

			var result = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api).Translate(new[] { error });

			var notAvailable = result[updatedReservationId].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			Assert.AreEqual(resource.Id, notAvailable.ResourceId, "Expected the DOM resource id to be reported.");
			CollectionAssert.AreEqual(new[] { conflictingJobId }, notAvailable.ConflictingJobIds.ToArray(), "Expected only the booking of a job to be reported as conflicting job.");
			Assert.AreEqual(
				$"Resource '{resource.Name}' is not available during the requested time range. It is already in use by 2 other booking(s).",
				notAvailable.ErrorMessage,
				"Expected the error message to count all conflicting bookings.");
		}

		[TestMethod]
		public void Translate_Quarantine_AnotherReservationReported_MergesPayloadAndLookup()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 2);
			var planApi = (MediaOpsPlanApi)api;
			var resource = resources[0];
			var start = DateTime.UtcNow.AddHours(1);
			var firstJobId = Guid.NewGuid();
			var secondJobId = Guid.NewGuid();
			CreateStoredReservation(planApi, resource.CoreResourceId, start, 0, 30, firstJobId);
			var second = CreateStoredReservation(planApi, resource.CoreResourceId, start, 10, 20, secondJobId);
			var updated = CreateStoredReservation(planApi, resource.CoreResourceId, start, 5, 8, Guid.NewGuid());

			var usage = CreateQuarantinedUsage(resource.CoreResourceId, updated.ID);
			var submitted = updated.NewTimeRange(new TimeRangeUtc(start.AddMinutes(5), start.AddMinutes(15)));
			var error = CreateQuarantineError(new QuarantinedUsagesOnSingleReservation
			{
				ReservationInstance = second,
				QuarantinedUsages = new List<QuarantinedResourceUsageDefinition> { usage },
			});

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { submitted }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEquivalent(new[] { firstJobId, secondJobId }, notAvailable.ConflictingJobIds.ToArray());
			Assert.AreEqual($"Resource '{resource.Name}' is not available during the requested time range. It is already in use by 2 other booking(s).", notAvailable.ErrorMessage);
		}

		[TestMethod]
		public void Translate_Quarantine_EnrichmentReadFails_PreservesPayloadConflictAndSuccessfulBatchItems()
		{
			var dms = MediaOpsPlanSimulation.Create();
			var connection = new CountingConnection(dms.CreateConnection());
			var planApi = (MediaOpsPlanApi)connection.GetMediaOpsPlanApi();
			var prefix = Guid.NewGuid();
			var pool = planApi.ResourcePools.Create(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = planApi.ResourcePools.Complete(pool);
			var firstResource = planApi.Resources.Create(new UnmanagedResource { Name = $"{prefix}_Resource0" }.AssignToPool(pool));
			firstResource = planApi.Resources.Complete(firstResource);
			var secondResource = planApi.Resources.Create(new UnmanagedResource { Name = $"{prefix}_Resource1" }.AssignToPool(pool));
			secondResource = planApi.Resources.Complete(secondResource);

			var start = DateTime.UtcNow.AddHours(1);
			var refusedJobId = Guid.NewGuid();
			var successfulJobId = Guid.NewGuid();
			var conflictingJobId = Guid.NewGuid();
			var refused = CreateReservation(firstResource.CoreResourceId, start, 0, 20, refusedJobId);
			var successful = CreateReservation(secondResource.CoreResourceId, start, 0, 20, successfulJobId);
			var conflicting = CreateReservation(firstResource.CoreResourceId, start, 0, 20, conflictingJobId);
			var quarantinedReservation = CreateQuarantinedReservation(
				conflicting.ID,
				CreateQuarantinedUsage(firstResource.CoreResourceId, refused.ID));
			quarantinedReservation.ReservationInstance = conflicting;
			var traceData = new TraceData();
			traceData.Add(CreateQuarantineError(quarantinedReservation));

			var helper = new ResourceManagerHelper(_ => new ResourceManagerResponseMessage
			{
				Success = true,
				ReservationInstances = new List<CoreReservation> { successful },
				TraceData = traceData,
			});
			connection.FailNextMessageWhen = message => message.GetType().ToString().IndexOf(
				typeof(CoreReservation).Name,
				StringComparison.OrdinalIgnoreCase) >= 0;

			var succeeded = helper.TryCreateOrUpdateReservationInstancesInBatches(
				new[] { refused, successful },
				out var result,
				traceDataHandlerFactory: (submitted, persisted) => new ResourceManagerTraceDataHandler(planApi, submitted, persisted));

			Assert.IsTrue(connection.FailureTriggered, "Expected the reservation-enrichment read to fail.");
			Assert.IsFalse(succeeded, "Expected the refused reservation to keep the batch unsuccessful.");
			CollectionAssert.AreEquivalent(new[] { successful.ID }, result.SuccessfulIds.ToArray(), "Expected the successful reservation to remain in the batch result.");
			CollectionAssert.AreEquivalent(new[] { refused.ID }, result.UnsuccessfulIds.ToArray(), "Expected only the refused reservation to remain unsuccessful.");

			var notAvailable = result.TraceDataPerItem[refused.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEqual(new[] { conflictingJobId }, notAvailable.ConflictingJobIds.ToArray(), "Expected the payload's known conflict to survive the failed enrichment read.");
		}

		[TestMethod]
		public void UpdateJob_IdOnlyTrigger_ReportsAllConcurrencyContributors()
		{
			var api = MediaOpsPlanSimulation.Create().CreateConnection().GetMediaOpsPlanApi();
			var pool = api.ResourcePools.Create(new ResourcePool { Name = Guid.NewGuid().ToString() });
			pool = api.ResourcePools.Complete(pool);
			var resource = api.Resources.Create(new UnmanagedResource { Name = Guid.NewGuid().ToString(), Concurrency = 2 }.AssignToPool(pool));
			resource = api.Resources.Complete(resource);
			var start = DateTime.UtcNow.AddHours(1);
			start = start.AddTicks(-(start.Ticks % TimeSpan.TicksPerSecond));

			Job CreateJob(int from, int to)
			{
				var job = new Job
				{
					Name = Guid.NewGuid().ToString(),
					Start = start.AddMinutes(from),
					End = start.AddMinutes(to),
					PreRollStart = start.AddMinutes(from),
					PostRollEnd = start.AddMinutes(to),
				};
				job.NodeGraph.Add(new JobResourceNode(pool, resource));
				return api.Jobs.SaveAsTentative(api.Jobs.Create(job));
			}

			var spanning = CreateJob(0, 30);
			var later = CreateJob(10, 20);
			var updated = CreateJob(5, 8);
			updated.End = start.AddMinutes(15);
			updated.PostRollEnd = start.AddMinutes(15);

			var exception = Assert.ThrowsException<MediaOpsException>(() => api.Jobs.Update(updated));
			var error = exception.TraceData.ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEquivalent(new[] { spanning.Id, later.Id }, error.ConflictingJobIds.ToArray());
		}

		[TestMethod]
		public void Translate_Quarantine_UpdatedReservationReported_UsesTriggerRangeAndExcludesNonConflicts()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 2);
			var planApi = (MediaOpsPlanApi)api;
			var resource = resources[0];
			var start = DateTime.UtcNow.AddHours(1);
			var updated = CreateStoredReservation(planApi, resource.CoreResourceId, start, 5, 8, Guid.NewGuid());
			var firstJobId = Guid.NewGuid();
			var extensionJobId = Guid.NewGuid();
			CreateStoredReservation(planApi, resource.CoreResourceId, start, 0, 30, firstJobId);
			CreateStoredReservation(planApi, resource.CoreResourceId, start, 10, 14, extensionJobId);
			CreateStoredReservation(planApi, resource.CoreResourceId, start, 5, 15, Guid.NewGuid(), ReservationStatus.Ended);
			CreateStoredReservation(planApi, resource.CoreResourceId, start, 5, 15, Guid.NewGuid(), ReservationStatus.Canceled);
			CreateStoredReservation(planApi, resource.CoreResourceId, start, 5, 15, Guid.NewGuid(), ReservationStatus.Interrupted);
			CreateStoredReservation(planApi, resource.CoreResourceId, start, 0, 5, Guid.NewGuid());
			CreateStoredReservation(planApi, resource.CoreResourceId, start, 15, 20, Guid.NewGuid());

			var usage = CreateQuarantinedUsage(resource.CoreResourceId, updated.ID);
			usage.QuarantineTriggers.Single().ReservationUpdateTrigger.NewTimeRange = new TimeRangeUtc(start.AddMinutes(5), start.AddMinutes(15));
			var error = CreateQuarantineError(new QuarantinedUsagesOnSingleReservation
			{
				ReservationInstance = updated,
				QuarantinedUsages = new List<QuarantinedResourceUsageDefinition> { usage },
			});

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEquivalent(new[] { firstJobId, extensionJobId }, notAvailable.ConflictingJobIds.ToArray());
			Assert.AreEqual($"Resource '{resource.Name}' is not available during the requested time range. It is already in use by 2 other booking(s).", notAvailable.ErrorMessage);
		}

		[TestMethod]
		public void Translate_Quarantine_TimeDependentCapability_CompleteCapacityWithoutResourceCapacities_ExcludesCompatibleOverlaps()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 3);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var capabilityId = Guid.NewGuid();
			var coreResource = planApi.CoreHelpers.ResourceManagerHelper.GetResource(resourceId);
			coreResource.Capacities.Clear();
			coreResource.Capabilities.Add(new ResourceCapability(capabilityId) { IsTimeDynamic = true, Value = new Skyline.DataMiner.Net.Profiles.CapabilityParameterValue() });
			planApi.CoreHelpers.ResourceManagerHelper.AddOrUpdateResources(coreResource);

			var start = DateTime.UtcNow.AddHours(1);
			var compatibleJobId = Guid.NewGuid();
			var blockingJobId = Guid.NewGuid();
			CreateStoredReservation(planApi, resourceId, start, 0, 10, compatibleJobId, capabilityId: capabilityId, capabilityValue: "A", usesCompleteCapacity: true);
			CreateStoredReservation(planApi, resourceId, start, 10, 20, blockingJobId, capabilityId: capabilityId, capabilityValue: "B");
			var updated = CreateReservation(resourceId, start, 0, 5, Guid.NewGuid(), capabilityId: capabilityId, capabilityValue: "A");
			var submitted = updated.NewTimeRange(new TimeRangeUtc(start, start.AddMinutes(20)));
			var usage = CreateQuarantinedUsage(resourceId, updated.ID);
			usage.QuarantineTriggers.Single().ReservationUpdateTrigger.NewTimeRange = submitted.TimeRange;
			var error = CreateQuarantineError(new QuarantinedUsagesOnSingleReservation
			{
				ReservationInstance = updated,
				QuarantinedUsages = new List<QuarantinedResourceUsageDefinition> { usage },
			});

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { submitted }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEqual(new[] { blockingJobId }, notAvailable.ConflictingJobIds.ToArray());
			Assert.AreEqual($"Resource '{resources[0].Name}' is not available during the requested time range. It is already in use by 1 other booking(s).", notAvailable.ErrorMessage);
		}

		[TestMethod]
		public void Translate_Quarantine_Concurrency_AllUsageConsumesFullConcurrency()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 3);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var start = DateTime.UtcNow.AddHours(1);
			var blockingJobId = Guid.NewGuid();
			CreateStoredReservation(planApi, resourceId, start, 0, 20, blockingJobId, concurrencyUsageType: ConcurrencyUsageType.All);
			var updated = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid());
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEqual(new[] { blockingJobId }, notAvailable.ConflictingJobIds.ToArray());
		}

		[TestMethod]
		public void Translate_Quarantine_Concurrency_AllRequestedUsageConsumesFullConcurrency()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 3);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var start = DateTime.UtcNow.AddHours(1);
			var blockingJobId = Guid.NewGuid();
			CreateStoredReservation(planApi, resourceId, start, 0, 20, blockingJobId);
			var updated = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid(), concurrencyUsageType: ConcurrencyUsageType.All);
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEqual(new[] { blockingJobId }, notAvailable.ConflictingJobIds.ToArray());
		}

		[TestMethod]
		public void Translate_Quarantine_Concurrency_MaximumCapacityDoesNotOverflow()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: int.MaxValue);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var start = DateTime.UtcNow.AddHours(1);
			var blockingJobId = Guid.NewGuid();
			CreateStoredReservation(planApi, resourceId, start, 0, 20, blockingJobId, concurrencyUsageType: ConcurrencyUsageType.All);
			var updated = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid());
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEqual(new[] { blockingJobId }, notAvailable.ConflictingJobIds.ToArray());
		}

		[TestMethod]
		public void Translate_Quarantine_Concurrency_NoneUsageIsNotReportedAsBlocker()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 1);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var start = DateTime.UtcNow.AddHours(1);
			var blockingJobId = Guid.NewGuid();
			CreateStoredReservation(planApi, resourceId, start, 0, 20, blockingJobId);
			var nonBlocking = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid(), concurrencyUsageType: ConcurrencyUsageType.None);
			var updated = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid());
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }, new[] { nonBlocking }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEqual(new[] { blockingJobId }, notAvailable.ConflictingJobIds.ToArray());
		}

		[TestMethod]
		public void Translate_Quarantine_Concurrency_NoneRequestedUsageDoesNotConflict()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 1);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var start = DateTime.UtcNow.AddHours(1);
			var blockingJobId = Guid.NewGuid();
			CreateStoredReservation(planApi, resourceId, start, 0, 20, blockingJobId);
			var updated = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid(), concurrencyUsageType: ConcurrencyUsageType.None);
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			Assert.AreEqual(0, notAvailable.ConflictingJobIds.Count);
		}

		[TestMethod]
		public void Translate_Quarantine_CompleteCapacityPlainUsageCandidate_ReportsBooking()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 3);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var capacity = planApi.Capacities.Create(new NumberCapacity
			{
				Name = Guid.NewGuid().ToString(),
				RangeMin = 0,
				RangeMax = 100,
			});
			var coreResource = planApi.CoreHelpers.ResourceManagerHelper.GetResource(resourceId);
			coreResource.Capacities.Add(new MultiResourceCapacity
			{
				CapacityProfileID = capacity.Id,
				Value = new Skyline.DataMiner.Net.Profiles.CapacityParameterValue { MaxDecimalQuantity = 10 },
			});
			planApi.CoreHelpers.ResourceManagerHelper.AddOrUpdateResources(true, new[] { coreResource });

			var start = DateTime.UtcNow.AddHours(1);
			var usage = new ResourceUsageDefinition { GUID = resourceId, UsesCompleteCapacity = true };
			CreateStoredPlainReservation(planApi, start, 0, 20, usage);
			var updated = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid(), capacityId: capacity.Id, capacityQuantity: 5);
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			Assert.AreEqual($"Resource '{resources[0].Name}' is not available during the requested time range. It is already in use by 1 other booking(s).", notAvailable.ErrorMessage);
			Assert.AreEqual(0, notAvailable.ConflictingJobIds.Count);
		}

		[TestMethod]
		public void Translate_Quarantine_NumberCapacityPlainUsageCandidate_ReportsBooking()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 3);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var capacity = planApi.Capacities.Create(new NumberCapacity
			{
				Name = Guid.NewGuid().ToString(),
				RangeMin = 0,
				RangeMax = 100,
			});
			var coreResource = planApi.CoreHelpers.ResourceManagerHelper.GetResource(resourceId);
			coreResource.Capacities.Add(new MultiResourceCapacity
			{
				CapacityProfileID = capacity.Id,
				Value = new Skyline.DataMiner.Net.Profiles.CapacityParameterValue { MaxDecimalQuantity = 10 },
			});
			planApi.CoreHelpers.ResourceManagerHelper.AddOrUpdateResources(true, new[] { coreResource });

			var start = DateTime.UtcNow.AddHours(1);
			var usage = new ResourceUsageDefinition { GUID = resourceId };
			usage.RequiredCapacities.Add(new MultiResourceCapacityUsage(capacity.Id, 6));
			CreateStoredPlainReservation(planApi, start, 0, 20, usage);
			var updated = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid(), capacityId: capacity.Id, capacityQuantity: 5);
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			Assert.AreEqual($"Resource '{resources[0].Name}' is not available during the requested time range. It is already in use by 1 other booking(s).", notAvailable.ErrorMessage);
			Assert.AreEqual(0, notAvailable.ConflictingJobIds.Count);
		}

		[TestMethod]
		public void Translate_Quarantine_TimeDependentCapabilityPlainUsageCandidate_ReportsBooking()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 3);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var capabilityId = Guid.NewGuid();
			var coreResource = planApi.CoreHelpers.ResourceManagerHelper.GetResource(resourceId);
			coreResource.Capabilities.Add(new ResourceCapability(capabilityId)
			{
				IsTimeDynamic = true,
				Value = new Skyline.DataMiner.Net.Profiles.CapabilityParameterValue(),
			});
			planApi.CoreHelpers.ResourceManagerHelper.AddOrUpdateResources(coreResource);

			var start = DateTime.UtcNow.AddHours(1);
			var usage = new ResourceUsageDefinition { GUID = resourceId };
			usage.RequiredCapabilities.Add(new ResourceCapabilityUsage { CapabilityProfileID = capabilityId, RequiredString = "B" });
			CreateStoredPlainReservation(planApi, start, 0, 20, usage);
			var updated = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid(), capabilityId: capabilityId, capabilityValue: "A");
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			Assert.AreEqual($"Resource '{resources[0].Name}' is not available during the requested time range. It is already in use by 1 other booking(s).", notAvailable.ErrorMessage);
			Assert.AreEqual(0, notAvailable.ConflictingJobIds.Count);
		}

		[TestMethod]
		public void Translate_Quarantine_FailedBatchUpdate_UsesPersistedCandidate()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 1);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var start = DateTime.UtcNow.AddHours(1);
			var blockingJobId = Guid.NewGuid();
			var storedCandidate = CreateStoredReservation(planApi, resourceId, start, 0, 20, blockingJobId);
			var failedUpdate = new CoreReservation(new TimeRangeUtc(start, start.AddMinutes(20)))
			{
				ID = storedCandidate.ID,
				Name = storedCandidate.Name,
				Status = ReservationStatus.Pending,
			};
			var updated = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid());
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated, failedUpdate }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEqual(new[] { blockingJobId }, notAvailable.ConflictingJobIds.ToArray());
		}

		[TestMethod]
		public void Translate_Quarantine_PersistedCandidateNotInLookup_ReportsConflict()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 1);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var start = DateTime.UtcNow.AddHours(1);
			var blockingJobId = Guid.NewGuid();
			var persistedCandidate = CreateReservation(resourceId, start, 0, 20, blockingJobId);
			var updated = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid());
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }, new[] { persistedCandidate }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEqual(new[] { blockingJobId }, notAvailable.ConflictingJobIds.ToArray());
			Assert.AreEqual($"Resource '{resources[0].Name}' is not available during the requested time range. It is already in use by 1 other booking(s).", notAvailable.ErrorMessage);
		}

		[TestMethod]
		public void Translate_Quarantine_PersistedVersionReplacesStaleLookupCandidate()
		{
			var (api, resources) = CreateContextWithResources(2, concurrency: 1);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var start = DateTime.UtcNow.AddHours(1);
			var staleJobId = Guid.NewGuid();
			var staleCandidate = CreateStoredReservation(planApi, resourceId, start, 0, 20, staleJobId);
			var persistedVersion = CreateReservation(resources[1].CoreResourceId, start, 0, 20, staleJobId);
			persistedVersion.ID = staleCandidate.ID;
			var updated = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid());
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }, new[] { persistedVersion }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			Assert.AreEqual(0, notAvailable.ConflictingJobIds.Count);
		}

		[TestMethod]
		public void Translate_Quarantine_Concurrency_ExcludesBookingsOutsideOverloadedPeriod()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 2);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var start = DateTime.UtcNow.AddHours(1);
			CreateStoredReservation(planApi, resourceId, start, 0, 10, Guid.NewGuid());
			var firstBlocker = Guid.NewGuid();
			var secondBlocker = Guid.NewGuid();
			CreateStoredReservation(planApi, resourceId, start, 10, 20, firstBlocker);
			CreateStoredReservation(planApi, resourceId, start, 15, 25, secondBlocker);
			var updated = CreateStoredReservation(planApi, resourceId, start, -5, 0, Guid.NewGuid());
			var submitted = updated.NewTimeRange(new TimeRangeUtc(start, start.AddMinutes(20)));
			var usage = CreateQuarantinedUsage(resourceId, updated.ID);
			var error = CreateQuarantineError(new QuarantinedUsagesOnSingleReservation
			{
				ReservationInstance = updated,
				QuarantinedUsages = new List<QuarantinedResourceUsageDefinition> { usage },
			});

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { submitted }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEquivalent(new[] { firstBlocker, secondBlocker }, notAvailable.ConflictingJobIds.ToArray());
		}

		[TestMethod]
		public void Translate_Quarantine_SharedNumberCapacity_ReportsOnlyCapacityContributors()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 3);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var capacity = planApi.Capacities.Create(new NumberCapacity
			{
				Name = Guid.NewGuid().ToString(),
				RangeMin = 0,
				RangeMax = 100,
			});
			var coreResource = planApi.CoreHelpers.ResourceManagerHelper.GetResource(resourceId);
			coreResource.Capacities.Add(new MultiResourceCapacity
			{
				CapacityProfileID = capacity.Id,
				Value = new Skyline.DataMiner.Net.Profiles.CapacityParameterValue { MaxDecimalQuantity = 10 },
			});
			planApi.CoreHelpers.ResourceManagerHelper.AddOrUpdateResources(true, new[] { coreResource });

			var start = DateTime.UtcNow.AddHours(1);
			var blockingJobId = Guid.NewGuid();
			CreateStoredReservation(planApi, resourceId, start, 0, 10, blockingJobId, capacityId: capacity.Id, capacityQuantity: 6);
			CreateStoredReservation(planApi, resourceId, start, 10, 20, Guid.NewGuid(), capacityId: capacity.Id, capacityQuantity: 1);
			var updated = CreateStoredReservation(planApi, resourceId, start, 0, 20, Guid.NewGuid(), capacityId: capacity.Id, capacityQuantity: 2);
			updated.ResourcesInReservationInstance.OfType<ServiceResourceUsageDefinition>().Single().RequiredCapacities.Single().DecimalQuantity = 5;
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEqual(new[] { blockingJobId }, notAvailable.ConflictingJobIds.ToArray());
			Assert.AreEqual($"Resource '{resources[0].Name}' is not available during the requested time range. It is already in use by 1 other booking(s).", notAvailable.ErrorMessage);
		}

		[TestMethod]
		public void Translate_Quarantine_SharedNumberCapacity_ReportsAllConcurrentContributors()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 3);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var capacity = planApi.Capacities.Create(new NumberCapacity
			{
				Name = Guid.NewGuid().ToString(),
				RangeMin = 0,
				RangeMax = 100,
			});
			var coreResource = planApi.CoreHelpers.ResourceManagerHelper.GetResource(resourceId);
			coreResource.Capacities.Add(new MultiResourceCapacity
			{
				CapacityProfileID = capacity.Id,
				Value = new Skyline.DataMiner.Net.Profiles.CapacityParameterValue { MaxDecimalQuantity = 10 },
			});
			planApi.CoreHelpers.ResourceManagerHelper.AddOrUpdateResources(true, new[] { coreResource });

			var start = DateTime.UtcNow.AddHours(1);
			var firstBlocker = Guid.NewGuid();
			var secondBlocker = Guid.NewGuid();
			CreateStoredReservation(planApi, resourceId, start, 0, 20, firstBlocker, capacityId: capacity.Id, capacityQuantity: 3);
			CreateStoredReservation(planApi, resourceId, start, 0, 20, secondBlocker, capacityId: capacity.Id, capacityQuantity: 3);
			var updated = CreateStoredReservation(planApi, resourceId, start, 0, 20, Guid.NewGuid(), capacityId: capacity.Id, capacityQuantity: 2);
			updated.ResourcesInReservationInstance.OfType<ServiceResourceUsageDefinition>().Single().RequiredCapacities.Single().DecimalQuantity = 5;
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEquivalent(new[] { firstBlocker, secondBlocker }, notAvailable.ConflictingJobIds.ToArray());
			Assert.AreEqual($"Resource '{resources[0].Name}' is not available during the requested time range. It is already in use by 2 other booking(s).", notAvailable.ErrorMessage);
		}

		[TestMethod]
		public void Translate_Quarantine_SharedNumberCapacity_DoesNotCombineDisjointUsages()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 3);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var capacity = planApi.Capacities.Create(new NumberCapacity
			{
				Name = Guid.NewGuid().ToString(),
				RangeMin = 0,
				RangeMax = 100,
			});
			var coreResource = planApi.CoreHelpers.ResourceManagerHelper.GetResource(resourceId);
			coreResource.Capacities.Add(new MultiResourceCapacity
			{
				CapacityProfileID = capacity.Id,
				Value = new Skyline.DataMiner.Net.Profiles.CapacityParameterValue { MaxDecimalQuantity = 10 },
			});
			planApi.CoreHelpers.ResourceManagerHelper.AddOrUpdateResources(true, new[] { coreResource });

			var start = DateTime.UtcNow.AddHours(1);
			CreateStoredReservation(planApi, resourceId, start, 0, 10, Guid.NewGuid(), capacityId: capacity.Id, capacityQuantity: 3);
			CreateStoredReservation(planApi, resourceId, start, 10, 20, Guid.NewGuid(), capacityId: capacity.Id, capacityQuantity: 3);
			var updated = CreateStoredReservation(planApi, resourceId, start, 0, 20, Guid.NewGuid(), capacityId: capacity.Id, capacityQuantity: 2);
			updated.ResourcesInReservationInstance.OfType<ServiceResourceUsageDefinition>().Single().RequiredCapacities.Single().DecimalQuantity = 5;
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			Assert.AreEqual(0, notAvailable.ConflictingJobIds.Count);
		}

		[TestMethod]
		public void Translate_Quarantine_CompleteCapacityCandidate_ReportsConflictingJob()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 3);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var capacity = planApi.Capacities.Create(new NumberCapacity
			{
				Name = Guid.NewGuid().ToString(),
				RangeMin = 0,
				RangeMax = 100,
			});
			var coreResource = planApi.CoreHelpers.ResourceManagerHelper.GetResource(resourceId);
			coreResource.Capacities.Add(new MultiResourceCapacity
			{
				CapacityProfileID = capacity.Id,
				Value = new Skyline.DataMiner.Net.Profiles.CapacityParameterValue { MaxDecimalQuantity = 10 },
			});
			planApi.CoreHelpers.ResourceManagerHelper.AddOrUpdateResources(true, new[] { coreResource });

			var start = DateTime.UtcNow.AddHours(1);
			var blockingJobId = Guid.NewGuid();
			CreateStoredReservation(planApi, resourceId, start, 0, 20, blockingJobId, usesCompleteCapacity: true);
			var updated = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid(), capacityId: capacity.Id, capacityQuantity: 5);
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEqual(new[] { blockingJobId }, notAvailable.ConflictingJobIds.ToArray());
		}

		[TestMethod]
		public void Translate_Quarantine_CompleteCapacityRequest_ReportsConflictingJob()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 3);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var capacity = planApi.Capacities.Create(new RangeCapacity
			{
				Name = Guid.NewGuid().ToString(),
				RangeMin = 0,
				RangeMax = 100,
			});
			var coreResource = planApi.CoreHelpers.ResourceManagerHelper.GetResource(resourceId);
			coreResource.Capacities.Add(new MultiResourceCapacity
			{
				CapacityProfileID = capacity.Id,
				Value = new Skyline.DataMiner.Net.Profiles.CapacityParameterValue { MinDecimalQuantity = 0, MaxDecimalQuantity = 100 },
			});
			planApi.CoreHelpers.ResourceManagerHelper.AddOrUpdateResources(true, new[] { coreResource });

			var start = DateTime.UtcNow.AddHours(1);
			var blockingJobId = Guid.NewGuid();
			CreateStoredReservation(planApi, resourceId, start, 0, 20, blockingJobId, capacityId: capacity.Id, capacityQuantity: 10, capacityRangeStart: 20);
			var updated = CreateReservation(resourceId, start, 0, 20, Guid.NewGuid(), usesCompleteCapacity: true);
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEqual(new[] { blockingJobId }, notAvailable.ConflictingJobIds.ToArray());
		}

		[TestMethod]
		public void Translate_Quarantine_SplitReservationLookup_DoesNotDuplicateCapacityUsage()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 3);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var capacity = planApi.Capacities.Create(new NumberCapacity
			{
				Name = Guid.NewGuid().ToString(),
				RangeMin = 0,
				RangeMax = 100,
			});
			var coreResource = planApi.CoreHelpers.ResourceManagerHelper.GetResource(resourceId);
			coreResource.Capacities.Add(new MultiResourceCapacity
			{
				CapacityProfileID = capacity.Id,
				Value = new Skyline.DataMiner.Net.Profiles.CapacityParameterValue { MaxDecimalQuantity = 10 },
			});
			planApi.CoreHelpers.ResourceManagerHelper.AddOrUpdateResources(true, new[] { coreResource });

			var start = DateTime.UtcNow.AddHours(1);
			const int filterCount = 334;
			CreateStoredReservation(planApi, resourceId, start, 0, filterCount, Guid.NewGuid(), capacityId: capacity.Id, capacityQuantity: 4);
			var updatedReservations = new List<CoreReservation>();
			var quarantinedReservations = new List<QuarantinedUsagesOnSingleReservation>();

			// Each lookup filter has three clauses; 334 filters force the lookup query to split.
			for (var i = 0; i < filterCount; i++)
			{
				var updated = CreateReservation(resourceId, start, i, i + 1, Guid.NewGuid(), capacityId: capacity.Id, capacityQuantity: 3);
				updatedReservations.Add(updated);
				quarantinedReservations.Add(CreateQuarantinedReservation(
					updated.ID,
					CreateQuarantinedUsage(resourceId, updated.ID)));
			}

			var error = CreateQuarantineError(quarantinedReservations.ToArray());
			var result = new ResourceManagerTraceDataHandler(planApi, updatedReservations).Translate(new[] { error });

			var notAvailable = result[updatedReservations[0].ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			Assert.AreEqual(0, notAvailable.ConflictingJobIds.Count);
		}

		[TestMethod]
		public void Translate_Quarantine_OverlappingRangeCapacity_ReportsOnlyCapacityContributors()
		{
			var (api, resources) = CreateContextWithResources(1, concurrency: 3);
			var planApi = (MediaOpsPlanApi)api;
			var resourceId = resources[0].CoreResourceId;
			var capacity = planApi.Capacities.Create(new RangeCapacity
			{
				Name = Guid.NewGuid().ToString(),
				RangeMin = 0,
				RangeMax = 100,
			});
			var coreResource = planApi.CoreHelpers.ResourceManagerHelper.GetResource(resourceId);
			coreResource.Capacities.Add(new MultiResourceCapacity
			{
				CapacityProfileID = capacity.Id,
				Value = new Skyline.DataMiner.Net.Profiles.CapacityParameterValue { MinDecimalQuantity = 0, MaxDecimalQuantity = 100 },
			});
			planApi.CoreHelpers.ResourceManagerHelper.AddOrUpdateResources(true, new[] { coreResource });

			var start = DateTime.UtcNow.AddHours(1);
			var blockingJobId = Guid.NewGuid();
			CreateStoredReservation(planApi, resourceId, start, 0, 20, blockingJobId, capacityId: capacity.Id, capacityQuantity: 10, capacityRangeStart: 20);
			CreateStoredReservation(planApi, resourceId, start, 0, 20, Guid.NewGuid(), capacityId: capacity.Id, capacityQuantity: 10, capacityRangeStart: 40);
			var updated = CreateStoredReservation(planApi, resourceId, start, 0, 20, Guid.NewGuid(), capacityId: capacity.Id, capacityQuantity: 10, capacityRangeStart: 60);
			updated.ResourcesInReservationInstance.OfType<ServiceResourceUsageDefinition>().Single().RequiredCapacities.Single().RangeStart = 25;
			var error = CreateQuarantineError(CreateQuarantinedReservation(
				updated.ID,
				CreateQuarantinedUsage(resourceId, updated.ID)));

			var result = new ResourceManagerTraceDataHandler(planApi, new[] { updated }).Translate(new[] { error });

			var notAvailable = result[updated.ID].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			CollectionAssert.AreEqual(new[] { blockingJobId }, notAvailable.ConflictingJobIds.ToArray());
			Assert.AreEqual($"Resource '{resources[0].Name}' is not available during the requested time range. It is already in use by 1 other booking(s).", notAvailable.ErrorMessage);
		}

		private static CoreReservation CreateStoredReservation(MediaOpsPlanApi api, Guid resourceId, DateTime origin, int startMinute, int endMinute, Guid jobId, ReservationStatus status = ReservationStatus.Pending, Guid? capabilityId = null, string capabilityValue = null, Guid? capacityId = null, decimal? capacityQuantity = null, decimal? capacityRangeStart = null, bool usesCompleteCapacity = false, ConcurrencyUsageType concurrencyUsageType = ConcurrencyUsageType.Default)
		{
			var reservation = CreateReservation(resourceId, origin, startMinute, endMinute, jobId, status, capabilityId, capabilityValue, capacityId, capacityQuantity, capacityRangeStart, usesCompleteCapacity, concurrencyUsageType);
			var stored = api.CoreHelpers.ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);
			Assert.AreEqual(1, stored.Count(), "The test reservation must be persisted.");
			return reservation;
		}

		private static CoreReservation CreateReservation(Guid resourceId, DateTime origin, int startMinute, int endMinute, Guid jobId, ReservationStatus status = ReservationStatus.Pending, Guid? capabilityId = null, string capabilityValue = null, Guid? capacityId = null, decimal? capacityQuantity = null, decimal? capacityRangeStart = null, bool usesCompleteCapacity = false, ConcurrencyUsageType concurrencyUsageType = ConcurrencyUsageType.Default)
		{
			var reservation = new CoreReservation(new TimeRangeUtc(origin.AddMinutes(startMinute), origin.AddMinutes(endMinute)))
			{
				ID = Guid.NewGuid(),
				Name = Guid.NewGuid().ToString(),
				Status = status,
			};
			reservation.Properties.Add(new KeyValuePair<string, object>("Job ID", jobId.ToString()));
			var usage = new ServiceResourceUsageDefinition { GUID = resourceId, UsesCompleteCapacity = usesCompleteCapacity, ConcurrencyUsageType = concurrencyUsageType };
			if (capabilityId.HasValue)
			{
				usage.RequiredCapabilities.Add(new ResourceCapabilityUsage { CapabilityProfileID = capabilityId.Value, RequiredString = capabilityValue });
			}

			if (capacityId.HasValue != capacityQuantity.HasValue)
			{
				throw new ArgumentException("Both capacity profile ID and quantity must be supplied.");
			}

			if (capacityId.HasValue)
			{
				usage.RequiredCapacities.Add(new MultiResourceCapacityUsage
				{
					CapacityProfileID = capacityId.Value,
					DecimalQuantity = capacityQuantity.Value,
					RangeStart = capacityRangeStart,
				});
			}

			reservation.ResourcesInReservationInstance.Add(usage);
			return reservation;
		}

		private static CoreReservation CreateStoredPlainReservation(MediaOpsPlanApi api, DateTime origin, int startMinute, int endMinute, ResourceUsageDefinition usage)
		{
			var reservation = new CoreReservation(new TimeRangeUtc(origin.AddMinutes(startMinute), origin.AddMinutes(endMinute)))
			{
				ID = Guid.NewGuid(),
				Name = Guid.NewGuid().ToString(),
				Status = ReservationStatus.Pending,
			};
			reservation.ResourcesInReservationInstance.Add(usage);
			var stored = api.CoreHelpers.ResourceManagerHelper.AddOrUpdateReservationInstances(reservation);
			Assert.AreEqual(1, stored.Count(), "The plain-resource test reservation must be persisted.");
			return reservation;
		}

		[TestMethod]
		public void Translate_Quarantine_OnlyConflictInformation_ReportsResourceAndConflictingJob()
		{
			var (api, resource) = CreateContextWithResource();
			var updatedReservationId = Guid.NewGuid();
			var conflictingJobId = Guid.NewGuid();

			var conflictingReservation = new CoreReservation { ID = Guid.NewGuid() };
			conflictingReservation.Properties.Add(new KeyValuePair<string, object>("Job ID", conflictingJobId.ToString()));

			var usage = CreateQuarantinedUsage(resource.CoreResourceId, updatedReservationId);
			var error = CreateQuarantineError();
			error.ConflictInformation = new ConflictResult
			{
				ConflictingUsages = new List<UsageOnSingleReservation>
				{
					new UsageOnSingleReservation(usage.QuarantinedResourceUsage, usage.QuarantineTriggers, conflictingReservation),
				},
			};

			var result = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api).Translate(new[] { error });

			var notAvailable = result[updatedReservationId].ErrorData.OfType<JobResourceNotAvailableError>().Single();
			Assert.AreEqual(resource.Id, notAvailable.ResourceId, "Expected the DOM resource id to be reported.");
			CollectionAssert.AreEqual(new[] { conflictingJobId }, notAvailable.ConflictingJobIds.ToArray(), "Expected the conflicting job to be reported.");
		}

		[TestMethod]
		public void Translate_ResourceCapacityInvalid_EmitsInvalidCapacityWithIds()
		{
			var (api, resource) = CreateContextWithResource();
			var reservationId = Guid.NewGuid();
			var capacityId = Guid.NewGuid();

			var error = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ResourceCapacityInvalid,
				reservationId,
				resource.CoreResourceId,
				new MultiResourceCapacityUsage { CapacityProfileID = capacityId });

			var handler = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api);

			var result = handler.Translate(new[] { error });

			Assert.IsTrue(result.ContainsKey(reservationId), "Expected the translated errors to be keyed by the reservation id.");
			var capacityError = result[reservationId].ErrorData.OfType<JobResourceInvalidCapacityError>().Single();
			Assert.AreEqual(resource.Id, capacityError.ResourceId, "Expected the DOM resource id to be reported.");
			Assert.AreEqual(capacityId, capacityError.CapacityId, "Expected the capacity profile id to be reported.");
		}

		[TestMethod]
		public void Translate_LinkedTimeDependentParameterReported_EmitsParentCapability()
		{
			var (api, resource) = CreateContextWithResource();
			var reservationId = Guid.NewGuid();

			var capability = api.Capabilities.Create(new Capability { Name = $"{Guid.NewGuid()}_Capability", IsTimeDependent = true }.SetDiscretes(["Value 1", "Value 2"]));
			var linkedId = api.Capabilities.Read(capability.Id).LinkedTimeDependentCapabilityId;
			Assert.AreNotEqual(Guid.Empty, linkedId, "Precondition: the capability has no linked time-dependent parameter.");

			// The core software reports a clash on the value of a time-dependent capability against the linked parameter,
			// which is not a Resource Studio capability.
			var error = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ResourceCapabilityInvalid,
				reservationId,
				resource.CoreResourceId,
				new ResourceCapabilityUsage { CapabilityProfileID = linkedId, RequiredString = "Value 1" },
				"Capability not available.");

			var result = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api).Translate(new[] { error });

			var capabilityError = result[reservationId].ErrorData.OfType<JobResourceInvalidCapabilityError>().Single();
			Assert.AreEqual(resource.Id, capabilityError.ResourceId, "Expected the DOM resource id to be reported.");
			Assert.AreEqual(capability.Id, capabilityError.CapabilityId, "Expected the parent capability to be reported instead of its linked time-dependent parameter.");
		}

		[TestMethod]
		public void Translate_ResourceCapabilityInvalid_EmitsInvalidCapabilityWithIds()
		{
			var (api, resource) = CreateContextWithResource();
			var reservationId = Guid.NewGuid();
			var capabilityId = Guid.NewGuid();

			var error = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ResourceCapabilityInvalid,
				reservationId,
				resource.CoreResourceId,
				new ResourceCapabilityUsage { CapabilityProfileID = capabilityId },
				"Capability not available.");

			var handler = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api);

			var result = handler.Translate(new[] { error });

			Assert.IsTrue(result.ContainsKey(reservationId), "Expected the translated errors to be keyed by the reservation id.");
			var capabilityError = result[reservationId].ErrorData.OfType<JobResourceInvalidCapabilityError>().Single();
			Assert.AreEqual(resource.Id, capabilityError.ResourceId, "Expected the DOM resource id to be reported.");
			Assert.AreEqual(capabilityId, capabilityError.CapabilityId, "Expected the capability profile id to be reported.");
		}

		/// <summary>
		/// The core software does not always report the matching reason for the requirement that could not be met, so the
		/// reported requirement determines which error is surfaced.
		/// </summary>
		[TestMethod]
		public void Translate_CapabilityReportedWithCapacityReason_EmitsInvalidCapability()
		{
			var (api, resource) = CreateContextWithResource();
			var reservationId = Guid.NewGuid();
			var capabilityId = Guid.NewGuid();

			var error = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ResourceCapacityInvalid,
				reservationId,
				resource.CoreResourceId,
				new ResourceCapabilityUsage { CapabilityProfileID = capabilityId },
				"Capability not available.");

			var handler = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api);

			var result = handler.Translate(new[] { error });

			Assert.IsTrue(result.ContainsKey(reservationId), "Expected the translated errors to be keyed by the reservation id.");
			var errorData = result[reservationId].ErrorData.ToList();
			Assert.IsFalse(
				errorData.OfType<JobResourceInvalidCapacityError>().Any(),
				"Expected no capacity error for an error that only reports a capability.");
			var capabilityError = errorData.OfType<JobResourceInvalidCapabilityError>().Single();
			Assert.AreEqual(resource.Id, capabilityError.ResourceId, "Expected the DOM resource id to be reported.");
			Assert.AreEqual(capabilityId, capabilityError.CapabilityId, "Expected the capability profile id to be reported.");
		}

		[TestMethod]
		public void Translate_InvalidCapacityAndCapability_EmitsBothErrors()
		{
			var (api, resource) = CreateContextWithResource();
			var reservationId = Guid.NewGuid();
			var capacityId = Guid.NewGuid();
			var capabilityId = Guid.NewGuid();

			var error = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ResourceCapacityInvalid,
				reservationId,
				resource.CoreResourceId,
				new MultiResourceCapacityUsage { CapacityProfileID = capacityId })
			{
				ResourceCapabilityUsage = new ResourceCapabilityUsage { CapabilityProfileID = capabilityId },
			};

			var handler = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api);

			var result = handler.Translate(new[] { error });

			Assert.IsTrue(result.ContainsKey(reservationId), "Expected the translated errors to be keyed by the reservation id.");
			var errorData = result[reservationId].ErrorData.ToList();
			Assert.AreEqual(
				capacityId,
				errorData.OfType<JobResourceInvalidCapacityError>().Single().CapacityId,
				"Expected the invalid capacity to be reported.");
			Assert.AreEqual(
				capabilityId,
				errorData.OfType<JobResourceInvalidCapabilityError>().Single().CapabilityId,
				"Expected the invalid capability to be reported alongside the invalid capacity.");
		}

		[TestMethod]
		public void Translate_CapabilityReportedAsResourceCapability_EmitsInvalidCapability()
		{
			var (api, resource) = CreateContextWithResource();
			var reservationId = Guid.NewGuid();
			var capabilityId = Guid.NewGuid();

			var error = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ResourceCapabilityInvalid,
				reservationId,
				resource.CoreResourceId)
			{
				ResourceCapability = new ResourceCapability { CapabilityProfileID = capabilityId },
			};

			var result = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api).Translate(new[] { error });

			var capabilityError = result[reservationId].ErrorData.OfType<JobResourceInvalidCapabilityError>().Single();
			Assert.AreEqual(resource.Id, capabilityError.ResourceId, "Expected the DOM resource id to be reported.");
			Assert.AreEqual(capabilityId, capabilityError.CapabilityId, "Expected the capability profile id to be reported.");
		}

		[TestMethod]
		public void Translate_CapacityReportedAsResourceCapacity_EmitsInvalidCapacity()
		{
			var (api, resource) = CreateContextWithResource();
			var reservationId = Guid.NewGuid();
			var capacityId = Guid.NewGuid();

			var error = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ResourceCapacityInvalid,
				reservationId,
				resource.CoreResourceId)
			{
				ResourceCapacity = new MultiResourceCapacity { CapacityProfileID = capacityId },
			};

			var result = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api).Translate(new[] { error });

			var capacityError = result[reservationId].ErrorData.OfType<JobResourceInvalidCapacityError>().Single();
			Assert.AreEqual(resource.Id, capacityError.ResourceId, "Expected the DOM resource id to be reported.");
			Assert.AreEqual(capacityId, capacityError.CapacityId, "Expected the capacity profile id to be reported.");
		}

		[TestMethod]
		public void Translate_CapacityReportedAsCapacityProfileId_EmitsInvalidCapacity()
		{
			var (api, resource) = CreateContextWithResource();
			var reservationId = Guid.NewGuid();
			var capacityId = Guid.NewGuid();

			var error = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ResourceCapacityInvalid,
				reservationId,
				new List<Guid>(),
				resource.CoreResourceId,
				capacityId);

			var result = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api).Translate(new[] { error });

			var capacityError = result[reservationId].ErrorData.OfType<JobResourceInvalidCapacityError>().Single();
			Assert.AreEqual(resource.Id, capacityError.ResourceId, "Expected the DOM resource id to be reported.");
			Assert.AreEqual(capacityId, capacityError.CapacityId, "Expected the capacity profile id to be reported.");
		}

		[TestMethod]
		public void Translate_CapacitiesReportedAsCapacityProfileIds_EmitsInvalidCapacityPerId()
		{
			var (api, resource) = CreateContextWithResource();
			var reservationId = Guid.NewGuid();
			var firstCapacityId = Guid.NewGuid();
			var secondCapacityId = Guid.NewGuid();

			var error = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ResourceCapacityInvalid,
				reservationId,
				resource.CoreResourceId,
				new List<Guid> { firstCapacityId, secondCapacityId });

			var result = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api).Translate(new[] { error });

			var capacityErrors = result[reservationId].ErrorData.OfType<JobResourceInvalidCapacityError>().ToList();
			CollectionAssert.AreEquivalent(
				new[] { firstCapacityId, secondCapacityId },
				capacityErrors.Select(x => x.CapacityId).ToArray(),
				"Expected an invalid capacity error for every reported capacity profile id.");
			Assert.IsTrue(capacityErrors.All(x => x.ResourceId == resource.Id), "Expected the DOM resource id to be reported.");
		}

		[TestMethod]
		public void Translate_RequirementErrorWithoutCapacityOrCapability_EmitsResourceError()
		{
			var (api, resource) = CreateContextWithResource();
			var reservationId = Guid.NewGuid();

			var error = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ResourceCapacityInvalid,
				reservationId,
				resource.CoreResourceId,
				default(MultiResourceCapacityUsage)!);

			var handler = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api);

			var result = handler.Translate(new[] { error });

			Assert.IsTrue(result.ContainsKey(reservationId), "Expected the translated errors to be keyed by the reservation id.");
			var resourceError = result[reservationId].ErrorData.OfType<JobResourceError>().Single();
			Assert.AreEqual(typeof(JobResourceError), resourceError.GetType(), "Expected a plain resource error when the requirement is unknown.");
			Assert.AreEqual(resource.Id, resourceError.ResourceId, "Expected the DOM resource id to be reported.");
		}

		[TestMethod]
		public void Translate_UncategorizedError_FallsBackToRawMessage()
		{
			var (api, _) = CreateContextWithResource();
			var reservationId = Guid.NewGuid();

			var error = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.UnknownError,
				reservationId,
				(Guid?)null,
				new List<Guid>());

			var handler = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api);

			var result = handler.Translate(new[] { error });

			Assert.IsTrue(result.ContainsKey(reservationId), "Expected the raw fallback to be keyed by the reservation id.");
			var errorData = result[reservationId].ErrorData.ToList();
			Assert.IsFalse(
				errorData.OfType<JobResourceError>().Any(),
				"Expected no typed job resource error for an uncategorized reason.");
			Assert.IsTrue(
				errorData.Any(x => x.GetType() == typeof(MediaOpsErrorData)),
				"Expected a raw MediaOpsErrorData fallback for an uncategorized reason.");
		}

		[TestMethod]
		public void Translate_KnownAndUnknownErrors_MapsKnownAndAddsRawForUnknown()
		{
			var (api, resource) = CreateContextWithResource();
			var reservationId = Guid.NewGuid();
			var capacityId = Guid.NewGuid();

			var capacityError = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ResourceCapacityInvalid,
				reservationId,
				resource.CoreResourceId,
				new MultiResourceCapacityUsage { CapacityProfileID = capacityId });

			var unknownError = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.UnknownError,
				reservationId,
				(Guid?)null,
				new List<Guid>());

			var handler = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api);

			var result = handler.Translate(new[] { capacityError, unknownError });

			Assert.IsTrue(result.ContainsKey(reservationId), "Expected the translated errors to be keyed by the reservation id.");
			var errorData = result[reservationId].ErrorData.ToList();
			Assert.AreEqual(
				capacityId,
				errorData.OfType<JobResourceInvalidCapacityError>().Single().CapacityId,
				"Expected the known capacity error to be translated.");
			Assert.IsTrue(
				errorData.Any(x => x.GetType() == typeof(MediaOpsErrorData)),
				"Expected the unknown error to be added as a raw default alongside the translated one.");
		}
		[TestMethod]
		public void Translate_WhenCalledMultipleTimes_DoesNotReturnPreviousResults()
		{
			var (api, resource) = CreateContextWithResource();
			var handler = new ResourceManagerTraceDataHandler((MediaOpsPlanApi)api);

			var reservationId1 = Guid.NewGuid();
			var reservationId2 = Guid.NewGuid();

			var first = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.ResourceCapacityInvalid,
				reservationId1,
				resource.CoreResourceId,
				new MultiResourceCapacityUsage { CapacityProfileID = Guid.NewGuid() });

			var second = new ResourceManagerErrorData(
				ResourceManagerErrorData.Reason.UnknownError,
				reservationId2,
				(Guid?)null,
				new List<Guid>());

			Assert.IsTrue(handler.Translate(new[] { first }).ContainsKey(reservationId1));

			var secondResult = handler.Translate(new[] { second });
			Assert.IsFalse(secondResult.ContainsKey(reservationId1), "Expected previous translation output not to leak into subsequent calls.");
			Assert.IsTrue(secondResult.ContainsKey(reservationId2));
		}
	}
}
