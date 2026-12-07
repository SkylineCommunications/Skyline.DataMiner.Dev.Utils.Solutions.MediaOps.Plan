namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.SDM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.ActivityHelper;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;

	using SLDataGateway.API.Types.Querying;

	/// <summary>
	/// Provides repository operations for managing <see cref="Capability"/> objects.
	/// </summary>
	internal class CapabilitiesRepository : Repository, ICapabilitiesRepository
	{
		/// <summary>
		/// The fields that can be selected in a partial read.
		/// </summary>
		internal static readonly ProjectionPartialReader<Capability>.ProjectedField[] PartialFields =
		{
			ProjectionPartialReader<Capability>.ProjectedField.Scalar(CapabilityExposers.Id, x => x.Id),
			ProjectionPartialReader<Capability>.ProjectedField.Scalar(CapabilityExposers.Name, x => x.Name),
			ProjectionPartialReader<Capability>.ProjectedField.Scalar(CapabilityExposers.IsMandatory, x => x.IsMandatory),
			ProjectionPartialReader<Capability>.ProjectedField.Scalar(CapabilityExposers.IsTimeDependent, x => x.IsTimeDependent),
			ProjectionPartialReader<Capability>.ProjectedField.Collection(CapabilityExposers.Discretes, x => x.Discretes.Where(d => d != null)),
		};

		private readonly CapabilityFilterTranslator filterTranslator = new CapabilityFilterTranslator();
		private readonly ProjectionPartialReader<Capability> partialReader;

		/// <summary>
		/// Initializes a new instance of the <see cref="CapabilitiesRepository"/> class.
		/// </summary>
		/// <param name="planApi">The MediaOps Plan API instance.</param>
		public CapabilitiesRepository(MediaOpsPlanApi planApi) : base(planApi)
		{
			partialReader = new ProjectionPartialReader<Capability>(Read, ReadPaged, PartialFields);
			SystemCapabilities = new SystemCapabilities(planApi);
		}

		public SystemCapabilities SystemCapabilities { get; private set; }

		/// <summary>
		/// Gets the total number of capabilities in the repository.
		/// </summary>
		/// <returns>The total count of capabilities.</returns>
		public long Count()
		{
			return Count(new TRUEFilterElement<Capability>());
		}

		/// <summary>
		/// Gets the number of capabilities that match the specified filter.
		/// </summary>
		/// <param name="filter">The filter criteria to apply when counting capabilities.</param>
		/// <returns>The count of capabilities matching the filter.</returns>
		public long Count(FilterElement<Capability> filter)
		{
			if (filter == null)
			{
				throw new ArgumentNullException(nameof(filter));
			}

			if (filter.isEmpty())
			{
				return 0;
			}

			return ActivityHelper.Track(nameof(CapabilitiesRepository), nameof(Count), act =>
			{
				var paramFilter = filterTranslator.TranslateFilter(filter);
				return PlanApi.CoreHelpers.ProfileProvider.CountCapabilities(paramFilter);
			});
		}

		/// <summary>
		/// Gets the number of capabilities that match the specified query.
		/// </summary>
		/// <param name="query">The query criteria to apply when counting capabilities.</param>
		/// <returns>The count of capabilities matching the query.</returns>
		public long Count(IQuery<Capability> query)
		{
			if (query == null)
			{
				throw new ArgumentNullException(nameof(query));
			}

			if (query.Filter.isEmpty())
			{
				return 0;
			}

			return PlanApi.CoreHelpers.ProfileProvider.CountCapabilities(TranslateToParameterQuery(query));
		}

		/// <summary>
		/// Creates a new capability in the repository.
		/// </summary>
		/// <param name="apiObject">The capability to create.</param>
		/// <returns>The created capability.</returns>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="apiObject"/> is <c>null</c>.</exception>
		/// <exception cref="InvalidOperationException">Thrown when attempting to create an existing capability.</exception>
		/// <exception cref="MediaOpsException">Thrown when the creation operation fails for the specified capability.</exception>
		public Capability Create(Capability apiObject)
		{
			PlanApi.Logger.Information(this, "Creating new Capability...");

			if (apiObject == null)
			{
				throw new ArgumentNullException(nameof(apiObject));
			}

			return ActivityHelper.Track(nameof(CapabilitiesRepository), nameof(Create), act =>
			{
				if (!apiObject.IsNew)
				{
					throw new InvalidOperationException("Not possible to use method Create for an existing capability. Use CreateOrUpdate or Update instead.");
				}

				if (!CoreCapabilityHandler.TryCreateOrUpdate(PlanApi, [apiObject], out var result))
				{
					result.ThrowSingleException(apiObject.Id);
				}

				act?.AddTag("CapabilityId", result.SuccessfulItems.Single());

				return new Capability(result.SuccessfulItems.Single());
			});
		}

		/// <summary>
		/// Creates multiple new capabilities in the repository.
		/// </summary>
		/// <param name="apiObjects">The collection of capabilities to create.</param>
		/// <returns>A read-only collection containing the created capabilities.</returns>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="apiObjects"/> is <c>null</c>.</exception>
		/// <exception cref="InvalidOperationException">Thrown when attempting to create existing capabilities.</exception>
		/// <exception cref="MediaOpsBulkException{Guid}">Thrown when the bulk creation operation fails for one or more capabilities.</exception>
		public IReadOnlyCollection<Capability> Create(IEnumerable<Capability> apiObjects)
		{
			if (apiObjects == null)
			{
				throw new ArgumentNullException(nameof(apiObjects));
			}

			var list = apiObjects.ToList();
			return ActivityHelper.Track(nameof(CapabilitiesRepository), nameof(Create), act =>
			{
				var existingCapabilities = list.Where(x => !x.IsNew);
				if (existingCapabilities.Any())
				{
					throw new InvalidOperationException("Not possible to use method Create for existing capabilities. Use CreateOrUpdate or Update instead.");
				}

				if (!CoreCapabilityHandler.TryCreateOrUpdate(PlanApi, list, out var result))
				{
					result.ThrowBulkException();
				}

				act?.AddTag("CapabilityIds", string.Join(", ", result.SuccessfulIds));

				return result.SuccessfulItems.Select(x => new Capability(x)).ToList();
			});
		}

		/// <summary>
		/// Creates new capabilities or updates existing ones in the repository.
		/// </summary>
		/// <param name="apiObjects">The collection of capabilities to create or update.</param>
		/// <returns>A read-only collection containing the created or updated capabilities.</returns>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="apiObjects"/> is <c>null</c>.</exception>
		/// <exception cref="MediaOpsBulkException{Guid}">Thrown when the bulk create or update operation fails for one or more capabilities.</exception>
		public IReadOnlyCollection<Capability> CreateOrUpdate(IEnumerable<Capability> apiObjects)
		{
			if (apiObjects == null)
			{
				throw new ArgumentNullException(nameof(apiObjects));
			}

			var list = apiObjects.ToList();
			return ActivityHelper.Track(nameof(CapabilitiesRepository), nameof(CreateOrUpdate), act =>
			{
				if (!CoreCapabilityHandler.TryCreateOrUpdate(PlanApi, list, out var result))
				{
					result.ThrowBulkException();
				}

				act?.AddTag("Created or Updated Capabilities", String.Join(", ", result.SuccessfulIds));
				act?.AddTag("Created or Updated Capabilities Count", result.SuccessfulIds.Count);

				return result.SuccessfulItems.Select(x => new Capability(x)).ToList();
			});
		}

		/// <summary>
		/// Deletes capabilities with the specified identifiers from the repository.
		/// </summary>
		/// <param name="apiObjectIds">The unique identifiers of the capabilities to delete.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="apiObjectIds"/> is <c>null</c>.</exception>
		/// <exception cref="MediaOpsBulkException{Guid}">Thrown when the bulk deletion operation fails for one or more capabilities.</exception>
		public void Delete(IEnumerable<Guid> apiObjectIds)
		{
			if (apiObjectIds == null)
			{
				throw new ArgumentNullException(nameof(apiObjectIds));
			}

			var capabilitiesToDelete = Read(apiObjectIds.ToArray());

			ActivityHelper.Track(nameof(CapabilitiesRepository), nameof(Delete), act =>
			{
				if (!CoreCapabilityHandler.TryDelete(PlanApi, capabilitiesToDelete?.ToList(), out var result))
				{
					result.ThrowBulkException();
				}

				act?.AddTag("Removed Capabilities", String.Join(", ", result.SuccessfulIds));
				act?.AddTag("Removed Capabilities Count", result.SuccessfulIds.Count);
			});
		}

		/// <summary>
		/// Deletes the specified capabilities from the repository.
		/// </summary>
		/// <param name="oToDelete">The capabilities to delete.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="oToDelete"/> is <c>null</c>.</exception>
		public void Delete(IEnumerable<Capability> oToDelete)
		{
			if (oToDelete == null)
			{
				throw new ArgumentNullException(nameof(oToDelete));
			}

			Delete(oToDelete.Select(x => x.Id).ToArray());
		}

		/// <summary>
		/// Deletes the specified capability from the repository.
		/// </summary>
		/// <param name="oToDelete">The capability to delete.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="oToDelete"/> is <c>null</c>.</exception>
		/// <exception cref="MediaOpsException">Thrown when the deletion operation fails for the specified capability.</exception>
		public void Delete(Capability oToDelete)
		{
			if (oToDelete == null)
			{
				throw new ArgumentNullException(nameof(oToDelete));
			}

			Delete(oToDelete.Id);
		}

		/// <summary>
		/// Deletes the specified capability from the repository.
		/// </summary>
		/// <param name="apiObjectId">The unique identifier of the capability to delete.</param>
		/// <exception cref="MediaOpsException">Thrown when the deletion operation fails for the specified capability.</exception>
		public void Delete(Guid apiObjectId)
		{
			var capabilityToDelete = Read(apiObjectId);
			if (capabilityToDelete == null)
			{
				return;
			}

			ActivityHelper.Track(nameof(CapabilitiesRepository), nameof(Delete), act =>
			{
				if (!CoreCapabilityHandler.TryDelete(PlanApi, [capabilityToDelete], out var result))
				{
					result.ThrowSingleException(apiObjectId);
				}

				act?.AddTag("CapabilityId", result.SuccessfulIds.First());
			});
		}

		/// <summary>
		/// Reads a single capability by its unique identifier.
		/// </summary>
		/// <param name="id">The unique identifier of the capability.</param>
		/// <returns>The capability with the specified identifier, or <c>null</c> if not found.</returns>
		/// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is <see cref="Guid.Empty"/>.</exception>
		public Capability Read(Guid id)
		{
			PlanApi.Logger.Information(this, $"Reading Capability with ID: {id}...");

			if (id == Guid.Empty)
			{
				throw new ArgumentException(nameof(id));
			}

			return Read(CapabilityExposers.Id.Equal(id)).FirstOrDefault();
		}

		/// <summary>
		/// Reads multiple capabilities by their unique identifiers.
		/// </summary>
		/// <param name="ids">A collection of unique identifiers.</param>
		/// <returns>An enumerable collection of capabilities matching the specified identifiers.</returns>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="ids"/> is <c>null</c>.</exception>
		public IEnumerable<Capability> Read(IEnumerable<Guid> ids)
		{
			if (ids == null)
			{
				throw new ArgumentNullException(nameof(ids));
			}

			if (!ids.Any())
			{
				return Array.Empty<Capability>();
			}

			return Read(new ORFilterElement<Capability>(ids.Select(x => CapabilityExposers.Id.Equal(x)).ToArray()));
		}

		/// <summary>
		/// Reads all capabilities from the repository.
		/// </summary>
		/// <returns>An enumerable collection of all capabilities.</returns>
		public IEnumerable<Capability> Read()
		{
			return Read(new TRUEFilterElement<Capability>());
		}

		/// <summary>
		/// Reads capabilities that match the specified filter.
		/// </summary>
		/// <param name="filter">The filter criteria to apply when reading capabilities.</param>
		/// <returns>An enumerable collection of capabilities matching the filter.</returns>
		public IEnumerable<Capability> Read(FilterElement<Capability> filter)
		{
			if (filter.isEmpty())
			{
				return Enumerable.Empty<Capability>();
			}

			return ActivityHelper.Track(nameof(CapabilitiesRepository), nameof(Read), act =>
			{
				var paramFilter = filterTranslator.TranslateFilter(filter);
				return PlanApi.CoreHelpers.ProfileProvider.GetCapabilities(paramFilter).Select(x => new Capability(x));
			});
		}

		/// <summary>
		/// Reads capabilities that match the specified query.
		/// </summary>
		/// <param name="query">The query criteria to apply when reading capabilities.</param>
		/// <returns>An enumerable collection of capabilities matching the query.</returns>
		public IEnumerable<Capability> Read(IQuery<Capability> query)
		{
			if (query == null)
			{
				throw new ArgumentNullException(nameof(query));
			}

			if (query.Filter.isEmpty())
			{
				return Enumerable.Empty<Capability>();
			}

			return PlanApi.CoreHelpers.ProfileProvider.GetCapabilities(TranslateToParameterQuery(query)).Select(x => new Capability(x));
		}

		/// <inheritdoc/>
		public IEnumerable<PartialObject<Capability>> ReadPartial(IPartialQuery<Capability> partialQuery)
		{
			return partialReader.ReadPartial(partialQuery);
		}

		/// <inheritdoc/>
		public IEnumerable<IPagedResult<PartialObject<Capability>>> ReadPartialPaged(IPartialQuery<Capability> partialQuery)
		{
			return partialReader.ReadPartialPaged(partialQuery, MediaOpsPlanApi.DefaultPageSize);
		}

		/// <inheritdoc/>
		public IEnumerable<IPagedResult<PartialObject<Capability>>> ReadPartialPaged(IPartialQuery<Capability> partialQuery, int pageSize)
		{
			return partialReader.ReadPartialPaged(partialQuery, pageSize);
		}

		/// <summary>
		/// Reads all capabilities in pages.
		/// </summary>
		/// <returns>An enumerable collection of pages, where each page contains a collection of capabilities.</returns>
		public IEnumerable<IPagedResult<Capability>> ReadPaged()
		{
			return ReadPaged(new TRUEFilterElement<Capability>());
		}

		/// <summary>
		/// Reads capabilities that match the specified filter in pages.
		/// </summary>
		/// <param name="filter">The filter criteria to apply when reading capabilities.</param>
		/// <returns>An enumerable collection of pages, where each page contains capabilities matching the filter.</returns>
		public IEnumerable<IPagedResult<Capability>> ReadPaged(FilterElement<Capability> filter)
		{
			return ReadPaged(filter, MediaOpsPlanApi.DefaultPageSize);
		}

		/// <summary>
		/// Reads capabilities that match the specified query in pages.
		/// </summary>
		/// <param name="query">The query criteria to apply when reading capabilities.</param>
		/// <returns>An enumerable collection of pages, where each page contains capabilities matching the query.</returns>
		public IEnumerable<IPagedResult<Capability>> ReadPaged(IQuery<Capability> query)
		{
			if (query == null)
			{
				throw new ArgumentNullException(nameof(query));
			}

			return ReadPaged(query, MediaOpsPlanApi.DefaultPageSize);
		}

		/// <summary>
		/// Reads capabilities that match the specified filter in pages with a custom page size.
		/// </summary>
		/// <param name="filter">The filter criteria to apply when reading capabilities.</param>
		/// <param name="pageSize">The number of items per page.</param>
		/// <returns>An enumerable collection of pages, where each page contains up to the specified number of capabilities matching the filter.</returns>
		public IEnumerable<IPagedResult<Capability>> ReadPaged(FilterElement<Capability> filter, int pageSize)
		{
			if (filter == null)
			{
				throw new ArgumentNullException(nameof(filter));
			}

			if (pageSize <= 0)
			{
				throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be greater than zero.");
			}

			return ReadPagedIterator(filter, pageSize);
		}

		/// <summary>
		/// Reads capabilities that match the specified query in pages with a custom page size.
		/// </summary>
		/// <param name="query">The query criteria to apply when reading capabilities.</param>
		/// <param name="pageSize">The number of items per page.</param>
		/// <returns>An enumerable collection of pages, where each page contains up to the specified number of capabilities matching the query.</returns>
		public IEnumerable<IPagedResult<Capability>> ReadPaged(IQuery<Capability> query, int pageSize)
		{
			if (query == null)
			{
				throw new ArgumentNullException(nameof(query));
			}

			if (pageSize <= 0)
			{
				throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be greater than zero.");
			}

			if (query.Filter.isEmpty())
			{
				return Enumerable.Empty<IPagedResult<Capability>>();
			}

			return ReadPagedIterator(query, pageSize);
		}

		/// <summary>
		/// Reads all capabilities in pages.
		/// </summary>
		/// <param name="pageSize">The number of items per page.</param>
		/// <returns>An enumerable collection of pages, where each page contains a collection of capabilities.</returns>
		public IEnumerable<IPagedResult<Capability>> ReadPaged(int pageSize)
		{
			return ReadPaged(new TRUEFilterElement<Capability>(), pageSize);
		}

		/// <summary>
		/// Updates an existing capability in the repository.
		/// </summary>
		/// <param name="apiObject">The capability to update.</param>
		/// <returns>The updated capability.</returns>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="apiObject"/> is <c>null</c>.</exception>
		/// <exception cref="InvalidOperationException">Thrown when attempting to update a new capability that doesn't exist yet.</exception>
		/// <exception cref="MediaOpsException">Thrown when the update operation fails for the specified capability.</exception>
		public Capability Update(Capability apiObject)
		{
			if (apiObject == null)
			{
				throw new ArgumentNullException(nameof(apiObject));
			}

			PlanApi.Logger.Information(this, $"Updating existing capability {apiObject.Name}...");

			return ActivityHelper.Track(nameof(CapabilitiesRepository), nameof(Update), act =>
			{
				if (apiObject.IsNew)
				{
					throw new InvalidOperationException("Not possible to use method Update for new capability. Use Create or CreateOrUpdate instead.");
				}

				if (!CoreCapabilityHandler.TryCreateOrUpdate(PlanApi, new[] { apiObject }, out var result))
				{
					result.ThrowSingleException(apiObject.Id);
				}

				act?.AddTag("CapabilityId", result.SuccessfulIds.Single());

				return new Capability(result.SuccessfulItems.Single());
			});
		}

		/// <summary>
		/// Updates multiple existing capabilities in the repository.
		/// </summary>
		/// <param name="apiObjects">The collection of capabilities to update.</param>
		/// <returns>A read-only collection containing the updated capabilities.</returns>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="apiObjects"/> is <c>null</c>.</exception>
		/// <exception cref="InvalidOperationException">Thrown when attempting to update new capabilities that don't exist yet.</exception>
		/// <exception cref="MediaOpsBulkException{Guid}">Thrown when the bulk update operation fails for one or more capabilities.</exception>
		public IReadOnlyCollection<Capability> Update(IEnumerable<Capability> apiObjects)
		{
			if (apiObjects == null)
			{
				throw new ArgumentNullException(nameof(apiObjects));
			}

			var list = apiObjects.ToList();
			return ActivityHelper.Track(nameof(CapabilitiesRepository), nameof(Update), act =>
			{
				var newCapabilities = list.Where(x => x.IsNew);
				if (newCapabilities.Any())
				{
					throw new InvalidOperationException("Not possible to use method Update for new capabilities. Use Create or CreateOrUpdate instead.");
				}

				if (!CoreCapabilityHandler.TryCreateOrUpdate(PlanApi, list, out var result))
				{
					result.ThrowBulkException();
				}

				act?.AddTag("CapabilityIds", String.Join(", ", result.SuccessfulIds));

				return result.SuccessfulItems.Select(x => new Capability(x)).ToList();
			});
		}

		private IEnumerable<IPagedResult<Capability>> ReadPagedIterator(FilterElement<Capability> filter, int pageSize)
		{
			var pageNumber = 0;
			var paramFilter = filterTranslator.TranslateFilter(filter);
			var items = PlanApi.CoreHelpers.ProfileProvider.GetCapabilitiesPaged(paramFilter, pageSize);
			var enumerator = items.GetEnumerator();
			var hasNext = enumerator.MoveNext();

			while (hasNext)
			{
				var page = enumerator.Current;
				hasNext = enumerator.MoveNext();
				yield return new PagedResult<Capability>(page.Select(x => new Capability(x)), pageNumber++, pageSize, hasNext);
			}
		}

		private IEnumerable<IPagedResult<Capability>> ReadPagedIterator(IQuery<Capability> query, int pageSize)
		{
			var pageNumber = 0;
			var items = PlanApi.CoreHelpers.ProfileProvider.GetCapabilitiesPaged(TranslateToParameterQuery(query), pageSize);
			var enumerator = items.GetEnumerator();
			var hasNext = enumerator.MoveNext();

			while (hasNext)
			{
				var page = enumerator.Current;
				hasNext = enumerator.MoveNext();
				yield return new PagedResult<Capability>(page.Select(x => new Capability(x)), pageNumber++, pageSize, hasNext);
			}
		}

		private IQuery<Net.Profiles.Parameter> TranslateToParameterQuery(IQuery<Capability> query)
		{
			var paramFilter = filterTranslator.TranslateFilter(query.Filter);
			var paramOrderBy = filterTranslator.TranslateFullOrderBy(query.Order);

			return query
				.WithFilter(paramFilter)
				.WithOrder(paramOrderBy)
				.WithLimit(query.Limit);
		}
	}
}
