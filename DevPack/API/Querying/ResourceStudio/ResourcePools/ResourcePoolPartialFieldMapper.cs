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

	using Capabilities = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourcePoolCapabilities;
	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using Links = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourcePoolLinks;
	using ResourcePoolInfo = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourcePoolInfo;
	using ResourcePoolOther = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourcePoolOther;

	/// <summary>
	/// Maps the <see cref="ResourcePoolExposers"/> that can be selected in a partial read to the DOM fields they are read
	/// from, and converts those values the same way <see cref="ResourcePool"/> does when it parses a full DOM instance.
	/// Fields of the pool links and the capabilities, sections that occur multiple times, return a list of values. When
	/// these values can't be matched to their section from the partial instance, they are read from the full instance.
	/// </summary>
	internal sealed class ResourcePoolPartialFieldMapper : DomPartialFieldMapper<ResourcePool, ResourcePoolPartialReadContext>
	{
		private static readonly Dictionary<string, PartialField> FieldsByName = new Dictionary<string, PartialField>
		{
			[ResourcePoolExposers.Id.fieldName] = PartialField.Scalar(x => x.Id),
			[ResourcePoolExposers.Name.fieldName] = PartialField.ForString(ResourcePoolInfo.Name),
			[ResourcePoolExposers.State.fieldName] = PartialField.Scalar(x => ReadState(x.PartialObject)).WithSelectsStatus(),
			[ResourcePoolExposers.IconImage.fieldName] = PartialField.ForString(ResourcePoolOther.IconImage),
			[ResourcePoolExposers.HasIconImage.fieldName] = HasValue(ResourcePoolOther.IconImage),
			[ResourcePoolExposers.Url.fieldName] = PartialField.ForString(ResourcePoolOther.URL),
			[ResourcePoolExposers.HasUrl.fieldName] = HasValue(ResourcePoolOther.URL),
			[ResourcePoolExposers.CategoryId.fieldName] = PartialField.ForString(ResourcePoolInfo.Category),
			[ResourcePoolExposers.HasCategory.fieldName] = HasValue(ResourcePoolInfo.Category),

			[ResourcePoolExposers.LinkedResourcePools.LinkedResourcePoolId.fieldName] = PartialField.Collection(x => x.GetLinkedResourcePoolIds(), Links.LinkedResourcePool),
			[ResourcePoolExposers.LinkedResourcePools.SelectionType.fieldName] = PartialField.Collection(x => x.GetLinkSelectionTypes(), Links.LinkedResourcePool, Links.ResourceSelectionType)
				.WithCanCombineSections(x => x.CanCombineLinkSelectionTypes()),
			[ResourcePoolExposers.Capabilities.CapabilityId.fieldName] = PartialField.Collection(x => x.GetCapabilityIds())
				.WithCanCombineSections(_ => false),
			[ResourcePoolExposers.Capabilities.Discretes.fieldName] = PartialField.Collection(x => x.GetCapabilityDiscretes(), Capabilities.StringValue),
		};

		private ResourcePoolPartialFieldMapper()
			: base("resource pool")
		{
		}

		public static ResourcePoolPartialFieldMapper Instance { get; } = new ResourcePoolPartialFieldMapper();

		protected override IReadOnlyDictionary<string, PartialField> Fields => FieldsByName;

		protected override ResourcePoolPartialReadContext CreateContext(DomPartialObject domPartialObject)
		{
			return new ResourcePoolPartialReadContext(domPartialObject);
		}

		protected override IReadOnlyCollection<ResourcePoolPartialReadContext> LoadFullInstances(MediaOpsPlanApi planApi, IReadOnlyList<ResourcePoolPartialReadContext> contexts)
		{
			var instancesById = planApi.DomHelpers.SlcResourceStudioHelper.GetResourcePools(contexts.Select(x => x.Id).ToList())
				.ToDictionary(x => x.ID.Id);

			var loaded = new List<ResourcePoolPartialReadContext>(contexts.Count);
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

		private static PartialField HasValue(FieldDescriptorID descriptor)
		{
			return PartialField.Single(x => ReadString(x, descriptor) != null, descriptor);
		}

		private static ResourcePoolState ReadState(DomPartialObject partialObject)
		{
			if (!partialObject.TryGetValue(DomInstanceExposers.StatusId, out var statusId) || String.IsNullOrEmpty(statusId))
			{
				return default;
			}

			return EnumExtensions.MapEnum<SlcResource_StudioIds.Behaviors.Resourcepool_Behavior.StatusesEnum, ResourcePoolState>(SlcResource_StudioIds.Behaviors.Resourcepool_Behavior.Statuses.ToEnum(statusId));
		}
	}
}
