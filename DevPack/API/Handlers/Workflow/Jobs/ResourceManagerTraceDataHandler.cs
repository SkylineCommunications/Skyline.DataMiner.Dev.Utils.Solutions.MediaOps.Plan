namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Newtonsoft.Json;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Apps.ManagerStore.Select;
	using Skyline.DataMiner.Net.Exceptions;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.Profiles;
	using Skyline.DataMiner.Net.ResourceManager.Helpers;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Net.ResponseErrorData;
	using Skyline.DataMiner.Net.SRM.Capabilities;
	using Skyline.DataMiner.Net.SRM.Capacities;
	using Skyline.DataMiner.Net.SRM.Quarantine;
	using Skyline.DataMiner.Net.Time;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.Core;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio;

	using CoreReservation = Net.ResourceManager.Objects.ReservationInstance;
	using CoreResource = Net.Messages.Resource;

	// Translates core ResourceManager errors into DevPack job resource errors keyed per reservation (SubjectId). The resource,
	// capacity and capability ids are surfaced; the consumer is responsible for resolving the capacity and capability ids to names.
	internal sealed class ResourceManagerTraceDataHandler : ITraceDataHandler<ResourceManagerErrorData>
	{
		private readonly MediaOpsPlanApi planApi;

		private readonly IReadOnlyDictionary<Guid, CoreReservation> submittedReservations;

		private readonly IReadOnlyDictionary<Guid, CoreReservation> persistedReservations;

		private readonly Dictionary<Guid, MediaOpsTraceData> traceDataPerReservationId = new Dictionary<Guid, MediaOpsTraceData>();

		private readonly Dictionary<Guid, string> resourceNameByDomId = new Dictionary<Guid, string>();

		public ResourceManagerTraceDataHandler(
			MediaOpsPlanApi planApi,
			IEnumerable<CoreReservation> submittedReservations = null,
			IEnumerable<CoreReservation> persistedReservations = null)
		{
			this.planApi = planApi ?? throw new ArgumentNullException(nameof(planApi));
			this.submittedReservations = (submittedReservations ?? Enumerable.Empty<CoreReservation>()).ToDictionary(x => x.ID);
			this.persistedReservations = (persistedReservations ?? Enumerable.Empty<CoreReservation>()).ToDictionary(x => x.ID);
		}

		public IReadOnlyDictionary<Guid, MediaOpsTraceData> Translate(ICollection<ResourceManagerErrorData> resourceManagerErrors)
		{
			if (resourceManagerErrors == null)
			{
				throw new ArgumentNullException(nameof(resourceManagerErrors));
			}

			traceDataPerReservationId.Clear();
			resourceNameByDomId.Clear();

			if (resourceManagerErrors.Count == 0)
			{
				return traceDataPerReservationId;
			}

			var reservationUpdateCausedReservationsToGoToQuarantineErrors = resourceManagerErrors.Where(x => x.ErrorReason == ResourceManagerErrorData.Reason.ReservationUpdateCausedReservationsToGoToQuarantine).ToList();
			var resourceRequirementErrors = resourceManagerErrors.Where(IsResourceRequirementError).ToList();

			// The DevPack surfaces resources by their Resource Studio (DOM) id, so the core resource ids in the errors are
			// resolved to their DOM counterparts in a batched query (one or more backend calls, depending on filter size).
			var domResourceIdByCoreId = BuildDomResourceIdByCoreId(
				reservationUpdateCausedReservationsToGoToQuarantineErrors,
				resourceRequirementErrors);

			HandleReservationUpdateCausedReservationsToGoToQuarantine(reservationUpdateCausedReservationsToGoToQuarantineErrors, domResourceIdByCoreId);
			HandleResourceRequirementErrors(resourceRequirementErrors, domResourceIdByCoreId);

			// Errors that are not one of the known types are added to their reservation's trace data as raw defaults.
			AddDefaultTraceData(GetUnknownErrors(resourceManagerErrors));

			return traceDataPerReservationId;
		}

		private static List<ResourceManagerErrorData> GetUnknownErrors(ICollection<ResourceManagerErrorData> resourceManagerErrors)
		{
			return resourceManagerErrors
				.Where(x => x.ErrorReason != ResourceManagerErrorData.Reason.ReservationUpdateCausedReservationsToGoToQuarantine
					&& !IsResourceRequirementError(x))
				.ToList();
		}

		// The capability and capacity requirements of a resource usage are validated together by the core software, which
		// does not always report the matching reason for the requirement that could not be met. The reported requirement
		// (and not the reason) therefore determines which error is surfaced, so both reasons are handled the same way.
		private static bool IsResourceRequirementError(ResourceManagerErrorData error)
		{
			return error.ErrorReason == ResourceManagerErrorData.Reason.ResourceCapacityInvalid
				|| error.ErrorReason == ResourceManagerErrorData.Reason.ResourceCapabilityInvalid;
		}

		private static IEnumerable<Guid> GetInvalidCapabilityIds(ResourceManagerErrorData error)
		{
			return new[]
			{
				error.ResourceCapabilityUsage?.CapabilityProfileID ?? Guid.Empty,
				error.ResourceCapability?.CapabilityProfileID ?? Guid.Empty,
			}
			.Where(x => x != Guid.Empty)
			.Distinct();
		}

		// A clash on the linked parameter of a time-dependent capability is reported with the ID of that linked parameter,
		// which is not a Resource Studio capability. It is surfaced as its parent capability instead.
		private static IEnumerable<Guid> GetInvalidCapabilityIds(ResourceManagerErrorData error, IReadOnlyDictionary<Guid, Guid> parentCapabilityIdByLinkedId)
		{
			return GetInvalidCapabilityIds(error)
				.Select(x => parentCapabilityIdByLinkedId.TryGetValue(x, out var parentCapabilityId) ? parentCapabilityId : x)
				.Distinct();
		}

		private Dictionary<Guid, Guid> BuildParentCapabilityIdByLinkedId(IEnumerable<ResourceManagerErrorData> requirementErrors)
		{
			var parentCapabilityIdByLinkedId = new Dictionary<Guid, Guid>();

			var reportedCapabilityIds = requirementErrors.SelectMany(GetInvalidCapabilityIds).ToHashSet();
			if (reportedCapabilityIds.Count == 0)
			{
				return parentCapabilityIdByLinkedId;
			}

			// The linked parameter does not reference its parent, so the parents are looked up by the link stored in their remarks.
			var filter = ProfileProvider.AllCapabilitiesFilter.AND(new ORFilterElement<Net.Profiles.Parameter>(reportedCapabilityIds.Select(id => ParameterExposers.Remarks.Contains(id.ToString())).ToArray()));
			foreach (var parentCapability in planApi.CoreHelpers.ProfileProvider.GetParameters(filter))
			{
				if (parentCapability.IsTimeDependent(out var link) && reportedCapabilityIds.Contains(link.LinkedParameterId))
				{
					parentCapabilityIdByLinkedId[link.LinkedParameterId] = parentCapability.ID;
				}
			}

			return parentCapabilityIdByLinkedId;
		}

		private static IEnumerable<Guid> GetInvalidCapacityIds(ResourceManagerErrorData error)
		{
			return new[]
			{
				error.ResourceCapacityUsage?.CapacityProfileID ?? Guid.Empty,
				error.ResourceCapacity?.CapacityProfileID ?? Guid.Empty,
				error.CapacityProfileId ?? Guid.Empty,
			}
			.Concat(error.CapacityProfileIds ?? Enumerable.Empty<Guid>())
			.Where(x => x != Guid.Empty)
			.Distinct();
		}

		private Dictionary<Guid, Guid> BuildDomResourceIdByCoreId(
			IEnumerable<ResourceManagerErrorData> quarantineErrors,
			IEnumerable<ResourceManagerErrorData> requirementErrors)
		{
			var coreResourceIds = new HashSet<Guid>();

			foreach (var error in quarantineErrors)
			{
				foreach (var coreResourceId in GetReportedUsages(error).Select(x => x.CoreResourceId))
				{
					coreResourceIds.Add(coreResourceId);
				}
			}

			foreach (var error in requirementErrors)
			{
				if (error.ResourceId.HasValue)
				{
					coreResourceIds.Add(error.ResourceId.Value);
				}
			}

			if (coreResourceIds.Count == 0)
			{
				return new Dictionary<Guid, Guid>();
			}

			var selectedFields = new SelectedFields<DomInstance>()
				.Add(SlcResource_StudioIds.Sections.ResourceInternalProperties.Resource_Id)
				.Add(SlcResource_StudioIds.Sections.ResourceInfo.Name);

			FilterElement<DomInstance> Filter(Guid coreResourceId) =>
				DomInstanceExposers.DomDefinitionId.Equal(SlcResource_StudioIds.Definitions.Resource.Id)
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcResource_StudioIds.Sections.ResourceInternalProperties.Resource_Id).Equal(coreResourceId));

			var domResourceIdByCoreId = new Dictionary<Guid, Guid>();
			foreach (var partialObject in planApi.DomHelpers.SlcResourceStudioHelper.GetResourceStudioFields(coreResourceIds, Filter, selectedFields))
			{
				if (!partialObject.TryGetValue<Guid>(SlcResource_StudioIds.Sections.ResourceInternalProperties.Resource_Id, out var coreId)
					|| coreId == Guid.Empty)
				{
					continue;
				}

				domResourceIdByCoreId[coreId] = partialObject.Id.Id;

				if (partialObject.TryGetValue<string>(SlcResource_StudioIds.Sections.ResourceInfo.Name, out var name) && !String.IsNullOrWhiteSpace(name))
				{
					resourceNameByDomId[partialObject.Id.Id] = name;
				}
			}

			return domResourceIdByCoreId;
		}

		private void HandleReservationUpdateCausedReservationsToGoToQuarantine(
			IReadOnlyCollection<ResourceManagerErrorData> quarantineErrors,
			IReadOnlyDictionary<Guid, Guid> domResourceIdByCoreId)
		{
			// The same resource can be reported by multiple quarantined reservations for the same reservation update, which
			// results in a single error per updated reservation and resource that lists all conflicting bookings.
			var unavailableResources = new Dictionary<Tuple<Guid, Guid>, UnavailableResource>();

			foreach (var error in quarantineErrors)
			{
				var reported = false;

				foreach (var usage in GetReportedUsages(error))
				{
					if (!domResourceIdByCoreId.TryGetValue(usage.CoreResourceId, out var domResourceId))
					{
						planApi.Logger.Error(this, $"Could not resolve a Resource Studio resource for core resource {usage.CoreResourceId}.");
						continue;
					}

					foreach (var reservationId in GetTraceDataKeys(error, usage))
					{
						var key = Tuple.Create(reservationId, domResourceId);
						if (!unavailableResources.TryGetValue(key, out var unavailableResource))
						{
							submittedReservations.TryGetValue(reservationId, out var submittedReservation);
							unavailableResource = new UnavailableResource(reservationId, domResourceId, usage.CoreResourceId, submittedReservation);
							unavailableResources.Add(key, unavailableResource);
						}

						unavailableResource.Add(usage);
						reported = true;
					}
				}

				if (!reported)
				{
					AddFallbackTraceData(error);
				}
			}

			try
			{
				AddConflictingReservationsFromStorage(unavailableResources.Values.Where(x => x.RequiresLookup).ToList());
			}
			catch (Exception ex) when (ex is DataMinerException || ex is TimeoutException)
			{
				planApi.Logger.Warning(this, $"Unable to enrich resource conflict details from Resource Manager reads. Conflicts reported by Resource Manager will still be returned. {ex}");
			}

			foreach (var unavailableResource in unavailableResources.Values)
			{
				EmitResourceNotAvailableError(unavailableResource);
			}
		}

		// The usages are reported on the reservation that loses the resource. When no usage has to be moved to quarantine,
		// the core software can report the conflicting usages instead.
		private static IEnumerable<ReportedUsage> GetReportedUsages(ResourceManagerErrorData error)
		{
			var quarantinedUsages = (error.MustBeMovedToQuarantine ?? new List<QuarantinedUsagesOnSingleReservation>())
				.Where(x => x != null)
				.SelectMany(x => (x.QuarantinedUsages ?? new List<QuarantinedResourceUsageDefinition>())
					.Where(y => y?.QuarantinedResourceUsage != null)
					.Select(y => new ReportedUsage(x.ReservationInstance, y.QuarantinedResourceUsage.GUID, y.QuarantineTriggers)))
				.ToList();

			if (quarantinedUsages.Count > 0)
			{
				return quarantinedUsages;
			}

			return (error.ConflictInformation?.ConflictingUsages ?? Enumerable.Empty<UsageOnSingleReservation>())
				.Where(x => x?.Usage != null)
				.Select(x => new ReportedUsage(x.Instance as CoreReservation, x.Usage.GUID, x.Triggers))
				.ToList();
		}

		// Overlap alone does not establish a conflict: concurrent usages can coexist.
		private void AddConflictingReservationsFromStorage(ICollection<UnavailableResource> unavailableResources)
		{
			if (unavailableResources.Count == 0)
			{
				return;
			}

			FilterElement<CoreReservation> Filter(UnavailableResource x) =>
				ReservationInstanceExposers.ResourceIDsInReservationInstance.Contains(x.CoreResourceId)
				.AND(ReservationInstanceExposers.Start.LessThan(x.RequestedTimeRange.Stop))
				.AND(ReservationInstanceExposers.End.GreaterThan(x.RequestedTimeRange.Start));

			var reservations = planApi.CoreHelpers.ResourceManagerHelper.GetReservationInstances(unavailableResources, Filter)
				.Where(x => x != null && ClaimsResources(x))
				.GroupBy(x => x.ID)
				.Select(x => x.First())
				.ToList();
			var resourcesById = planApi.CoreHelpers.ResourceManagerHelper
				.GetResources(unavailableResources.Select(x => x.CoreResourceId), id => Skyline.DataMiner.Net.Messages.ResourceExposers.ID.Equal(id))
				.ToDictionary(x => x.ID);
			var capacityIds = resourcesById.Values
				.Where(x => x.Capacities != null)
				.SelectMany(x => x.Capacities)
				.Select(x => x.CapacityProfileID)
				.Distinct()
				.ToList();
			var capacitiesById = capacityIds.Count == 0
				? new Dictionary<Guid, Capacity>()
				: planApi.Capacities.Read(capacityIds).ToDictionary(x => x.Id);

			foreach (var missingCapacityId in capacityIds.Where(x => !capacitiesById.ContainsKey(x)))
			{
				planApi.Logger.Warning(this, $"Cannot identify capacity conflicts for capacity {missingCapacityId}: the capacity profile is unavailable.");
			}

			var reservationsById = reservations.ToDictionary(x => x.ID);
			foreach (var persistedReservation in persistedReservations.Values)
			{
				reservationsById[persistedReservation.ID] = persistedReservation;
			}

			foreach (var unavailableResource in unavailableResources)
			{
				if (unavailableResource.SubmittedReservation == null)
				{
					planApi.Logger.Warning(this, $"Cannot check overlapping bookings for reservation {unavailableResource.ReservationId}: the submitted reservation is unavailable.");
					continue;
				}

				if (!resourcesById.TryGetValue(unavailableResource.CoreResourceId, out var resource))
				{
					planApi.Logger.Warning(this, $"Cannot check overlapping bookings for core resource {unavailableResource.CoreResourceId}: the resource is unavailable.");
					continue;
				}

				var candidates = reservationsById.Values.Where(x =>
					x.ID != unavailableResource.ReservationId
					&& ClaimsResources(x)
					&& x.ResourcesInReservationInstance.Any(y => y.GUID == unavailableResource.CoreResourceId)
					&& x.TimeRange.Start < unavailableResource.RequestedTimeRange.Stop
					&& unavailableResource.RequestedTimeRange.Start < x.TimeRange.Stop)
					.ToList();
				var concurrencyConflicts = GetConcurrencyConflicts(unavailableResource, resource.MaxConcurrency, candidates);
				var capacityConflicts = GetCapacityConflicts(unavailableResource, resource, capacitiesById, candidates);

				foreach (var reservation in candidates)
				{
					if (concurrencyConflicts.Contains(reservation.ID)
						|| capacityConflicts.Contains(reservation.ID)
						|| HasTimeDependentCapabilityConflict(unavailableResource, resource, reservation))
					{
						unavailableResource.AddConflictingReservation(reservation);
					}
				}
			}
		}

		private static HashSet<Guid> GetConcurrencyConflicts(UnavailableResource unavailableResource, int maxConcurrency, IReadOnlyCollection<CoreReservation> candidates)
		{
			var requested = unavailableResource.SubmittedReservation;
			var resourceId = unavailableResource.CoreResourceId;
			long GetEffectiveConcurrencyCount(CoreReservation reservation) =>
				reservation.ResourcesInReservationInstance
					.Where(x => x.GUID == resourceId)
					.Sum(x => x.ConcurrencyUsageType == ConcurrencyUsageType.None
						? 0L
						: x.ConcurrencyUsageType == ConcurrencyUsageType.All
							? (long)Math.Max(1, maxConcurrency)
							: 1L);

			var requestedCount = GetEffectiveConcurrencyCount(requested);
			if (requestedCount <= 0)
			{
				return new HashSet<Guid>();
			}

			var candidateUsages = candidates
				.Select(x => (Reservation: x, Count: GetEffectiveConcurrencyCount(x)))
				.Where(x => x.Count > 0)
				.ToList();
			var range = unavailableResource.RequestedTimeRange;
			DateTime Start(CoreReservation x) => x.TimeRange.Start > range.Start ? x.TimeRange.Start : range.Start;
			DateTime End(CoreReservation x) => x.TimeRange.Stop < range.Stop ? x.TimeRange.Stop : range.Stop;

			var events = candidateUsages.SelectMany(x =>
				new[] { (Time: Start(x.Reservation), Delta: x.Count), (Time: End(x.Reservation), Delta: -x.Count) })
				.Concat(new[] { (Time: range.Start, Delta: 0L), (Time: range.Stop, Delta: 0L) })
				.GroupBy(x => x.Time)
				.Select(x => (Time: x.Key, Delta: x.Sum(y => y.Delta)))
				.OrderBy(x => x.Time)
				.ToList();
			var eventIndices = events.Select((x, i) => (x.Time, Index: i)).ToDictionary(x => x.Time, x => x.Index);
			// Prefix counts let each booking be checked for an overloaded interval without rescanning all usages.
			var overloadedPrefix = new long[events.Count];
			var activeCount = requestedCount;
			for (var i = 0; i < events.Count - 1; i++)
			{
				activeCount += events[i].Delta;
				overloadedPrefix[i + 1] = overloadedPrefix[i] + (activeCount > Math.Max(1, maxConcurrency) ? 1L : 0L);
			}

			return candidateUsages
				.Where(x => overloadedPrefix[eventIndices[End(x.Reservation)]] > overloadedPrefix[eventIndices[Start(x.Reservation)]])
				.Select(x => x.Reservation.ID)
				.ToHashSet();
		}

		private static HashSet<Guid> GetCapacityConflicts(
			UnavailableResource unavailableResource,
			CoreResource resource,
			IReadOnlyDictionary<Guid, Capacity> capacitiesById,
			IReadOnlyCollection<CoreReservation> candidates)
		{
			var conflictingReservations = new HashSet<Guid>();
			if (resource.Capacities == null || resource.Capacities.Count == 0 || unavailableResource.SubmittedReservation == null)
			{
				return conflictingReservations;
			}

			var requestedUsesCompleteCapacity = UsesCompleteCapacity(unavailableResource.SubmittedReservation, unavailableResource.CoreResourceId);
			foreach (var candidate in candidates)
			{
				if (requestedUsesCompleteCapacity || UsesCompleteCapacity(candidate, unavailableResource.CoreResourceId))
				{
					conflictingReservations.Add(candidate.ID);
				}
			}

			foreach (var resourceCapacity in resource.Capacities)
			{
				if (resourceCapacity?.Value == null
					|| !capacitiesById.TryGetValue(resourceCapacity.CapacityProfileID, out var capacityDefinition))
				{
					continue;
				}

				if (capacityDefinition is NumberCapacity)
				{
					conflictingReservations.UnionWith(GetNumberCapacityConflicts(
						unavailableResource,
						resourceCapacity.CapacityProfileID,
						resourceCapacity.Value.MaxDecimalQuantity,
						candidates));
				}
				else if (capacityDefinition is RangeCapacity && resourceCapacity.Value.MinDecimalQuantity.HasValue)
				{
					conflictingReservations.UnionWith(GetRangeCapacityConflicts(
						unavailableResource,
						resourceCapacity.CapacityProfileID,
						resourceCapacity.Value.MinDecimalQuantity.Value,
						resourceCapacity.Value.MaxDecimalQuantity,
						candidates));
				}
			}

			return conflictingReservations;
		}

		private static bool UsesCompleteCapacity(CoreReservation reservation, Guid resourceId)
		{
			return reservation.ResourcesInReservationInstance
				.Any(x => x.GUID == resourceId && x.UsesCompleteCapacity);
		}

		private static HashSet<Guid> GetNumberCapacityConflicts(
			UnavailableResource unavailableResource,
			Guid capacityId,
			decimal availableQuantity,
			IReadOnlyCollection<CoreReservation> candidates)
		{
			var resourceId = unavailableResource.CoreResourceId;
			var requestedQuantity = GetCapacityUsage(unavailableResource.SubmittedReservation, resourceId, capacityId);
			if (requestedQuantity <= 0)
			{
				return new HashSet<Guid>();
			}

			var range = unavailableResource.RequestedTimeRange;
			DateTime Start(CoreReservation x) => x.TimeRange.Start > range.Start ? x.TimeRange.Start : range.Start;
			DateTime End(CoreReservation x) => x.TimeRange.Stop < range.Stop ? x.TimeRange.Stop : range.Stop;

			var candidateUsages = candidates
				.Select(x => (Reservation: x, Quantity: GetCapacityUsage(x, resourceId, capacityId)))
				.Where(x => x.Quantity > 0)
				.ToList();
			var events = candidateUsages.SelectMany(x => new[]
			{
				(Time: Start(x.Reservation), Delta: x.Quantity),
				(Time: End(x.Reservation), Delta: -x.Quantity),
			})
				.Concat(new[] { (Time: range.Start, Delta: 0m), (Time: range.Stop, Delta: 0m) })
				.GroupBy(x => x.Time)
				.Select(x => (Time: x.Key, Delta: x.Sum(y => y.Delta)))
				.OrderBy(x => x.Time)
				.ToList();
			var eventIndices = events.Select((x, i) => (x.Time, Index: i)).ToDictionary(x => x.Time, x => x.Index);
			var overloadedPrefix = new int[events.Count];
			var activeQuantity = requestedQuantity;
			for (var i = 0; i < events.Count - 1; i++)
			{
				activeQuantity += events[i].Delta;
				overloadedPrefix[i + 1] = overloadedPrefix[i] + (activeQuantity > availableQuantity ? 1 : 0);
			}

			return candidateUsages
				.Where(x => overloadedPrefix[eventIndices[End(x.Reservation)]] > overloadedPrefix[eventIndices[Start(x.Reservation)]])
				.Select(x => x.Reservation.ID)
				.ToHashSet();
		}

		private static HashSet<Guid> GetRangeCapacityConflicts(
			UnavailableResource unavailableResource,
			Guid capacityId,
			decimal minimum,
			decimal maximum,
			IReadOnlyCollection<CoreReservation> candidates)
		{
			var resourceId = unavailableResource.CoreResourceId;
			var requestedRanges = GetCapacityUsages(unavailableResource.SubmittedReservation, resourceId)
				.Where(x => x.CapacityProfileID == capacityId && x.RangeStart.HasValue && x.DecimalQuantity > 0)
				.Where(x => x.RangeStart.Value >= minimum && x.RangeStart.Value + x.DecimalQuantity <= maximum)
				.ToList();
			if (requestedRanges.Count == 0)
			{
				return new HashSet<Guid>();
			}

			var timeRange = unavailableResource.RequestedTimeRange;
			return candidates
				.Where(candidate => candidate.TimeRange.Start < timeRange.Stop && timeRange.Start < candidate.TimeRange.Stop)
				.Where(candidate => GetCapacityUsages(candidate, resourceId)
					.Where(x => x.CapacityProfileID == capacityId && x.RangeStart.HasValue && x.DecimalQuantity > 0)
					.Where(x => x.RangeStart.Value >= minimum && x.RangeStart.Value + x.DecimalQuantity <= maximum)
					.Any(candidateRange => requestedRanges.Any(requestedRange =>
						RangesOverlap(
							requestedRange.RangeStart.Value,
							requestedRange.RangeStart.Value + requestedRange.DecimalQuantity,
							candidateRange.RangeStart.Value,
							candidateRange.RangeStart.Value + candidateRange.DecimalQuantity))))
				.Select(x => x.ID)
				.ToHashSet();
		}

		private static decimal GetCapacityUsage(CoreReservation reservation, Guid resourceId, Guid capacityId)
		{
			return GetCapacityUsages(reservation, resourceId)
				.Where(x => x.CapacityProfileID == capacityId)
				.Sum(x => x.DecimalQuantity);
		}

		private static IEnumerable<MultiResourceCapacityUsage> GetCapacityUsages(CoreReservation reservation, Guid resourceId)
		{
			return reservation.ResourcesInReservationInstance
				.Where(x => x.GUID == resourceId)
				.SelectMany(x => x.RequiredCapacities ?? Enumerable.Empty<MultiResourceCapacityUsage>());
		}

		private static bool RangesOverlap(decimal start1, decimal end1, decimal start2, decimal end2)
		{
			return start1 < end2 && start2 < end1;
		}

		private static bool HasTimeDependentCapabilityConflict(UnavailableResource unavailableResource, CoreResource resource, CoreReservation candidate)
		{
			var dynamicCapabilityIds = (resource.Capabilities ?? Enumerable.Empty<ResourceCapability>())
				.Where(x => x.IsTimeDynamic)
				.Select(x => x.CapabilityProfileID)
				.ToHashSet();
			var requestedCapabilities = unavailableResource.SubmittedReservation.ResourcesInReservationInstance
				.Where(x => x.GUID == unavailableResource.CoreResourceId)
				.SelectMany(x => x.RequiredCapabilities ?? Enumerable.Empty<ResourceCapabilityUsage>())
				.Where(x => dynamicCapabilityIds.Contains(x.CapabilityProfileID) && x.RequiredString != null)
				.ToList();

			return candidate.ResourcesInReservationInstance
				.Where(x => x.GUID == unavailableResource.CoreResourceId)
				.SelectMany(x => x.RequiredCapabilities ?? Enumerable.Empty<ResourceCapabilityUsage>())
				.Any(x => x.RequiredString != null && requestedCapabilities.Any(y =>
					y.CapabilityProfileID == x.CapabilityProfileID
					&& !String.Equals(y.RequiredString, x.RequiredString, StringComparison.Ordinal)));
		}

		private static bool ClaimsResources(CoreReservation reservation)
		{
			return reservation.Status != ReservationStatus.Ended
				&& reservation.Status != ReservationStatus.Canceled
				&& reservation.Status != ReservationStatus.Interrupted;
		}

		private void EmitResourceNotAvailableError(UnavailableResource unavailableResource)
		{
			var domResourceId = unavailableResource.DomResourceId;
			var resourceName = resourceNameByDomId.TryGetValue(domResourceId, out var name) ? name : domResourceId.ToString();

			var conflictingReservations = unavailableResource.ConflictingReservations
				.OrderBy(x => x.TimeRange.Start)
				.ToList();

			var errorMessage = $"Resource '{resourceName}' is not available during the requested time range.";
			if (conflictingReservations.Count > 0)
			{
				errorMessage += $" It is already in use by {conflictingReservations.Count} other booking(s).";
			}

			GetOrCreateTraceData(unavailableResource.ReservationId).Add(new JobResourceNotAvailableError
			{
				ErrorMessage = errorMessage,
				ResourceId = domResourceId,
				ConflictingJobIds = conflictingReservations.Select(GetJobId).Where(x => x != Guid.Empty).Distinct().ToList(),
			});

			var conflicts = conflictingReservations.Count > 0
				? String.Join(", ", conflictingReservations.Select(DescribeBooking))
				: "none could be identified";

			planApi.Logger.Error(this, $"Resource '{resourceName}' ({domResourceId}) is not available for reservation {unavailableResource.ReservationId}. Conflicting bookings: {conflicts}.");
		}

		private static string DescribeBooking(CoreReservation reservation)
		{
			var jobId = GetJobId(reservation);
			var owner = jobId != Guid.Empty ? $"job {jobId}" : "no job";

			return $"reservation {reservation.ID} of {owner} ({reservation.TimeRange.Start:O} - {reservation.TimeRange.Stop:O})";
		}

		private static Guid GetJobId(CoreReservation reservation)
		{
			if (reservation.Properties?.Dictionary == null
				|| !reservation.Properties.Dictionary.TryGetValue(CoreJobHandler.JobIdPropertyName, out var value))
			{
				return Guid.Empty;
			}

			return Guid.TryParse(Convert.ToString(value), out var jobId) ? jobId : Guid.Empty;
		}

		private void AddFallbackTraceData(ResourceManagerErrorData error)
		{
			var fallbackKeys = GetFallbackKeys(error).ToList();
			if (fallbackKeys.Count == 0)
			{
				planApi.Logger.Error(this, $"Error with reason {error.ErrorReason} could not be linked to a reservation. Error message: {error.Message}");
				return;
			}

			foreach (var reservationId in fallbackKeys)
			{
				AddRawFallback(GetOrCreateTraceData(reservationId), error);
			}
		}

		// The quarantine is reported against the reservation update that triggered it, which is the reservation the DevPack is
		// creating or updating. SubjectId is not filled in for this error reason, so it is only used as a fallback.
		private IEnumerable<Guid> GetTraceDataKeys(ResourceManagerErrorData error, ReportedUsage usage)
		{
			var triggerReservationIds = usage.Triggers
				.Where(x => x?.ReservationUpdateTrigger != null && x.ReservationUpdateTrigger.ReservationId != Guid.Empty)
				.Select(x => x.ReservationUpdateTrigger.ReservationId)
				.Distinct()
				.ToList();

			if (triggerReservationIds.Count > 0)
			{
				return triggerReservationIds;
			}

			planApi.Logger.Error(this, $"Error with reason {error.ErrorReason} has no reservation update trigger. Falling back to the subject or impacted reservation.");

			return GetFallbackKeys(error, usage.Reservation);
		}

		private IEnumerable<Guid> GetFallbackKeys(ResourceManagerErrorData error)
		{
			return (error.MustBeMovedToQuarantine ?? new List<QuarantinedUsagesOnSingleReservation>())
				.Select(x => x?.ReservationInstance)
				.DefaultIfEmpty(null)
				.SelectMany(x => GetFallbackKeys(error, x))
				.Distinct();
		}

		private IEnumerable<Guid> GetFallbackKeys(ResourceManagerErrorData error, CoreReservation impactedReservation)
		{
			var subjectId = error.SubjectId.GetValueOrDefault();
			if (subjectId != Guid.Empty)
			{
				yield return subjectId;
				yield break;
			}

			var impactedReservationId = impactedReservation?.ID ?? Guid.Empty;
			if (impactedReservationId != Guid.Empty)
			{
				yield return impactedReservationId;
			}
		}

		private void HandleResourceRequirementErrors(
			IReadOnlyCollection<ResourceManagerErrorData> requirementErrors,
			IReadOnlyDictionary<Guid, Guid> domResourceIdByCoreId)
		{
			var parentCapabilityIdByLinkedId = BuildParentCapabilityIdByLinkedId(requirementErrors);

			foreach (var error in requirementErrors)
			{
				if (!TryGetReservationId(error, out var reservationId))
				{
					continue;
				}

				var traceData = GetOrCreateTraceData(reservationId);

				if (!TryGetDomResourceId(error, domResourceIdByCoreId, out var domResourceId))
				{
					AddRawFallback(traceData, error);
					continue;
				}

				var reported = false;

				// A single error can report an invalid capability and an invalid capacity at the same time, in which case
				// both are surfaced so the consumer knows every requirement that could not be met.
				foreach (var capabilityId in GetInvalidCapabilityIds(error, parentCapabilityIdByLinkedId))
				{
					traceData.Add(new JobResourceInvalidCapabilityError
					{
						ErrorMessage = error.Message,
						ResourceId = domResourceId,
						CapabilityId = capabilityId,
					});

					reported = true;
				}

				foreach (var capacityId in GetInvalidCapacityIds(error))
				{
					traceData.Add(new JobResourceInvalidCapacityError
					{
						ErrorMessage = error.Message,
						ResourceId = domResourceId,
						CapacityId = capacityId,
					});

					reported = true;
				}

				if (!reported)
				{
					// The requirement that could not be met is unknown, so only the resource it applies to is surfaced.
					planApi.Logger.Error(this, $"Error with reason {error.ErrorReason} does not report a capability or a capacity. Error message: {error.Message}");

					traceData.Add(new JobResourceError
					{
						ErrorMessage = error.Message,
						ResourceId = domResourceId,
					});
				}
			}
		}

		private bool TryGetDomResourceId(ResourceManagerErrorData error, IReadOnlyDictionary<Guid, Guid> domResourceIdByCoreId, out Guid domResourceId)
		{
			domResourceId = Guid.Empty;

			if (!error.ResourceId.HasValue || !domResourceIdByCoreId.TryGetValue(error.ResourceId.Value, out domResourceId))
			{
				planApi.Logger.Error(this, $"Could not resolve a Resource Studio resource for core resource {error.ResourceId}.");
				return false;
			}

			return true;
		}

		private bool TryGetReservationId(ResourceManagerErrorData error, out Guid reservationId)
		{
			reservationId = error.SubjectId.GetValueOrDefault();
			if (reservationId == Guid.Empty)
			{
				planApi.Logger.Error(this, $"Error with reason {error.ErrorReason} has empty SubjectId. This should not happen. Error message: {error.Message}");
				return false;
			}

			return true;
		}

		private void AddRawFallback(MediaOpsTraceData traceData, ResourceManagerErrorData error)
		{
			planApi.Logger.Error(this, $"Falling back to the raw error data (ToString) for an error with reason {error.ErrorReason}.");
			traceData.Add(new MediaOpsErrorData { ErrorMessage = error.ToString() });
		}

		private MediaOpsTraceData GetOrCreateTraceData(Guid id)
		{
			if (!traceDataPerReservationId.TryGetValue(id, out var traceData))
			{
				traceData = new MediaOpsTraceData();
				traceDataPerReservationId[id] = traceData;
			}

			return traceData;
		}

		private void AddDefaultTraceData(ICollection<ResourceManagerErrorData> resourceManagerErrors)
		{
			foreach (var error in resourceManagerErrors)
			{
				if (!TryGetReservationId(error, out var reservationId))
				{
					continue;
				}

				GetOrCreateTraceData(reservationId).Add(new MediaOpsErrorData
				{
					ErrorMessage = error.ToString(),
				});
			}
		}

		// A resource usage that the core software reported as unavailable, on the reservation that loses the resource.
		private sealed class ReportedUsage
		{
			public ReportedUsage(CoreReservation reservation, Guid coreResourceId, IEnumerable<QuarantineTrigger> triggers)
			{
				Reservation = reservation;
				CoreResourceId = coreResourceId;
				Triggers = triggers?.ToList() ?? new List<QuarantineTrigger>();
			}

			public CoreReservation Reservation { get; }

			public Guid CoreResourceId { get; }

			public IReadOnlyCollection<QuarantineTrigger> Triggers { get; }
		}

		// A resource that is not available to an updated reservation, together with the bookings it conflicts with.
		private sealed class UnavailableResource
		{
			private readonly Dictionary<Guid, CoreReservation> conflictingReservationsById = new Dictionary<Guid, CoreReservation>();

			private TimeRangeUtc triggeredTimeRange;

			private TimeRangeUtc reportedTimeRange;

			public UnavailableResource(Guid reservationId, Guid domResourceId, Guid coreResourceId, CoreReservation submittedReservation)
			{
				ReservationId = reservationId;
				DomResourceId = domResourceId;
				CoreResourceId = coreResourceId;
				SubmittedReservation = submittedReservation;
			}

			public Guid ReservationId { get; }

			public Guid DomResourceId { get; }

			public Guid CoreResourceId { get; }

			public CoreReservation SubmittedReservation { get; }

			public TimeRangeUtc RequestedTimeRange => triggeredTimeRange ?? SubmittedReservation?.TimeRange ?? reportedTimeRange;

			public IEnumerable<CoreReservation> ConflictingReservations => conflictingReservationsById.Values;

			public bool RequiresLookup => RequestedTimeRange != null;

			public void Add(ReportedUsage usage)
			{
				triggeredTimeRange = triggeredTimeRange
					?? usage.Triggers.Select(x => x?.ReservationUpdateTrigger).FirstOrDefault(x => x != null && x.ReservationId == ReservationId && x.NewTimeRange != null)?.NewTimeRange;

				var reservation = usage.Reservation;
				if (reservation == null || reservation.ID == Guid.Empty)
				{
					return;
				}

				if (reservation.ID != ReservationId)
				{
					AddConflictingReservation(reservation);
					return;
				}

				reportedTimeRange = reportedTimeRange ?? reservation.TimeRange;
			}

			public void AddConflictingReservation(CoreReservation reservation)
			{
				conflictingReservationsById[reservation.ID] = reservation;
			}
		}
	}
}
