namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Sections;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Extensions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio;

	using Capabilities = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourceCapabilities;
	using Capacities = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourceCapacities;
	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using Properties = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourceProperties;
	using ResourceInfo = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourceInfo;
	using ResourceInternalProperties = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourceInternalProperties;
	using ResourceType = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Enums.Type;

	/// <summary>
	/// Maps the <see cref="ResourceExposers"/>, <see cref="ElementResourceExposers"/>, <see cref="ServiceResourceExposers"/>
	/// and <see cref="VirtualFunctionResourceExposers"/> that can be selected in a partial read to the data they are read
	/// from, and converts that data the same way <see cref="Resource"/> and its subclasses do when they parse a full DOM
	/// instance. Fields of sections that occur multiple times return a list of values.
	/// </summary>
	/// <remarks>
	/// The type of the resource is always read: a full read skips resources without a (known) type, so a partial read
	/// skips them as well, and the type specific fields return the same default value as their exposer for other types.
	/// </remarks>
	internal sealed class ResourcePartialFieldMapper : DomPartialFieldMapper<Resource, ResourcePartialReadContext>
	{
		private const int NotOfType = -1;

		private readonly Dictionary<string, PartialField> fieldsByName;

		/// <param name="readRangeCapacityIds">Returns which of the given capacities are range capacities. When <see langword="null"/>, they are read through the API.</param>
		internal ResourcePartialFieldMapper(Func<IReadOnlyCollection<Guid>, IEnumerable<Guid>> readRangeCapacityIds = null)
			: base("resource")
		{
			fieldsByName = CreateFields(readRangeCapacityIds);
		}

		public static ResourcePartialFieldMapper Instance { get; } = new ResourcePartialFieldMapper();

		protected override IReadOnlyDictionary<string, PartialField> Fields => fieldsByName;

		// The type is always needed: it determines whether a full read returns the resource.
		protected override IEnumerable<FieldDescriptorID> AlwaysSelectedDescriptors => new[] { ResourceInfo.Type };

		protected override ResourcePartialReadContext CreateContext(DomPartialObject domPartialObject)
		{
			return new ResourcePartialReadContext(domPartialObject);
		}

		protected override bool IsReturned(ResourcePartialReadContext context)
		{
			return context.DomType.HasValue;
		}

		protected override IReadOnlyCollection<ResourcePartialReadContext> LoadFullInstances(MediaOpsPlanApi planApi, IReadOnlyList<ResourcePartialReadContext> contexts)
		{
			var instancesById = planApi.DomHelpers.SlcResourceStudioHelper.GetResources(contexts.Select(x => x.Id).ToList())
				.ToDictionary(x => x.ID.Id);

			var loaded = new List<ResourcePartialReadContext>(contexts.Count);
			foreach (var context in contexts)
			{
				if (instancesById.TryGetValue(context.Id, out var instance))
				{
					context.FullInstance = instance;
					loaded.Add(context);
				}
			}

			return loaded;
		}

		private static Dictionary<string, PartialField> CreateFields(Func<IReadOnlyCollection<Guid>, IEnumerable<Guid>> readRangeCapacityIds)
		{
			Action<Func<MediaOpsPlanApi>, IReadOnlyList<ResourcePartialReadContext>> loadCapacityTypes = (getApi, contexts) => ResourcePartialReadContext.LoadCapacityTypes(
				readRangeCapacityIds ?? (capacityIds => getApi().Capacities.Read(capacityIds).OfType<RangeCapacity>().Select(x => x.Id)),
				contexts);

			return new Dictionary<string, PartialField>
			{
				[ResourceExposers.Id.fieldName] = PartialField.Scalar(x => x.Id),
				[ResourceExposers.Name.fieldName] = PartialField.Scalar(x => ReadString(x.PartialObject, ResourceInfo.Name), ResourceInfo.Name),
				[ResourceExposers.IsFavorite.fieldName] = PartialField.Scalar(x => x.PartialObject.TryGetValue<bool>(ResourceInfo.Favorite, out var value) && value, ResourceInfo.Favorite),
				[ResourceExposers.Concurrency.fieldName] = PartialField.Scalar(x => x.PartialObject.TryGetValue<long>(ResourceInfo.Concurrency, out var value) ? (int)value : 1, ResourceInfo.Concurrency),
				[ResourceExposers.State.fieldName] = PartialField.Scalar(x => ReadState(x.PartialObject)).WithSelectsStatus(),
				[ResourceExposers.ResourcePoolIds.fieldName] = PartialField.Collection(x => x.GetResourcePoolIds(), ResourceInternalProperties.Pool_Ids),
				[ResourceExposers.Type.fieldName] = PartialField.Scalar(x => ResourcePartialReadContext.ToApiType(x.DomType.Value)),

				[ResourceExposers.Capabilities.CapabilityId.fieldName] = PartialField.Collection(x => x.GetCapabilityIds(), Capabilities.ProfileParameterID, Capabilities.StringValue)
					.WithCanCombineSections(x => x.CanCombineCapabilities()),
				[ResourceExposers.Capabilities.Discretes.fieldName] = PartialField.Collection(x => x.GetCapabilityDiscretes(), Capabilities.StringValue),
				[ResourceExposers.Capacities.CapacityId.fieldName] = PartialField.Collection(x => x.GetCapacityIds(), Capacities.ProfileParameterID, Capacities.DoubleMaxValue, Capacities.DoubleMinValue)
					.WithCanCombineSections(x => x.CanCombineCapacities())
					.WithLoad(loadCapacityTypes),
				[ResourceExposers.Properties.PropertyId.fieldName] = PartialField.Collection(x => x.GetPropertyIds(), Properties.Property, Properties.PropertyValue)
					.WithCanCombineSections(x => x.CanCombineProperties()),
				[ResourceExposers.Properties.Value.fieldName] = PartialField.Collection(x => x.GetPropertyValues(), Properties.PropertyValue),

				[ElementResourceExposers.AgentId.fieldName] = ForType(ResourceType.Element, x => x.GetElementResourceElement().AgentId, NotOfType, ResourceInternalProperties.ResourceMetadata, ResourceInfo.Element),
				[ElementResourceExposers.ElementId.fieldName] = ForType(ResourceType.Element, x => x.GetElementResourceElement().ElementId, NotOfType, ResourceInternalProperties.ResourceMetadata, ResourceInfo.Element),
				[ServiceResourceExposers.AgentId.fieldName] = ForType(ResourceType.Service, x => x.GetServiceResourceService().AgentId, NotOfType, ResourceInternalProperties.ResourceMetadata),
				[ServiceResourceExposers.ServiceId.fieldName] = ForType(ResourceType.Service, x => x.GetServiceResourceService().ServiceId, NotOfType, ResourceInternalProperties.ResourceMetadata),
				[VirtualFunctionResourceExposers.AgentId.fieldName] = ForType(ResourceType.VirtualFunction, x => x.GetVirtualFunctionResourceElement().AgentId, NotOfType, ResourceInternalProperties.ResourceMetadata),
				[VirtualFunctionResourceExposers.ElementId.fieldName] = ForType(ResourceType.VirtualFunction, x => x.GetVirtualFunctionResourceElement().ElementId, NotOfType, ResourceInternalProperties.ResourceMetadata),
				[VirtualFunctionResourceExposers.FunctionId.fieldName] = ForType(ResourceType.VirtualFunction, x => x.GetVirtualFunctionId(), Guid.Empty, ResourceInternalProperties.ResourceMetadata),
				[VirtualFunctionResourceExposers.FunctionTableIndex.fieldName] = ForType(ResourceType.VirtualFunction, x => x.GetVirtualFunctionTableIndex(), null, ResourceInternalProperties.ResourceMetadata),
			};
		}

		private static PartialField ForType<TField>(ResourceType type, Func<ResourcePartialReadContext, TField> read, TField defaultValue, params FieldDescriptorID[] descriptors)
		{
			return PartialField.Scalar(x => x.DomType == type ? read(x) : defaultValue, descriptors);
		}

		private static ResourceState ReadState(DomPartialObject partialObject)
		{
			if (!partialObject.TryGetValue(DomInstanceExposers.StatusId, out var statusId) || String.IsNullOrEmpty(statusId))
			{
				return default;
			}

			return EnumExtensions.MapEnum<SlcResource_StudioIds.Behaviors.Resource_Behavior.StatusesEnum, ResourceState>(SlcResource_StudioIds.Behaviors.Resource_Behavior.Statuses.ToEnum(statusId));
		}
	}
}
