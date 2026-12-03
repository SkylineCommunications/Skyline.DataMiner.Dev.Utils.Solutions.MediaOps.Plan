namespace Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.Core
{
	using System;
	using System.Collections.Generic;
	using System.Linq;
	using System.Text.RegularExpressions;

	using Skyline.DataMiner.Net.Helper;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Net.ResponseErrorData;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.ActivityHelper;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;

	internal static class ResourceManagerHelperExtensions
	{
		public static IReadOnlyDictionary<Guid, ResourcePool> GetResourcePoolsInBatches(this ResourceManagerHelper helper, IEnumerable<Guid> resourcePoolIds)
		{
			if (helper == null)
			{
				throw new ArgumentNullException(nameof(helper));
			}

			if (resourcePoolIds == null)
			{
				throw new ArgumentNullException(nameof(resourcePoolIds));
			}

			if (!resourcePoolIds.Any())
			{
				return new Dictionary<Guid, ResourcePool>();
			}

			var coreResourcePools = new List<ResourcePool>();
			foreach (var batch in resourcePoolIds.Where(x => x != Guid.Empty).Distinct().Batch(500))
			{
				coreResourcePools.AddRange(helper.GetResourcePools(batch.Select(x => new ResourcePool(x)).ToArray()));
			}

			return coreResourcePools.ToDictionary(x => x.ID);
		}

		public static IReadOnlyDictionary<string, IReadOnlyCollection<ResourcePool>> GetResourcePoolsInBatches(this ResourceManagerHelper helper, IEnumerable<string> resourcePoolNames)
		{
			if (helper == null)
			{
				throw new ArgumentNullException(nameof(helper));
			}

			if (resourcePoolNames == null)
			{
				throw new ArgumentNullException(nameof(resourcePoolNames));
			}

			if (!resourcePoolNames.Any())
			{
				return new Dictionary<string, IReadOnlyCollection<ResourcePool>>();
			}

			var coreResourcePools = new List<ResourcePool>();
			foreach (var batch in resourcePoolNames.Where(x => !string.IsNullOrEmpty(x)).Distinct().Batch(500))
			{
				coreResourcePools.AddRange(helper.GetResourcePools(batch.Select(x => new ResourcePool { Name = x }).ToArray()));
			}

			return coreResourcePools
				.GroupBy(x => x.Name)
				.ToDictionary(x => x.Key, x => (IReadOnlyCollection<ResourcePool>)x.ToList());
		}

		public static bool TryCreateOrUpdateResourcePoolsInBatches(this ResourceManagerHelper helper, IEnumerable<ResourcePool> resourcePools, out ResourcePoolBulkOperationResult result)
		{
			if (helper == null)
			{
				throw new ArgumentNullException(nameof(helper));
			}

			if (resourcePools == null)
			{
				throw new ArgumentNullException(nameof(resourcePools));
			}

			result = InnerCreateOrUpdateResourcePoolsInBatches(helper, resourcePools);

			return !result.HasFailures;
		}

		public static bool TryDeleteResourcePoolsInBatches(this ResourceManagerHelper helper, IEnumerable<ResourcePool> resourcePools, out ResourcePoolBulkOperationResult result)
		{
			if (helper == null)
			{
				throw new ArgumentNullException(nameof(helper));
			}

			if (resourcePools == null)
			{
				throw new ArgumentNullException(nameof(resourcePools));
			}

			result = InnerDeleteResourcePoolsInBatches(helper, resourcePools);

			return !result.HasFailures;
		}

		public static IEnumerable<Resource> GetResources<T>(this ResourceManagerHelper helper, IEnumerable<T> values, Func<T, FilterElement<Resource>> filter)
		{
			if (helper == null)
			{
				throw new ArgumentNullException(nameof(helper));
			}

			if (values == null)
			{
				throw new ArgumentNullException(nameof(values));
			}

			if (filter == null)
			{
				throw new ArgumentNullException(nameof(filter));
			}

			return FilterQueryExecutor.RetrieveFilteredItems(
				values.Distinct(),
				x => filter(x),
				x => helper.GetResources(x));
		}

		/// <summary>
		/// Gets the CORE function resources that instantiate the specified function on the specified element.
		/// Instances created outside MediaOps Plan are included, as they occupy the same function slots.
		/// </summary>
		public static IReadOnlyCollection<FunctionResource> GetFunctionResourcesOnElement(this ResourceManagerHelper helper, Guid functionDefinitionId, int agentId, int elementId)
		{
			if (helper == null)
			{
				throw new ArgumentNullException(nameof(helper));
			}

			if (functionDefinitionId == Guid.Empty)
			{
				throw new ArgumentException("Function definition ID cannot be empty.", nameof(functionDefinitionId));
			}

			var filter = new ANDFilterElement<Resource>(
				FunctionResourceExposers.FunctionGUID.Equal(functionDefinitionId),
				FunctionResourceExposers.MainDVEDmaID.Equal(agentId),
				FunctionResourceExposers.MainDVEElementID.Equal(elementId));

			return ActivityHelper.Track(nameof(ResourceManagerHelperExtensions), nameof(GetFunctionResourcesOnElement), act => helper.GetResources(filter))
				.OfType<FunctionResource>()
				.Where(x => x.FunctionGUID == functionDefinitionId && x.MainDVEDmaID == agentId && x.MainDVEElementID == elementId)
				.ToList();
		}

		public static EligibleResourceResult GetEligibleResourcesForContext(this ResourceManagerHelper helper, EligibleResourceContext context)
		{
			if (helper == null)
			{
				throw new ArgumentNullException(nameof(helper));
			}

			if (context == null)
			{
				throw new ArgumentNullException(nameof(context));
			}

			return ActivityHelper.Track(nameof(ResourceManagerHelperExtensions), nameof(GetEligibleResourcesForContext), act =>
			{
				var result = helper.GetEligibleResources(context);

				var traceData = helper.GetTraceDataLastCall();
				var errors = traceData?.ErrorData?.OfType<ResourceManagerErrorData>().ToList();
				if (errors?.Count > 0)
				{
					var mediaOpsTraceData = new MediaOpsTraceData();
					foreach (var error in errors)
					{
						mediaOpsTraceData.Add(new MediaOpsErrorData() { ErrorMessage = error.ToString() });
					}

					throw new MediaOpsException(mediaOpsTraceData);
				}

				result ??= new EligibleResourceResult(context.ContextId);

				act?.AddTag("Eligible Resources Count", result.EligibleResources.Count);

				return result;
			});
		}

		public static IReadOnlyDictionary<Guid, EligibleResourceResult> GetEligibleResourcesForContexts(this ResourceManagerHelper helper, List<EligibleResourceContext> contexts)
		{
			if (helper == null)
			{
				throw new ArgumentNullException(nameof(helper));
			}

			if (contexts == null)
			{
				throw new ArgumentNullException(nameof(contexts));
			}

			if (contexts.Count == 1)
			{
				var single = helper.GetEligibleResourcesForContext(contexts[0]);
				return new Dictionary<Guid, EligibleResourceResult> { [contexts[0].ContextId] = single };
			}

			return ActivityHelper.Track(nameof(ResourceManagerHelperExtensions), nameof(GetEligibleResourcesForContexts), act =>
			{
				var results = helper.GetEligibleResources(contexts);

				var traceData = helper.GetTraceDataLastCall();
				var errors = traceData?.ErrorData?.OfType<ResourceManagerErrorData>().ToList();
				if (errors?.Count > 0)
				{
					var mediaOpsTraceData = new MediaOpsTraceData();
					foreach (var error in errors)
					{
						mediaOpsTraceData.Add(new MediaOpsErrorData() { ErrorMessage = error.ToString() });
					}

					throw new MediaOpsException(mediaOpsTraceData);
				}

				var resultsByContextId = (results ?? new List<EligibleResourceResult>())
					.Where(x => x != null)
					.GroupBy(x => x.ForContextId)
					.ToDictionary(x => x.Key, x => x.First());

				act?.AddTag("Contexts Count", contexts.Count);

				return resultsByContextId;
			});
		}

		public static bool TryCreateOrUpdateResourcesInBatches(this ResourceManagerHelper helper, IEnumerable<Resource> resources, out ResourceBulkOperationResult result)
		{
			if (helper == null)
			{
				throw new ArgumentNullException(nameof(helper));
			}

			if (resources == null)
			{
				throw new ArgumentNullException(nameof(resources));
			}

			result = InnerCreateOrUpdateResourcesInBatches(helper, resources);

			return !result.HasFailures;
		}

		public static bool TryDeleteResourcesInBatches(this ResourceManagerHelper helper, IEnumerable<Resource> resources, ResourceDeleteOptions options, out ResourceBulkOperationResult result)
		{
			if (helper == null)
			{
				throw new ArgumentNullException(nameof(helper));
			}

			if (resources == null)
			{
				throw new ArgumentNullException(nameof(resources));
			}

			if (options == null)
			{
				throw new ArgumentNullException(nameof(options));
			}

			result = InnerDeleteResourcesInBatches(helper, resources, options);

			return !result.HasFailures;
		}

		public static IEnumerable<ReservationInstance> GetReservationInstances<T>(this ResourceManagerHelper helper, IEnumerable<T> values, Func<T, FilterElement<ReservationInstance>> filter)
		{
			if (helper == null)
			{
				throw new ArgumentNullException(nameof(helper));
			}

			if (values == null)
			{
				throw new ArgumentNullException(nameof(values));
			}

			if (filter == null)
			{
				throw new ArgumentNullException(nameof(filter));
			}

			return FilterQueryExecutor.RetrieveFilteredItems(
				values.Distinct(),
				x => filter(x),
				x => helper.GetReservationInstances(x));
		}

		public static bool TryCreateOrUpdateReservationInstancesInBatches(this ResourceManagerHelper helper, IEnumerable<ReservationInstance> reservationInstances, out ReservationInstanceBulkOperationResult result, Func<IReadOnlyCollection<ReservationInstance>, IReadOnlyCollection<ReservationInstance>, ITraceDataHandler<ResourceManagerErrorData>> traceDataHandlerFactory = null, IReadOnlyCollection<Guid> newReservationIds = null)
		{
			if (helper == null)
			{
				throw new ArgumentNullException(nameof(helper));
			}

			if (reservationInstances == null)
			{
				throw new ArgumentNullException(nameof(reservationInstances));
			}

			result = InnerCreateOrUpdateReservationInstancesInBatches(helper, reservationInstances, traceDataHandlerFactory, newReservationIds);

			return !result.HasFailures;
		}

		public static bool TryDeleteReservationInstancesInBatches(this ResourceManagerHelper helper, IEnumerable<ReservationInstance> reservationInstances, out ReservationInstanceBulkOperationResult result)
		{
			if (helper == null)
			{
				throw new ArgumentNullException(nameof(helper));
			}

			if (reservationInstances == null)
			{
				throw new ArgumentNullException(nameof(reservationInstances));
			}

			result = InnerDeleteReservationInstancesInBatches(helper, reservationInstances);

			return !result.HasFailures;
		}

		private static ResourcePoolBulkOperationResult InnerCreateOrUpdateResourcePoolsInBatches(ResourceManagerHelper helper, IEnumerable<ResourcePool> resourcePools)
		{
			var successfulItems = new List<ResourcePool>();
			var unsuccessfulIds = new List<Guid>();
			var traceDataPerItem = new Dictionary<Guid, MediaOpsTraceData>();

			foreach (var batch in resourcePools.Batch(100))
			{
				var pools = helper.AddOrUpdateResourcePools(batch.ToArray());

				successfulItems.AddRange(pools);

				var traceData = helper.GetTraceDataLastCall();
				foreach (var error in traceData.ErrorData.OfType<ResourceManagerErrorData>())
				{
					if (!error.SubjectId.HasValue)
					{
						continue;
					}

					if (!traceDataPerItem.TryGetValue(error.SubjectId.Value, out var mediaOpsTraceData))
					{
						mediaOpsTraceData = new MediaOpsTraceData();
						traceDataPerItem.Add(error.SubjectId.Value, mediaOpsTraceData);

						unsuccessfulIds.Add(error.SubjectId.Value);
					}

					mediaOpsTraceData.Add(new MediaOpsErrorData() { ErrorMessage = error.ToString() });
				}
			}

			return new ResourcePoolBulkOperationResult(successfulItems, unsuccessfulIds, traceDataPerItem);
		}

		private static ResourcePoolBulkOperationResult InnerDeleteResourcePoolsInBatches(ResourceManagerHelper helper, IEnumerable<ResourcePool> resourcePools)
		{
			var successfulItems = new List<ResourcePool>();
			var unsuccessfulIds = new List<Guid>();
			var traceDataPerItem = new Dictionary<Guid, MediaOpsTraceData>();

			ActivityHelper.Track(nameof(ResourceManagerHelperExtensions), nameof(InnerDeleteResourcePoolsInBatches), act =>
			{
				foreach (var batch in resourcePools.Batch(100))
				{
					var res = helper.RemoveResourcePools(batch.ToArray());

					successfulItems.AddRange(res);

					var traceData = helper.GetTraceDataLastCall();
					foreach (var error in traceData.ErrorData.OfType<ResourceManagerErrorData>())
					{
						if (!error.SubjectId.HasValue)
						{
							continue;
						}

						if (!traceDataPerItem.TryGetValue(error.SubjectId.Value, out var mediaOpsTraceData))
						{
							mediaOpsTraceData = new MediaOpsTraceData();
							traceDataPerItem.Add(error.SubjectId.Value, mediaOpsTraceData);

							unsuccessfulIds.Add(error.SubjectId.Value);
						}

						mediaOpsTraceData.Add(new MediaOpsErrorData() { ErrorMessage = error.ToString() });
					}
				}
			});

			return new ResourcePoolBulkOperationResult(successfulItems, unsuccessfulIds, traceDataPerItem);
		}

		private static ResourceBulkOperationResult InnerCreateOrUpdateResourcesInBatches(ResourceManagerHelper helper, IEnumerable<Resource> resources)
		{
			var successfulItems = new List<Resource>();
			var unsuccessfulIds = new List<Guid>();
			var traceDataPerItem = new Dictionary<Guid, MediaOpsTraceData>();

			ActivityHelper.Track(nameof(ResourceManagerHelperExtensions), nameof(InnerCreateOrUpdateResourcesInBatches), act =>
			{
				foreach (var batch in resources.Batch(100))
				{
					var res = helper.AddOrUpdateResources(batch.ToArray());
					successfulItems.AddRange(res);

					var traceData = helper.GetTraceDataLastCall();
					foreach (var error in traceData.ErrorData.OfType<ResourceManagerErrorData>())
					{
						if (!error.SubjectId.HasValue)
						{
							continue;
						}

						var subjectId = error.SubjectId.GetValueOrDefault();
						if (!traceDataPerItem.TryGetValue(subjectId, out var mediaOpsTraceData))
						{
							mediaOpsTraceData = new MediaOpsTraceData();
							traceDataPerItem.Add(subjectId, mediaOpsTraceData);

							unsuccessfulIds.Add(subjectId);
						}

						mediaOpsTraceData.Add(error.ErrorReason == ResourceManagerErrorData.Reason.ResourceUpdateCausedReservationsToGoToQuarantine
							? new ResourceUpdateWouldQuarantineReservationsError(subjectId, error)
							: new MediaOpsErrorData() { ErrorMessage = error.ToString() });
					}
				}
			});

			return new ResourceBulkOperationResult(successfulItems, unsuccessfulIds, traceDataPerItem);
		}

		private static ResourceBulkOperationResult InnerDeleteResourcesInBatches(ResourceManagerHelper helper, IEnumerable<Resource> resources, ResourceDeleteOptions options)
		{
			var successfulItems = new List<Resource>();
			var unsuccessfulIds = new List<Guid>();
			var traceDataPerItem = new Dictionary<Guid, MediaOpsTraceData>();

			ActivityHelper.Track(nameof(ResourceManagerHelperExtensions), nameof(InnerDeleteResourcesInBatches), act =>
			{
				foreach (var batch in resources.Batch(100))
				{
					var res = helper.RemoveResources(batch.ToArray(), options);

					successfulItems.AddRange(res);

					var traceData = helper.GetTraceDataLastCall();
					foreach (var error in traceData.ErrorData.OfType<ResourceManagerErrorData>())
					{
						if (!error.SubjectId.HasValue)
						{
							continue;
						}

						if (!traceDataPerItem.TryGetValue(error.SubjectId.Value, out var mediaOpsTraceData))
						{
							mediaOpsTraceData = new MediaOpsTraceData();
							traceDataPerItem.Add(error.SubjectId.Value, mediaOpsTraceData);

							unsuccessfulIds.Add(error.SubjectId.Value);
						}

						mediaOpsTraceData.Add(new MediaOpsErrorData() { ErrorMessage = error.ToString() });
					}
				}
			});

			return new ResourceBulkOperationResult(successfulItems, unsuccessfulIds, traceDataPerItem);
		}

		private static ReservationInstanceBulkOperationResult InnerCreateOrUpdateReservationInstancesInBatches(ResourceManagerHelper helper, IEnumerable<ReservationInstance> reservationInstances, Func<IReadOnlyCollection<ReservationInstance>, IReadOnlyCollection<ReservationInstance>, ITraceDataHandler<ResourceManagerErrorData>> traceDataHandlerFactory, IReadOnlyCollection<Guid> newReservationIds)
		{
			var successfulItems = new List<ReservationInstance>();
			var unsuccessfulIds = new HashSet<Guid>();
			var traceDataPerItem = new Dictionary<Guid, MediaOpsTraceData>();

			ActivityHelper.Track(nameof(ResourceManagerHelperExtensions), nameof(InnerCreateOrUpdateReservationInstancesInBatches), act =>
			{
				foreach (var batch in reservationInstances.Batch(100))
				{
					HandleBatch(batch);
				}
			});

			return new ReservationInstanceBulkOperationResult(successfulItems, unsuccessfulIds, traceDataPerItem);

			void HandleBatch(IEnumerable<ReservationInstance> batch)
			{
				var requested = batch.ToArray();

				var res = helper.AddOrUpdateReservationInstances(requested) ?? Array.Empty<ReservationInstance>();
				successfulItems.AddRange(res);

				var traceData = helper.GetTraceDataLastCall();
				var resourceManagerErrors = traceData.ErrorData.OfType<ResourceManagerErrorData>().ToList();

				if (resourceManagerErrors.Count > 0)
				{
					var traceDataPerReservationId = traceDataHandlerFactory != null
						? traceDataHandlerFactory(requested, res).Translate(resourceManagerErrors)
						: GroupRawErrorsBySubjectId(resourceManagerErrors);

					var requestedIds = new HashSet<Guid>(requested.Select(x => x.ID));
					var persistedIds = new HashSet<Guid>(res.Select(x => x.ID));
					foreach (var kvp in traceDataPerReservationId.Where(x => requestedIds.Contains(x.Key) && !persistedIds.Contains(x.Key)))
					{
						AddTraceData(traceDataPerItem, kvp.Key, kvp.Value);
						unsuccessfulIds.Add(kvp.Key);
					}
				}

				ReportUnpersistedReservations(requested, res, resourceManagerErrors);
			}

			// The reservations returned by the Agent are the source of truth: a reservation that is not returned was not
			// saved. The reported errors cannot be used for that, as they are not always linked to the reservation that
			// was refused. When a reservation is refused because an overlapping booking would have to go to quarantine
			// (for example when the resource concurrency does not allow the extra booking), the core software reports the
			// impacted bookings, which are not necessarily part of this request. The errors can even be missing entirely,
			// because the trace data of the last call is kept on the (shared) helper and can be overwritten by a
			// concurrent call. Every requested reservation that the Agent did not persist is therefore reported as
			// unsuccessful, so the caller never treats a refused reservation as saved.
			void ReportUnpersistedReservations(IReadOnlyCollection<ReservationInstance> requested, IReadOnlyCollection<ReservationInstance> persisted, IReadOnlyCollection<ResourceManagerErrorData> resourceManagerErrors)
			{
				var persistedIds = new HashSet<Guid>(persisted.Select(x => x.ID));

				foreach (var reservation in requested.Where(x => !persistedIds.Contains(x.ID)))
				{
					if (!unsuccessfulIds.Add(reservation.ID) && traceDataPerItem.ContainsKey(reservation.ID))
					{
						// The reservation was already reported with its own (translated) errors.
						continue;
					}

					var mediaOpsTraceData = new MediaOpsTraceData();
					foreach (var error in resourceManagerErrors)
					{
						mediaOpsTraceData.Add(new MediaOpsErrorData { ErrorMessage = error.ToString() });
					}

					if (resourceManagerErrors.Count == 0)
					{
						mediaOpsTraceData.Add(new MediaOpsErrorData { ErrorMessage = $"Reservation with ID '{reservation.ID}' was not saved by the DataMiner Agent." });
					}

					AddTraceData(traceDataPerItem, reservation.ID, mediaOpsTraceData);
				}
			}
		}

		private static IReadOnlyDictionary<Guid, MediaOpsTraceData> GroupRawErrorsBySubjectId(IEnumerable<ResourceManagerErrorData> resourceManagerErrors)
		{
			var traceDataPerSubjectId = new Dictionary<Guid, MediaOpsTraceData>();

			foreach (var error in resourceManagerErrors.Where(x => x.SubjectId.HasValue))
			{
				if (!traceDataPerSubjectId.TryGetValue(error.SubjectId.Value, out var mediaOpsTraceData))
				{
					mediaOpsTraceData = new MediaOpsTraceData();
					traceDataPerSubjectId.Add(error.SubjectId.Value, mediaOpsTraceData);
				}

				mediaOpsTraceData.Add(new MediaOpsErrorData { ErrorMessage = error.ToString() });
			}

			return traceDataPerSubjectId;
		}

		private static void AddTraceData(IDictionary<Guid, MediaOpsTraceData> traceDataPerItem, Guid key, MediaOpsTraceData traceData)
		{
			if (!traceDataPerItem.TryGetValue(key, out var existingTraceData))
			{
				traceDataPerItem.Add(key, traceData);
				return;
			}

			foreach (var error in traceData.ErrorData)
			{
				existingTraceData.Add(error);
			}
		}

		private static ReservationInstanceBulkOperationResult InnerDeleteReservationInstancesInBatches(ResourceManagerHelper helper, IEnumerable<ReservationInstance> reservationInstances)
		{
			var successfulItems = new List<ReservationInstance>();
			var unsuccessfulIds = new List<Guid>();
			var traceDataPerItem = new Dictionary<Guid, MediaOpsTraceData>();

			ActivityHelper.Track(nameof(ResourceManagerHelperExtensions), nameof(InnerDeleteReservationInstancesInBatches), act =>
			{
				foreach (var batch in reservationInstances.Batch(100))
				{
					var reservations = helper.RemoveReservationInstances(batch.ToArray());

					successfulItems.AddRange(reservations);

					var traceData = helper.GetTraceDataLastCall();
					foreach (var error in traceData.ErrorData.OfType<ResourceManagerErrorData>())
					{
						if (!error.SubjectId.HasValue)
						{
							continue;
						}

						if (!traceDataPerItem.TryGetValue(error.SubjectId.Value, out var mediaOpsTraceData))
						{
							mediaOpsTraceData = new MediaOpsTraceData();
							traceDataPerItem.Add(error.SubjectId.Value, mediaOpsTraceData);

							unsuccessfulIds.Add(error.SubjectId.Value);
						}

						mediaOpsTraceData.Add(new MediaOpsErrorData() { ErrorMessage = error.ToString() });
					}
				}
			});

			return new ReservationInstanceBulkOperationResult(successfulItems, unsuccessfulIds, traceDataPerItem);
		}
	}
}
