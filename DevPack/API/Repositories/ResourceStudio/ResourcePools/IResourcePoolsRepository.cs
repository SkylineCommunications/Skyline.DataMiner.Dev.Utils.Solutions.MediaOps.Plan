namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;

	using Skyline.DataMiner.SDM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;

	/// <summary>
	/// Defines methods for managing <see cref="ResourcePool"/> objects, including state transitions.
	/// </summary>
	/// <remarks>
	/// Partial reads (<see cref="IPartialReadableRepository{T}.ReadPartial(IPartialQuery{T})"/>) support every
	/// field of <see cref="ResourcePoolExposers"/> and return the same values as a full read. Fields that hold a value per
	/// linked resource pool or capability (e.g. <see cref="ResourcePoolExposers.LinkedResourcePools.LinkedResourcePoolId"/> or
	/// <see cref="ResourcePoolExposers.Capabilities.CapabilityId"/>) are read with
	/// <see cref="PartialObject{T}.GetValues{TField}(Net.Messages.SLDataGateway.DynamicListExposer{T, TField})"/>;
	/// <see cref="ResourcePoolExposers.Capabilities.Discretes"/> returns the discrete values of all capabilities.
	/// The fields below can't always be matched to their section from the partial data. In the listed cases the full DOM
	/// instance is read instead, so selecting them gains nothing over a full <see cref="IRepository{T}.Read()"/>:
	/// <list type="bullet">
	/// <item><description><see cref="ResourcePoolExposers.Capabilities.CapabilityId"/>: always.</description></item>
	/// <item><description><see cref="ResourcePoolExposers.LinkedResourcePools.SelectionType"/>: whenever a link has a resource pool
	/// and any link has a selection type.</description></item>
	/// </list>
	/// Values are looked up by exposer instance, so read them with the exposers that were included in the query.
	/// The identifier is only returned when <see cref="ResourcePoolExposers.Id"/> is included.
	/// <see cref="IPartialPageableRepository{T}.ReadPartialPaged(IPartialQuery{T})"/> returns the same objects in pages of 200.
	/// </remarks>
	public interface IResourcePoolsRepository : IRepository<ResourcePool>, IPartialPageableRepository<ResourcePool>
	{
		/// <summary>
		/// Moves the specified <see cref="ResourcePool"/> from draft to complete state.
		/// </summary>
		/// <param name="resourcePool">The resource pool to move.</param>
		/// <returns>The completed resource pool.</returns>
		ResourcePool Complete(ResourcePool resourcePool);

		/// <summary>
		/// Moves the specified resource pool from draft to complete state.
		/// </summary>
		/// <param name="resourcePoolId">The unique identifier of the resource pool to move.</param>
		/// <returns>The completed resource pool.</returns>
		ResourcePool Complete(Guid resourcePoolId);

		/// <summary>
		/// Moves the specified resource pools from draft to complete state.
		/// </summary>
		/// <param name="resourcePools">The resource pools to move.</param>
		/// <returns>A read-only collection containing the completed resource pools.</returns>
		IReadOnlyCollection<ResourcePool> Complete(IEnumerable<ResourcePool> resourcePools);

		/// <summary>
		/// Moves the specified resource pools from draft to complete state.
		/// </summary>
		/// <param name="resourcePoolIds">The unique identifiers of the resource pools.</param>
		/// <returns>A read-only collection containing the completed resource pools.</returns>
		IReadOnlyCollection<ResourcePool> Complete(IEnumerable<Guid> resourcePoolIds);

		/// <summary>
		/// Deprecates the specified <see cref="ResourcePool"/>.
		/// </summary>
		/// <param name="resourcePool">The resource pool to deprecate.</param>
		/// <returns>The deprecated resource pool.</returns>
		ResourcePool Deprecate(ResourcePool resourcePool);

		/// <summary>
		/// Deprecates the specified resource pool.
		/// </summary>
		/// <param name="resourcePoolId">The unique identifier of the resource pool to deprecate.</param>
		/// <returns>The deprecated resource pool.</returns>
		ResourcePool Deprecate(Guid resourcePoolId);

		/// <summary>
		/// Deprecates the specified resource pools.
		/// </summary>
		/// <param name="resourcePools">The resource pools to deprecate.</param>
		/// <returns>A read-only collection containing the deprecated resource pools.</returns>
		IReadOnlyCollection<ResourcePool> Deprecate(IEnumerable<ResourcePool> resourcePools);

		/// <summary>
		/// Deprecates resource pools with the specified identifiers.
		/// </summary>
		/// <param name="resourcePoolIds">The unique identifiers of the resource pools to deprecate.</param>
		/// <returns>A read-only collection containing the deprecated resource pools.</returns>
		IReadOnlyCollection<ResourcePool> Deprecate(IEnumerable<Guid> resourcePoolIds);

		/// <summary>
		/// Deprecates the specified <see cref="ResourcePool"/> using the provided <see cref="ResourcePoolDeprecateOptions"/>.
		/// </summary>
		/// <param name="resourcePool">The resource pool to deprecate.</param>
		/// <param name="options">Options specifying how the resource pool and its resources should be deprecated.</param>
		/// <returns>The deprecated resource pool.</returns>
		ResourcePool Deprecate(ResourcePool resourcePool, ResourcePoolDeprecateOptions options);

		/// <summary>
		/// Deprecates the specified resource pool using the provided <see cref="ResourcePoolDeprecateOptions"/>.
		/// </summary>
		/// <param name="resourcePoolId">The unique identifier of the resource pool to deprecate.</param>
		/// <param name="options">Options specifying how the resource pool and its resources should be deprecated.</param>
		/// <returns>The deprecated resource pool.</returns>
		ResourcePool Deprecate(Guid resourcePoolId, ResourcePoolDeprecateOptions options);

		/// <summary>
		/// Deprecates the specified resource pools using the provided <see cref="ResourcePoolDeprecateOptions"/>.
		/// </summary>
		/// <param name="resourcePools">The resource pools to deprecate.</param>
		/// <param name="options">Options specifying how the resource pools and its resources should be deprecated.</param>
		/// <returns>A read-only collection containing the deprecated resource pools.</returns>
		IReadOnlyCollection<ResourcePool> Deprecate(IEnumerable<ResourcePool> resourcePools, ResourcePoolDeprecateOptions options);

		/// <summary>
		/// Deprecates resource pools with the specified identifiers using the provided <see cref="ResourcePoolDeprecateOptions"/>.
		/// </summary>
		/// <param name="resourcePoolIds">The unique identifiers of the resource pools to deprecate.</param>
		/// <param name="options">Options specifying how the resource pools and its resources should be deprecated.</param>
		/// <returns>A read-only collection containing the deprecated resource pools.</returns>
		IReadOnlyCollection<ResourcePool> Deprecate(IEnumerable<Guid> resourcePoolIds, ResourcePoolDeprecateOptions options);

		/// <summary>
		/// Deletes the specified <see cref="ResourcePool"/> using the provided <see cref="ResourcePoolDeleteOptions"/>.
		/// </summary>
		/// <param name="resourcePool">The resource pool to delete.</param>
		/// <param name="options">Options specifying how the resource pool and its resources should be deleted.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="resourcePool"/> is <c>null</c>.</exception>
		/// <exception cref="MediaOpsException">Thrown when the deletion operation fails for the specified resource pool.</exception>
		void Delete(ResourcePool resourcePool, ResourcePoolDeleteOptions options);

		/// <summary>
		/// Deletes the specified resource pool from the repository using the provided <see cref="ResourcePoolDeleteOptions"/>.
		/// </summary>
		/// <param name="resourcePoolId">The unique identifier of the resource pool to delete.</param>
		/// <param name="options">Options specifying how the resource pool and its resources should be deleted.</param>
		/// <exception cref="MediaOpsException">Thrown when the deletion operation fails for the specified resource pool.</exception>
		void Delete(Guid resourcePoolId, ResourcePoolDeleteOptions options);

		/// <summary>
		/// Deletes the specified resource pools from the repository using the provided <see cref="ResourcePoolDeleteOptions"/>.
		/// </summary>
		/// <param name="resourcePools">The resource pools to delete.</param>
		/// <param name="options">Options specifying how the resource pools and its resources should be deleted.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="resourcePools"/> is <c>null</c>.</exception>
		/// <exception cref="MediaOpsBulkException{Guid}">Thrown when the bulk deletion operation fails for one or more resource pools.</exception>
		void Delete(IEnumerable<ResourcePool> resourcePools, ResourcePoolDeleteOptions options);

		/// <summary>
		/// Deletes resource pools with the specified identifiers from the repository using the provided <see cref="ResourcePoolDeleteOptions"/>.
		/// </summary>
		/// <param name="resourcePoolIds">The unique identifiers of the resource pools to delete.</param>
		/// <param name="options">Options specifying how the resource pools and its resources should be deleted.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="resourcePoolIds"/> is <c>null</c>.</exception>
		/// <exception cref="MediaOpsBulkException{Guid}">Thrown when the bulk deletion operation fails for one or more resource pools.</exception>
		void Delete(IEnumerable<Guid> resourcePoolIds, ResourcePoolDeleteOptions options);

		/// <summary>
		/// Retrieves a collection of resource pools associated with the specified resource.
		/// </summary>
		/// <param name="resource">The resource for which to retrieve the associated resource pools. Cannot be <see langword="null"/>.</param>
		/// <returns>An enumerable collection of <see cref="ResourcePool"/> objects associated with the specified resource. If no
		/// resource pools are associated, returns an empty collection.</returns>
		IEnumerable<ResourcePool> GetResourcePools(Resource resource);

		/// <summary>
		/// Retrieves a mapping of resources to their associated resource pools.
		/// </summary>
		/// <remarks>The method does not guarantee the order of resources or resource pools in the
		/// returned dictionary.</remarks>
		/// <param name="resources">A collection of resources for which to retrieve the associated resource pools.</param>
		/// <returns>A read-only dictionary where each key is a resource from the input collection,  and the value is an
		/// enumerable of resource pools associated with that resource. If a resource has no associated pools, it will
		/// not appear in the dictionary.</returns>
		IReadOnlyDictionary<Resource, IReadOnlyCollection<ResourcePool>> GetPoolsPerResource(IEnumerable<Resource> resources);

		/// <summary>
		/// Retrieves a mapping of resource pools to their respective parent resource pools.
		/// </summary>
		/// <remarks>The method does not modify the input collection or the resource pools themselves. The
		/// caller should ensure that the input collection is not null or empty to avoid unexpected results.</remarks>
		/// <param name="resourcePools">A collection of resource pools for which to retrieve parent-child relationships.</param>
		/// <returns>A read-only dictionary where each key is a resource pool from the input collection, and the value is an
		/// enumerable of its parent resource pools. If a resource pool has no parents, its value will be an empty
		/// enumerable.</returns>
		IReadOnlyDictionary<ResourcePool, IReadOnlyCollection<ResourcePool>> GetParentPoolLinks(IEnumerable<ResourcePool> resourcePools);

		/// <summary>
		/// Assigns the specified resources to the given resource pool.
		/// </summary>
		/// <param name="resourcePool">The resource pool to which the resources will be assigned.</param>
		/// <param name="resources">The collection of resources to assign to the pool.</param>
		void AssignResourcesToPool(ResourcePool resourcePool, ICollection<Resource> resources);

		/// <summary>
		/// Assigns the specified resources to the given resource pool.
		/// </summary>
		/// <param name="resourcePoolId">The unique identifier of the resource pool to which the resources will be assigned.</param>
		/// <param name="resources">The collection of resources to assign to the pool.</param>
		void AssignResourcesToPool(Guid resourcePoolId, ICollection<Resource> resources);

		/// <summary>
		/// Removes the specified resources from the given resource pool.
		/// </summary>
		/// <param name="resourcePool">The resource pool from which the resources will be unassigned.</param>
		/// <param name="resources">The collection of resources to remove from the pool.</param>
		void UnassignResourcesFromPool(ResourcePool resourcePool, ICollection<Resource> resources);

		/// <summary>
		/// Removes the specified resources from the given resource pool.
		/// </summary>
		/// <param name="resourcePoolId">The unique identifier of the resource pool from which the resources will be unassigned.</param>
		/// <param name="resources">The collection of resources to remove from the pool.</param>
		void UnassignResourcesFromPool(Guid resourcePoolId, ICollection<Resource> resources);

		/// <summary>
		/// Imports the specified SRM resource pool with its resources in Resource Studio.
		/// </summary>
		/// <param name="resourcePool">The resource pool to import. Cannot be null.</param>
		void Import(Skyline.DataMiner.Net.Messages.ResourcePool resourcePool);

		/// <summary>
		/// Compares every completed resource pool and every completed resource with its SRM counterpart.
		/// </summary>
		/// <returns>The items that are out of sync. Nothing is changed in SRM.</returns>
		SynchronizationReport GetOutOfSyncItems();

		/// <summary>
		/// Compares the specified resource pools and the completed resources they contain with their SRM counterpart.
		/// </summary>
		/// <param name="resourcePools">The resource pools to inspect. Resource pools that are not completed are ignored.</param>
		/// <returns>The items that are out of sync. Nothing is changed in SRM.</returns>
		/// <exception cref="ArgumentNullException"><paramref name="resourcePools"/> is <see langword="null"/>.</exception>
		SynchronizationReport GetOutOfSyncItems(IEnumerable<ResourcePool> resourcePools);

		/// <summary>
		/// Applies the DOM configuration of the specified items to SRM.
		/// </summary>
		/// <param name="items">The items to synchronize, as returned by <see cref="GetOutOfSyncItems()"/>.</param>
		/// <returns>The outcome per item. Items that can no longer be synchronized are reported as a failure.</returns>
		/// <remarks>The items are compared again before anything is applied, so only the differences that still exist are pushed to SRM.</remarks>
		/// <exception cref="ArgumentNullException"><paramref name="items"/> is <see langword="null"/>.</exception>
		SynchronizationResult Synchronize(IEnumerable<SynchronizationItem> items);
	}
}
