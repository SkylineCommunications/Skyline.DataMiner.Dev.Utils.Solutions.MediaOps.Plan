namespace Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Stores
{
	using System;
	using System.Collections.Concurrent;
	using System.Collections.Generic;
	using System.Linq;
	using System.Threading;

	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.ManagerStore;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.ResourceManager;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.ResourceManager.Helpers;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Net.ResourceManager.Objects.ResourceAvailability;
	using Skyline.DataMiner.Net.ResponseErrorData;
	using Skyline.DataMiner.Net.SRM.Capabilities;
	using Skyline.DataMiner.Net.SRM.Capacities;
	using Skyline.DataMiner.Net.SRM.Quarantine;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	/// <summary>
	/// In-memory store that handles Resource Manager messages (resources, resource pools and
	/// reservation instances), mirroring how a real DataMiner Agent would respond.
	/// </summary>
	/// <remarks>
	/// Objects are copied on the way in and on the way out. A real agent is a separate process, so a caller
	/// can never reach the stored object; keeping references here would let a caller mutate the store by accident.
	/// </remarks>
	internal sealed class ResourceManagerStore
	{
		private readonly object _sync = new object();
		private readonly ConcurrentDictionary<Guid, Resource> _resources = new ConcurrentDictionary<Guid, Resource>();
		private readonly ConcurrentDictionary<Guid, ResourcePool> _resourcePools = new ConcurrentDictionary<Guid, ResourcePool>();
		private readonly ConcurrentDictionary<Guid, ReservationInstance> _reservationInstances = new ConcurrentDictionary<Guid, ReservationInstance>();
		private readonly ConcurrentDictionary<PagingCookie, InMemoryPagingHandler<ReservationInstance>> _reservationPagingHandlers = new ConcurrentDictionary<PagingCookie, InMemoryPagingHandler<ReservationInstance>>();

		// A real DataMiner Agent breaks ties between equally timed usages on the oldest reservation.
		private readonly ConcurrentDictionary<Guid, long> _reservationCreationOrder = new ConcurrentDictionary<Guid, long>();
		private long _lastReservationCreationOrder;

		/// <summary>
		/// Gets or sets a value indicating whether a confirmed reservation whose start time has passed is stored as
		/// ongoing right away, mirroring how SRM starts such a reservation on a real DataMiner Agent.
		/// </summary>
		public bool StartConfirmedReservationsImmediately { get; set; }

		/// <summary>
		/// Gets or sets the clock used for rolling availability windows. It is read once per message, so all checks of a
		/// message agree, like a real DataMiner Agent that evaluates a request at one moment.
		/// </summary>
		internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

		public bool TryHandleMessage(DMSMessage message, out DMSMessage response)
		{
			// A real DataMiner Agent handles these messages one at a time. Tests share one simulated agent and run in
			// parallel, and the conflict checks enumerate stored reservations that a forced quarantine changes in place.
			lock (_sync)
			{
				return TryHandleMessageLocked(message, out response);
			}
		}

		private bool TryHandleMessageLocked(DMSMessage message, out DMSMessage response)
		{
			switch (message)
			{
				#region Resources

				case GetResourceMessage request:
					{
						IEnumerable<Resource> result;

						if (request.Filter != null)
						{
							result = _resources.Values.Where(request.Filter.getLambda());
						}
						else if (request.ResourceManagerObjects != null && request.ResourceManagerObjects.Count > 0)
						{
							var ids = new HashSet<Guid>(request.ResourceManagerObjects.Select(x => x.GUID));
							result = _resources.Values.Where(x => ids.Contains(x.GUID));
						}
						else
						{
							result = _resources.Values;
						}

						response = new ResourceResponseMessage(result.Select(Copy).ToArray()) { Success = true };
						return true;
					}

				case GetEligibleResourcesMessage request:
					{
						response = HandleGetEligibleResources(request);
						return true;
					}

				case SetResourceMessage request:
					{
						var objects = request.ResourceManagerObjects ?? new List<Resource>();
						var updatedResources = new List<Resource>();
						var handled = new List<Resource>(objects.Count);
						var traceData = new TraceData();
						var now = UtcNow();

						foreach (var resource in objects)
						{
							if (request.isDelete)
							{
								_resources.TryRemove(resource.GUID, out _);
								handled.Add(resource);
								continue;
							}

							var stored = Copy(resource);

							if (!request.ForceQuarantine)
							{
								var quarantineErrors = GetQuarantineErrorsForUpdatedResources(new[] { stored }, false, now);
								if (quarantineErrors.Count > 0)
								{
									foreach (var error in quarantineErrors)
									{
										traceData.Add(error);
									}

									continue;
								}
							}

							// A real DataMiner Agent provisions the DVE row for a function resource and
							// assigns its primary key. Mirror that by assigning a primary key so callers
							// that enable the DVE afterwards have a valid key to work with.
							if (stored is FunctionResource functionResource && String.IsNullOrWhiteSpace(functionResource.PK))
							{
								functionResource.PK = functionResource.GUID.ToString();
							}

							_resources[stored.GUID] = stored;
							updatedResources.Add(stored);
							handled.Add(Copy(stored));
						}

						if (!request.isDelete && request.ForceQuarantine)
						{
							// A real DataMiner Agent quarantines the impacted reservations without reporting trace data.
							GetQuarantineErrorsForUpdatedResources(updatedResources, true, now);
						}

						response = new ResourceResponseMessage(handled.ToArray()) { Success = true, TraceData = traceData };
						return true;
					}

				#endregion

				#region Resource pools

				case GetResourcePoolMessage request:
					{
						IEnumerable<ResourcePool> result;

						if (request.ResourceManagerObjects != null && request.ResourceManagerObjects.Count > 0)
						{
							var ids = new HashSet<Guid>(request.ResourceManagerObjects.Select(x => x.GUID));
							result = _resourcePools.Values.Where(x => ids.Contains(x.GUID));
						}
						else
						{
							result = _resourcePools.Values;
						}

						response = new ResourcePoolResponseMessage(result.Select(Copy).ToArray()) { Success = true };
						return true;
					}

				case SetResourcePoolMessage request:
					{
						var objects = request.ResourceManagerObjects ?? new List<ResourcePool>();
						var handled = new List<ResourcePool>(objects.Count);

						foreach (var pool in objects)
						{
							if (request.isDelete)
							{
								_resourcePools.TryRemove(pool.GUID, out _);
								handled.Add(pool);
								continue;
							}

							var stored = Copy(pool);
							_resourcePools[stored.GUID] = stored;
							handled.Add(Copy(stored));
						}

						response = new ResourcePoolResponseMessage(handled.ToArray()) { Success = true };
						return true;
					}

				#endregion

				#region Reservation instances (dedicated set message)

				case SetReservationInstanceMessage request:
					{
						var objects = request.ResourceManagerObjects ?? new List<ReservationInstance>();
						var successfulObjects = new List<ReservationInstance>();
						var traceData = new TraceData();
						var now = UtcNow();

						var quarantineError = request.isDelete ? null : BuildQuarantineError(objects, now);

						foreach (var reservation in objects)
						{
							if (request.isDelete)
							{
								_reservationInstances.TryRemove(reservation.ID, out _);
								_reservationCreationOrder.TryRemove(reservation.ID, out _);
								successfulObjects.Add(reservation);
							}
							else if (TryGetUnavailableResourceId(reservation, out var unavailableResourceId))
							{
								traceData.Add(new ResourceManagerErrorData(ResourceManagerErrorData.Reason.ResourceNotAvailable, reservation.ID, (Guid?)unavailableResourceId));
							}
							else if (HasReservationConflict(reservation, _reservationInstances.Values, now))
							{
								if (quarantineError == null)
								{
									traceData.Add(new ResourceManagerErrorData(ResourceManagerErrorData.Reason.UnknownError, reservation.ID)
									{
										Message = "Reservation has conflicting resource usage.",
									});
								}
							}
							else
							{
								_reservationCreationOrder.GetOrAdd(reservation.ID, _ => Interlocked.Increment(ref _lastReservationCreationOrder));

								var stored = Copy(reservation);
								ApplyImmediateStart(stored);
								_reservationInstances[stored.ID] = stored;
								successfulObjects.Add(Copy(stored));
							}
						}

						if (quarantineError != null)
						{
							traceData.Add(quarantineError);
						}

						response = new ResourceManagerResponseMessage
						{
							Success = true,
							ReservationInstances = successfulObjects,
							TraceData = traceData,
						};
						return true;
					}

				#endregion

				#region Reservation instances (ManagerStore CRUD / paging)

				case ManagerStoreReadRequest<ReservationInstance> request:
					{
						var instances = request.Query.ExecuteInMemory(_reservationInstances.Values).Select(Copy).ToList();
						response = new ManagerStoreCrudResponse<ReservationInstance>(instances);
						return true;
					}

				case ManagerStoreCountRequest<ReservationInstance> request:
					{
						var count = request.Query.ExecuteInMemory(_reservationInstances.Values).LongCount();
						response = new ManagerStoreCountResponse<ReservationInstance>(count);
						return true;
					}

				case ManagerStoreStartPagingRequest<ReservationInstance> request:
					{
						var instances = request.Filter.ExecuteInMemory(_reservationInstances.Values).Select(Copy).ToList();
						var pagingHandler = new InMemoryPagingHandler<ReservationInstance>(instances);
						_reservationPagingHandlers.TryAdd(pagingHandler.Cookie, pagingHandler);

						var nextPage = pagingHandler.GetNextPage(request.PreferredPageSize, out var isLast);

						if (isLast)
						{
							_reservationPagingHandlers.TryRemove(pagingHandler.Cookie, out pagingHandler);
							pagingHandler.Dispose();
						}

						response = new ManagerStorePagingResponse<ReservationInstance>(nextPage, isLast, pagingHandler.Cookie);
						return true;
					}

				case ManagerStoreNextPagingRequest<ReservationInstance> request:
					{
						if (!_reservationPagingHandlers.TryGetValue(request.PagingCookie, out var pagingHandler))
						{
							throw new InvalidOperationException($"Invalid paging cookie: {request.PagingCookie}");
						}

						var nextPage = pagingHandler.GetNextPage(request.PreferredPageSize, out var isLast);

						if (isLast)
						{
							_reservationPagingHandlers.TryRemove(pagingHandler.Cookie, out pagingHandler);
							pagingHandler.Dispose();
						}

						response = new ManagerStorePagingResponse<ReservationInstance>(nextPage, isLast, pagingHandler.Cookie);
						return true;
					}

				#endregion

				#region Legacy reservations

				case GetReservationMessage request:
					{
						response = new ReservationResponseMessage(Array.Empty<Reservation>()) { Success = true };
						return true;
					}

				#endregion

				default:
					response = default;
					return false;
			}
		}

		private EligibleResourcesResponseMessage HandleGetEligibleResources(GetEligibleResourcesMessage request)
		{
			var now = UtcNow();

			if (request.MultipleContexts != null && request.MultipleContexts.Count > 0)
			{
				var results = request.MultipleContexts
					.Select(context => BuildEligibleResourceResult(context, now))
					.ToList();

				var response = new EligibleResourcesResponseMessage { Success = true };
				response.MultipleResults.AddRange(results);
				return response;
			}

			var singleContext = request.Context;
			var result = BuildEligibleResourceResult(singleContext, now);
			return new EligibleResourcesResponseMessage(result)
			{
				EligibleResources = result.EligibleResources.ToArray(),
				Success = true,
			};
		}

		private EligibleResourceResult BuildEligibleResourceResult(EligibleResourceContext context, DateTimeOffset now)
		{
			var eligibleResources = GetEligibleResources(context, now).ToList();
			var usageDetails = eligibleResources.Select(resource => BuildResourceUsageDetails(resource, context)).ToList();
			return new EligibleResourceResult(context.ContextId, eligibleResources, usageDetails);
		}

		private ResourceUsageDetails BuildResourceUsageDetails(Resource resource, EligibleResourceContext context)
		{
			var reservationUsages = GetOverlappingReservationUsages(resource.GUID, context).ToList();
			var requestedCapacityIds = new HashSet<Guid>((context.RequiredCapacities ?? [])
				.Where(capacity => capacity != null)
				.Select(capacity => capacity.CapacityProfileID));
			var capacityUsageDetails = (resource.Capacities ?? [])
				.Where(capacity => capacity?.Value != null && (context.CalculateAllCapacities || requestedCapacityIds.Contains(capacity.CapacityProfileID)))
				.Select(capacity => BuildCapacityUsageDetails(capacity, reservationUsages, context))
				.ToList();

			var requestedCapabilityIds = new HashSet<Guid>((context.RequiredCapabilities ?? [])
				.Where(capability => capability != null)
				.Select(capability => capability.CapabilityProfileID));
			var capabilityUsageDetails = (resource.Capabilities ?? [])
				.Where(capability => capability != null && (context.CalculateAllCapabilities || requestedCapabilityIds.Contains(capability.CapabilityProfileID)))
				.Select(capability => BuildCapabilityUsageDetails(capability, reservationUsages))
				.ToList();

			var usageDetails = new ResourceUsageDetails(resource.GUID, capabilityUsageDetails)
			{
				ConcurrencyLeft = Math.Max(0, Math.Max(1, resource.MaxConcurrency) - (int)GetPeakUsage(reservationUsages, context, usage => 1m)),
			};

			usageDetails.CapacityUsageDetails.AddRange(capacityUsageDetails);
			return usageDetails;
		}

		private static CapacityUsageDetails BuildCapacityUsageDetails(MultiResourceCapacity capacity, IReadOnlyCollection<ReservationUsage> reservationUsages, EligibleResourceContext context)
		{
			if (!capacity.Value.MinDecimalQuantity.HasValue)
			{
				var consumption = GetPeakUsage(reservationUsages, context, usage => GetQuantity(usage, capacity.CapacityProfileID));
				return new CapacityUsageDetails(capacity.CapacityProfileID, capacity.Value.MaxDecimalQuantity - consumption);
			}

			var remainingRanges = BuildRemainingRanges(
				capacity.Value.MinDecimalQuantity.Value,
				capacity.Value.MaxDecimalQuantity,
				reservationUsages
					.SelectMany(usage => usage.Usage.RequiredCapacities ?? [])
					.Where(usage => usage.CapacityProfileID == capacity.CapacityProfileID && usage.RangeStart.HasValue)
					.Select(usage => new CapacityUsageRange(usage.RangeStart.Value, usage.RangeStart.Value + usage.DecimalQuantity)));

			return new CapacityUsageDetails(capacity.CapacityProfileID, remainingRanges.ToArray());
		}

		private static CapabilityUsageDetails BuildCapabilityUsageDetails(ResourceCapability capability, IReadOnlyCollection<ReservationUsage> reservationUsages)
		{
			if (!capability.IsTimeDynamic)
			{
				return new CapabilityUsageDetails(capability.CapabilityProfileID, null);
			}

			var bookedCapabilities = reservationUsages
				.SelectMany(usage => (usage.Usage.RequiredCapabilities ?? [])
					.Where(required => required.CapabilityProfileID == capability.CapabilityProfileID)
					.Select(required => new BookedCapability(new Net.Time.TimeRangeUtc(usage.Reservation.Start, usage.Reservation.End), required)))
				.ToList();

			var details = new CapabilityUsageDetails(capability.CapabilityProfileID, bookedCapabilities.Count > 0);
			details.BookedCapabilities.AddRange(bookedCapabilities);
			return details;
		}

		// Usage details describe what is left for the whole requested window, so the busiest moment of the window counts.
		private static decimal GetPeakUsage(IReadOnlyCollection<ReservationUsage> reservationUsages, EligibleResourceContext context, Func<ServiceResourceUsageDefinition, decimal> getUsage)
		{
			if (reservationUsages.Count == 0 || context?.TimeRange == null)
			{
				return 0;
			}

			var windowStart = context.TimeRange.Start;
			return reservationUsages
				.Select(usage => usage.Reservation.Start < windowStart ? windowStart : usage.Reservation.Start)
				.Distinct()
				.Select(moment => reservationUsages
					.Where(usage => usage.Reservation.Start <= moment && moment < usage.Reservation.End)
					.Sum(usage => getUsage(usage.Usage)))
				.Max();
		}

		private static decimal GetQuantity(ServiceResourceUsageDefinition usage, Guid capacityProfileId)
		{
			return (usage.RequiredCapacities ?? [])
				.Where(required => required.CapacityProfileID == capacityProfileId && !required.RangeStart.HasValue)
				.Sum(required => required.DecimalQuantity);
		}

		private static IReadOnlyCollection<CapacityUsageRange> BuildRemainingRanges(decimal minimum, decimal maximum, IEnumerable<CapacityUsageRange> occupiedRanges)
		{
			var occupied = occupiedRanges
				.Select(range => new CapacityUsageRange(Math.Max(minimum, range.RangeStart), Math.Min(maximum, range.RangeEnd)))
				.Where(range => range.RangeStart < range.RangeEnd)
				.OrderBy(range => range.RangeStart)
				.ToList();

			var remaining = new List<CapacityUsageRange>();
			var cursor = minimum;
			foreach (var range in occupied)
			{
				if (range.RangeStart > cursor)
				{
					remaining.Add(new CapacityUsageRange(cursor, range.RangeStart));
				}

				cursor = Math.Max(cursor, range.RangeEnd);
			}

			if (cursor < maximum)
			{
				remaining.Add(new CapacityUsageRange(cursor, maximum));
			}

			return remaining;
		}

		private IEnumerable<Resource> GetEligibleResources(EligibleResourceContext context, DateTimeOffset now)
		{
			IEnumerable<Resource> resources = _resources.Values;

			if (context?.ResourceFilter != null && !context.ResourceFilter.isEmpty())
			{
				resources = resources.Where(context.ResourceFilter.getLambda());
			}

			foreach (var resource in resources)
			{
				if (resource.Mode == ResourceMode.Unavailable ||
					(context?.TimeRange != null && !IsWithinAvailabilityWindow(resource, context.TimeRange.Start, context.TimeRange.Stop, now)) ||
					!HasRequiredCapabilities(resource, context?.RequiredCapabilities) ||
					!HasConcurrencyAvailable(resource, context) ||
					!HasRequiredCapacities(resource, context) ||
					HasTimeDynamicCapabilityConflict(resource, context?.RequiredCapabilities, GetOverlappingResourceUsages(resource.GUID, context)))
				{
					continue;
				}

				yield return Copy(resource);
			}
		}

		private static Resource Copy(Resource resource)
		{
			return (Resource)resource.Clone();
		}

		private static ResourcePool Copy(ResourcePool resourcePool)
		{
			return (ResourcePool)resourcePool.Clone();
		}

		private static ReservationInstance Copy(ReservationInstance reservation)
		{
			return (ReservationInstance)reservation.Clone();
		}

		// SRM starts a confirmed reservation as soon as its start time is reached, so a reservation that is confirmed
		// with a start time in the past is already running by the time the confirming call gets its response.
		private void ApplyImmediateStart(ReservationInstance reservation)
		{
			if (!StartConfirmedReservationsImmediately ||
				reservation.Status != ReservationStatus.Confirmed)
			{
				return;
			}

			var now = DateTime.UtcNow;
			if (reservation.Start <= now && reservation.End > now)
			{
				reservation.Status = ReservationStatus.Ongoing;
			}
		}

		private static bool HasRequiredCapabilities(Resource resource, IReadOnlyCollection<ResourceCapabilityUsage> requiredCapabilities)
		{
			if (requiredCapabilities == null || requiredCapabilities.Count == 0)
			{
				return true;
			}

			foreach (var required in requiredCapabilities)
			{
				if (required == null)
				{
					continue;
				}

				var capability = resource.Capabilities?.FirstOrDefault(x => x.CapabilityProfileID == required.CapabilityProfileID);
				if (capability == null)
				{
					return false;
				}

				if (!String.IsNullOrEmpty(required.RequiredDiscreet) &&
					!(capability.Value?.Discreets?.Contains(required.RequiredDiscreet) ?? false))
				{
					return false;
				}
			}

			return true;
		}

		private bool HasRequiredCapacities(Resource resource, EligibleResourceContext context)
		{
			var requiredCapacities = context?.RequiredCapacities;
			if (requiredCapacities == null || requiredCapacities.Count == 0)
			{
				return true;
			}

			return requiredCapacities
				.Where(required => required != null)
				.All(required => HasRequiredCapacity(resource, required, context));
		}

		private bool HasRequiredCapacity(Resource resource, MultiResourceCapacityUsage required, EligibleResourceContext context)
		{
			var capacity = resource.Capacities?.FirstOrDefault(x => x.CapacityProfileID == required.CapacityProfileID);
			if (capacity?.Value == null)
			{
				return false;
			}

			if (!required.RangeStart.HasValue)
			{
				var used = GetUsedQuantity(resource.GUID, required, context);
				return capacity.Value.MaxDecimalQuantity - used >= required.DecimalQuantity;
			}

			var resourceMin = capacity.Value.MinDecimalQuantity ?? Decimal.MinValue;
			var requiredStart = required.RangeStart.Value;
			var requiredEnd = requiredStart + required.DecimalQuantity;

			return requiredStart >= resourceMin
				&& requiredEnd <= capacity.Value.MaxDecimalQuantity
				&& !HasOverlappingRangeUsage(resource.GUID, required, context);
		}

		private bool HasConcurrencyAvailable(Resource resource, EligibleResourceContext context)
		{
			var reservationUsages = GetOverlappingReservationUsages(resource.GUID, context).ToList();
			return GetPeakUsage(reservationUsages, context, usage => 1m) + 1 <= Math.Max(1, resource.MaxConcurrency);
		}

		private IReadOnlyCollection<ResourceManagerErrorData> GetQuarantineErrorsForUpdatedResources(IReadOnlyCollection<Resource> updatedResources, bool forceQuarantine, DateTimeOffset now)
		{
			var quarantineErrors = new List<ResourceManagerErrorData>();

			foreach (var resource in updatedResources)
			{
				var maxConcurrency = Math.Max(1, resource.MaxConcurrency);
				var quarantinedPerReservation = new Dictionary<Guid, QuarantinedUsagesOnSingleReservation>();
				var usages = _reservationInstances.Values
					.Where(x => ConsumesCapacity(x.Status))
					.SelectMany(reservation => reservation.ResourcesInReservationInstance
						.OfType<ServiceResourceUsageDefinition>()
						.Where(usage => usage.GUID == resource.GUID)
						.Select(usage => new ReservationUsage(reservation, usage)))
					.OrderBy(x => x.Reservation.Start)
					.ThenBy(x => GetCreationOrder(x.Reservation.ID))
					.ThenBy(x => x.Reservation.ID)
					.ThenBy(x => x.Usage.ServiceDefinitionNodeID)
					.ToList();

				var acceptedUsages = new List<ReservationUsage>();
				foreach (var usage in usages)
				{
					if (!IsWithinAvailabilityWindow(resource, usage.Reservation.Start, usage.Reservation.End, now))
					{
						QuarantineUsage(quarantinedPerReservation, usage, QuarantineTrigger.Reason.ResourceAvailabilityWindowChanged, forceQuarantine);
						continue;
					}

					var overlappingAcceptedUsages = acceptedUsages
						.Where(x => RangesOverlap(usage.Reservation.Start, usage.Reservation.End, x.Reservation.Start, x.Reservation.End))
						.ToList();

					if (overlappingAcceptedUsages.Count >= maxConcurrency)
					{
						QuarantineUsage(quarantinedPerReservation, usage, QuarantineTrigger.Reason.ConcurrencyDowngraded, forceQuarantine);
						continue;
					}

					if (!HasRequiredCapabilities(resource, usage.Usage.RequiredCapabilities) ||
						HasTimeDynamicCapabilityConflict(resource, usage.Usage.RequiredCapabilities, overlappingAcceptedUsages.Select(x => x.Usage)))
					{
						QuarantineUsage(quarantinedPerReservation, usage, QuarantineTrigger.Reason.CapabilityDowngraded, forceQuarantine);
						continue;
					}

					// Summing all overlapping usages overstates the load when they do not overlap each other, as the concurrency check does.
					if (!HasCapacityAvailable(resource, usage.Usage, overlappingAcceptedUsages.Select(x => x.Usage).ToList()))
					{
						QuarantineUsage(quarantinedPerReservation, usage, QuarantineTrigger.Reason.CapacityDowngraded, forceQuarantine);
						continue;
					}

					acceptedUsages.Add(usage);
				}

				if (quarantinedPerReservation.Count == 0)
				{
					continue;
				}

				// A real DataMiner Agent rejects the update and only reports the impacted reservations as conflicting usages.
				quarantineErrors.Add(new ResourceManagerErrorData(ResourceManagerErrorData.Reason.ResourceUpdateCausedReservationsToGoToQuarantine, resource.GUID)
				{
					ConflictInformation = new ConflictResult
					{
						ResourceInConflict = resource,
						ConflictingUsages = quarantinedPerReservation.Values
							.SelectMany(x => x.QuarantinedUsages.Select(y => new UsageOnSingleReservation(y.QuarantinedResourceUsage, y.QuarantineTriggers, x.ReservationInstance)))
							.ToList(),
					},
				});
			}

			return quarantineErrors;
		}

		private void QuarantineUsage(IDictionary<Guid, QuarantinedUsagesOnSingleReservation> quarantinedPerReservation, ReservationUsage usage, QuarantineTrigger.Reason reason, bool forceQuarantine)
		{
			if (forceQuarantine)
			{
				MoveUsageToQuarantine(usage.Reservation, usage.Usage, reason);
			}

			AddQuarantinedUsage(quarantinedPerReservation, usage, Array.Empty<Guid>(), reason);
		}

		private static bool HasCapacityAvailable(Resource resource, ServiceResourceUsageDefinition usage, IReadOnlyCollection<ServiceResourceUsageDefinition> otherUsages)
		{
			if (UsesCompleteResource(usage))
			{
				return true;
			}

			return usage.RequiredCapacities.All(x => HasCapacityAvailable(resource, x, otherUsages));
		}

		/// <summary>
		/// Mirrors how a real DataMiner Agent reports a resource conflict on a reservation update: the reservation that
		/// loses the resource is reported as having to go to quarantine, triggered by the reservations from this request
		/// that claim the same resource. The reservation going to quarantine is not necessarily part of the request.
		/// </summary>
		private ResourceManagerErrorData BuildQuarantineError(IReadOnlyCollection<ReservationInstance> updatedReservations, DateTimeOffset now)
		{
			var updatedIds = new HashSet<Guid>(updatedReservations.Select(x => x.ID));

			var candidates = updatedReservations
				.Concat(_reservationInstances.Values.Where(x => !updatedIds.Contains(x.ID)))
				.Where(x => ConsumesCapacity(x.Status))
				.ToList();

			var resourceIds = updatedReservations
				.SelectMany(x => x.ResourcesInReservationInstance.OfType<ServiceResourceUsageDefinition>())
				.Select(x => x.GUID)
				.Distinct();

			var quarantinedPerReservation = new Dictionary<Guid, QuarantinedUsagesOnSingleReservation>();

			foreach (var resourceId in resourceIds)
			{
				if (!_resources.TryGetValue(resourceId, out var resource))
				{
					continue;
				}

				var maxConcurrency = Math.Max(1, resource.MaxConcurrency);

				var usages = candidates
					.SelectMany(reservation => reservation.ResourcesInReservationInstance
						.OfType<ServiceResourceUsageDefinition>()
						.Where(usage => usage.GUID == resourceId)
						.Select(usage => new ReservationUsage(reservation, usage)))
					.OrderBy(x => x.Reservation.Start)
					.ThenBy(x => GetCreationOrder(x.Reservation.ID))
					.ThenBy(x => x.Reservation.ID)
					.ThenBy(x => x.Usage.ServiceDefinitionNodeID)
					.ToList();

				var acceptedUsages = new List<ReservationUsage>();
				foreach (var usage in usages)
				{
					if (updatedIds.Contains(usage.Reservation.ID) && !IsWithinAvailabilityWindow(resource, usage.Reservation.Start, usage.Reservation.End, now))
					{
						AddQuarantinedUsage(
							quarantinedPerReservation,
							usage,
							new[] { usage.Reservation.ID },
							QuarantineTrigger.Reason.ReservationInstanceUpdated,
							QuarantineTrigger.ReservationConflictReason.OutsideResourceAvailabilityWindow);
						continue;
					}

					var overlappingAcceptedUsages = acceptedUsages
						.Where(x => RangesOverlap(usage.Reservation.Start, usage.Reservation.End, x.Reservation.Start, x.Reservation.End))
						.ToList();

					if (overlappingAcceptedUsages.Count < maxConcurrency &&
						!HasTimeDynamicCapabilityConflict(resource, usage.Usage.RequiredCapabilities, overlappingAcceptedUsages.Select(x => x.Usage)))
					{
						acceptedUsages.Add(usage);
						continue;
					}

					var triggerIds = overlappingAcceptedUsages
						.Select(x => x.Reservation.ID)
						.Concat(new[] { usage.Reservation.ID })
						.Where(updatedIds.Contains)
						.Distinct()
						.ToList();

					if (triggerIds.Count == 0)
					{
						continue;
					}

					// A usage that requires another value for a time-dynamic capability than the overlapping usages is
					// reported the same way as a usage that exceeds the concurrency: the resource is not available to it.
					var reason = overlappingAcceptedUsages.Count < maxConcurrency ? QuarantineTrigger.Reason.CapabilityDowngraded : QuarantineTrigger.Reason.ConcurrencyDowngraded;
					AddQuarantinedUsage(quarantinedPerReservation, usage, triggerIds, reason);
				}
			}

			if (quarantinedPerReservation.Count == 0)
			{
				return null;
			}

			// The Agent does not fill in the subject; the impacted reservations are reported through MustBeMovedToQuarantine.
			return new ResourceManagerErrorData(ResourceManagerErrorData.Reason.ReservationUpdateCausedReservationsToGoToQuarantine, (Guid?)null)
			{
				MustBeMovedToQuarantine = quarantinedPerReservation.Values.ToList(),
			};
		}

		private static void AddQuarantinedUsage(
			IDictionary<Guid, QuarantinedUsagesOnSingleReservation> quarantinedPerReservation,
			ReservationUsage usage,
			IEnumerable<Guid> triggerIds,
			QuarantineTrigger.Reason reason,
			QuarantineTrigger.ReservationConflictReason conflictReason = QuarantineTrigger.ReservationConflictReason.None)
		{
			if (!quarantinedPerReservation.TryGetValue(usage.Reservation.ID, out var quarantined))
			{
				quarantined = new QuarantinedUsagesOnSingleReservation
				{
					ReservationInstance = usage.Reservation,
					QuarantinedUsages = new List<QuarantinedResourceUsageDefinition>(),
				};

				quarantinedPerReservation[usage.Reservation.ID] = quarantined;
			}

			var triggers = triggerIds
				.Select(x => new QuarantineTrigger
				{
					QuarantineReason = reason,
					ReservationConflictType = conflictReason,
					ReservationUpdateTrigger = new ReservationDifference { ReservationId = x },
				})
				.ToList();

			if (triggers.Count == 0)
			{
				triggers.Add(new QuarantineTrigger { QuarantineReason = reason, ReservationConflictType = conflictReason });
			}

			quarantined.QuarantinedUsages.Add(new QuarantinedResourceUsageDefinition
			{
				QuarantinedResourceUsage = usage.Usage,
				QuarantineTriggers = triggers,
			});
		}

		private long GetCreationOrder(Guid reservationId)
		{
			return _reservationCreationOrder.TryGetValue(reservationId, out var order) ? order : Int64.MaxValue;
		}

		private static void MoveUsageToQuarantine(ReservationInstance reservation, ServiceResourceUsageDefinition usage, QuarantineTrigger.Reason reason)
		{
			if (!reservation.ResourcesInReservationInstance.Remove(usage))
			{
				return;
			}

			reservation.IsQuarantined = true;
			reservation.QuarantinedResources.Add(new QuarantinedResourceUsageDefinition
			{
				QuarantinedResourceUsage = usage,
				QuarantineTriggers = [new QuarantineTrigger { QuarantineReason = reason }],
			});
		}

		private bool TryGetUnavailableResourceId(ReservationInstance reservation, out Guid resourceId)
		{
			resourceId = Guid.Empty;
			if (!ConsumesCapacity(reservation.Status))
			{
				return false;
			}

			var unavailableUsage = reservation.ResourcesInReservationInstance
				.OfType<ServiceResourceUsageDefinition>()
				.FirstOrDefault(x => _resources.TryGetValue(x.GUID, out var resource) && resource.Mode == ResourceMode.Unavailable);
			if (unavailableUsage == null)
			{
				return false;
			}

			resourceId = unavailableUsage.GUID;
			return true;
		}

		private bool HasReservationConflict(ReservationInstance reservation, IEnumerable<ReservationInstance> existingReservations, DateTimeOffset now)
		{
			if (!ConsumesCapacity(reservation.Status))
			{
				return false;
			}

			var existingUsages = existingReservations
				.Where(x => x.ID != reservation.ID)
				.Where(x => ConsumesCapacity(x.Status) && RangesOverlap(reservation.Start, reservation.End, x.Start, x.End))
				.SelectMany(x => x.ResourcesInReservationInstance.OfType<ServiceResourceUsageDefinition>())
				.ToList();

			var reservationUsages = reservation.ResourcesInReservationInstance.OfType<ServiceResourceUsageDefinition>().ToList();
			foreach (var usage in reservationUsages)
			{
				if (!_resources.TryGetValue(usage.GUID, out var resource))
				{
					continue;
				}

				if (!IsWithinAvailabilityWindow(resource, reservation.Start, reservation.End, now))
				{
					return true;
				}

				var otherUsages = existingUsages
					.Concat(reservationUsages.Where(x => !ReferenceEquals(x, usage)))
					.Where(x => x.GUID == usage.GUID)
					.ToList();

				if (otherUsages.Count + 1 > Math.Max(1, resource.MaxConcurrency))
				{
					return true;
				}

				if (!HasRequiredCapabilities(resource, usage.RequiredCapabilities) ||
					HasTimeDynamicCapabilityConflict(resource, usage.RequiredCapabilities, otherUsages))
				{
					return true;
				}

				if (UsesCompleteResource(usage))
				{
					continue;
				}

				foreach (var requiredCapacity in usage.RequiredCapacities ?? Enumerable.Empty<MultiResourceCapacityUsage>())
				{
					if (!HasCapacityAvailable(resource, requiredCapacity, otherUsages))
					{
						return true;
					}
				}
			}

			return false;
		}

		/// <summary>
		/// Mirrors how a real DataMiner Agent checks a usage against the fixed boundaries and the rolling window of the
		/// resource's availability window. A resource without an availability window is always available.
		/// </summary>
		private static bool IsWithinAvailabilityWindow(Resource resource, DateTime start, DateTime end, DateTimeOffset now)
		{
			if (resource.AvailabilityWindow is not BasicAvailabilityWindow window)
			{
				return true;
			}

			var availableUntil = window.AvailableUntil;
			var rollingWindow = window.RollingWindowConfiguration?.WindowTime;
			if (rollingWindow.HasValue)
			{
				var rollingEnd = now.Add(rollingWindow.Value);
				if (rollingEnd < availableUntil)
				{
					availableUntil = rollingEnd;
				}
			}

			return ToUtcOffset(start) >= window.AvailableFrom && ToUtcOffset(end) <= availableUntil;
		}

		private static DateTimeOffset ToUtcOffset(DateTime dateTime)
		{
			return new DateTimeOffset(dateTime.Kind == DateTimeKind.Local ? dateTime.ToUniversalTime() : DateTime.SpecifyKind(dateTime, DateTimeKind.Utc));
		}

		private static bool UsesCompleteResource(ServiceResourceUsageDefinition usage)
		{
			return usage.UsesCompleteCapacity || usage.RequiredCapacities == null || usage.RequiredCapacities.Count == 0;
		}

		// A time-dynamic capability takes the value required by its bookings, so a real DataMiner Agent refuses a usage that
		// requires a different value than an overlapping usage of the same resource.
		private static bool HasTimeDynamicCapabilityConflict(Resource resource, IReadOnlyCollection<ResourceCapabilityUsage> requiredCapabilities, IEnumerable<ServiceResourceUsageDefinition> otherUsages)
		{
			if (requiredCapabilities == null || requiredCapabilities.Count == 0)
			{
				return false;
			}

			var otherRequiredCapabilities = otherUsages
				.SelectMany(x => x.RequiredCapabilities ?? Enumerable.Empty<ResourceCapabilityUsage>())
				.ToList();

			foreach (var required in requiredCapabilities)
			{
				if (required == null)
				{
					continue;
				}

				var capability = resource.Capabilities?.FirstOrDefault(x => x.CapabilityProfileID == required.CapabilityProfileID);
				if (capability == null || !capability.IsTimeDynamic)
				{
					continue;
				}

				if (otherRequiredCapabilities.Any(x => x.CapabilityProfileID == required.CapabilityProfileID && !String.Equals(x.RequiredString, required.RequiredString, StringComparison.Ordinal)))
				{
					return true;
				}
			}

			return false;
		}

		private static bool HasCapacityAvailable(Resource resource, MultiResourceCapacityUsage requiredCapacity, IReadOnlyCollection<ServiceResourceUsageDefinition> otherUsages)
		{
			var capacity = resource.Capacities?.FirstOrDefault(x => x.CapacityProfileID == requiredCapacity.CapacityProfileID);
			if (capacity?.Value == null)
			{
				return false;
			}

			var usedCapacities = otherUsages
				.SelectMany(x => x.RequiredCapacities ?? Enumerable.Empty<MultiResourceCapacityUsage>())
				.Where(x => x.CapacityProfileID == requiredCapacity.CapacityProfileID)
				.ToList();

			if (requiredCapacity.RangeStart.HasValue)
			{
				var requiredStart = requiredCapacity.RangeStart.Value;
				var requiredEnd = requiredStart + requiredCapacity.DecimalQuantity;
				var resourceMin = capacity.Value.MinDecimalQuantity ?? Decimal.MinValue;
				var resourceMax = capacity.Value.MaxDecimalQuantity;

				return requiredStart >= resourceMin &&
					requiredEnd <= resourceMax &&
					!usedCapacities
						.Where(x => x.RangeStart.HasValue)
						.Any(x => RangesOverlap(requiredStart, requiredEnd, x.RangeStart.Value, x.RangeStart.Value + x.DecimalQuantity));
			}

			var usedQuantity = usedCapacities
				.Where(x => !x.RangeStart.HasValue)
				.Sum(x => x.DecimalQuantity);

			return capacity.Value.MaxDecimalQuantity - usedQuantity >= requiredCapacity.DecimalQuantity;
		}

		private decimal GetUsedQuantity(Guid resourceId, MultiResourceCapacityUsage requiredCapacity, EligibleResourceContext context)
		{
			var reservationUsages = GetOverlappingReservationUsages(resourceId, context).ToList();
			return GetPeakUsage(reservationUsages, context, usage => GetQuantity(usage, requiredCapacity.CapacityProfileID));
		}

		private bool HasOverlappingRangeUsage(Guid resourceId, MultiResourceCapacityUsage requiredCapacity, EligibleResourceContext context)
		{
			var requiredStart = requiredCapacity.RangeStart.Value;
			var requiredEnd = requiredStart + requiredCapacity.DecimalQuantity;

			return GetOverlappingResourceUsages(resourceId, context)
				.SelectMany(x => x.RequiredCapacities ?? Enumerable.Empty<MultiResourceCapacityUsage>())
				.Where(x => x.CapacityProfileID == requiredCapacity.CapacityProfileID && x.RangeStart.HasValue)
				.Any(x => RangesOverlap(requiredStart, requiredEnd, x.RangeStart.Value, x.RangeStart.Value + x.DecimalQuantity));
		}

		private IEnumerable<ServiceResourceUsageDefinition> GetOverlappingResourceUsages(Guid resourceId, EligibleResourceContext context)
		{
			return GetOverlappingReservationUsages(resourceId, context).Select(x => x.Usage);
		}

		private IEnumerable<ReservationUsage> GetOverlappingReservationUsages(Guid resourceId, EligibleResourceContext context)
		{
			if (context?.TimeRange == null)
			{
				yield break;
			}

			foreach (var reservation in _reservationInstances.Values)
			{
				if (!ConsumesCapacity(reservation.Status) ||
					IsIgnoredReservation(reservation, context) ||
					!RangesOverlap(context.TimeRange.Start, context.TimeRange.Stop, reservation.Start, reservation.End))
				{
					continue;
				}

				foreach (var usage in reservation.ResourcesInReservationInstance.OfType<ServiceResourceUsageDefinition>())
				{
					if (usage.GUID == resourceId)
					{
						yield return new ReservationUsage(reservation, usage);
					}
				}
			}
		}

		private static bool ConsumesCapacity(ReservationStatus status)
		{
			return status == ReservationStatus.Pending ||
				status == ReservationStatus.Confirmed ||
				status == ReservationStatus.Ongoing;
		}

		private static bool IsIgnoredReservation(ReservationInstance reservation, EligibleResourceContext context)
		{
			return context.ReservationIdToIgnore != null && reservation.ID == context.ReservationIdToIgnore.Id;
		}

		private static bool RangesOverlap(DateTime start1, DateTime end1, DateTime start2, DateTime end2)
		{
			return start1 < end2 && start2 < end1;
		}

		private static bool RangesOverlap(decimal start1, decimal end1, decimal start2, decimal end2)
		{
			return start1 < end2 && start2 < end1;
		}

		private sealed class ReservationUsage
		{
			public ReservationUsage(ReservationInstance reservation, ServiceResourceUsageDefinition usage)
			{
				Reservation = reservation;
				Usage = usage;
			}

			public ReservationInstance Reservation { get; }

			public ServiceResourceUsageDefinition Usage { get; }
		}
	}
}
