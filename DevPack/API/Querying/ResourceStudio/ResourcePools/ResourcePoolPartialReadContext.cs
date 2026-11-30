namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Extensions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio;

	using Capabilities = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourcePoolCapabilities;
	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using Links = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourcePoolLinks;
	using Resourceselectiontype = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Enums.Resourceselectiontype;

	/// <summary>
	/// Holds what is known about one resource pool during a partial read: the selected fields of the resource pool DOM
	/// instance and, when needed, the full instance. Values of sections that occur multiple times (the pool links and
	/// the capabilities) are returned by DOM as one flat list per field, without the section they belong to. Every field
	/// of these sections is optional, so equal list lengths don't prove that the values belong to the same sections, and
	/// sections without any of the selected fields are not returned at all. Values that must be matched per section are
	/// therefore only combined from the partial instance when the result doesn't depend on the section structure;
	/// otherwise the full resource pool DOM instance is used.
	/// </summary>
	internal sealed class ResourcePoolPartialReadContext : DomPartialReadContext
	{
		public ResourcePoolPartialReadContext(DomPartialObject partialObject)
			: base(partialObject)
		{
		}

		/// <summary>
		/// Gets or sets the full resource pool DOM instance, only read when the selected multi-section values can't be combined.
		/// </summary>
		public ResourcepoolInstance FullInstance { get; set; }

		/// <summary>
		/// Gets whether the selection types can be read without knowing which link they belong to: when there are no
		/// links with a resource pool, or when no link has a selection type (so every link is <see cref="ResourceSelectionType.Manual"/>).
		/// </summary>
		public bool CanCombineLinkSelectionTypes()
		{
			return !GetValues<Guid>(Links.LinkedResourcePool).Any(x => x != Guid.Empty)
				|| GetValues<int>(Links.ResourceSelectionType).Count == 0;
		}

		/// <summary>
		/// Gets the linked resource pools, as <see cref="ResourcePoolExposers.LinkedResourcePools.LinkedResourcePoolId"/> returns them:
		/// links without a resource pool are ignored, the same way <see cref="ResourcePool"/> parses them.
		/// </summary>
		public IEnumerable<Guid> GetLinkedResourcePoolIds()
		{
			if (FullInstance != null)
			{
				return FullInstance.ResourcePoolLinks
					.Select(x => x.LinkedResourcePool ?? Guid.Empty)
					.Where(x => x != Guid.Empty)
					.ToList();
			}

			return GetValues<Guid>(Links.LinkedResourcePool).Where(x => x != Guid.Empty).ToList();
		}

		/// <summary>
		/// Gets the selection type of every link, as <see cref="ResourcePoolExposers.LinkedResourcePools.SelectionType"/> returns them:
		/// links without a resource pool are ignored and a missing selection type is <see cref="ResourceSelectionType.Manual"/>.
		/// </summary>
		public IEnumerable<ResourceSelectionType> GetLinkSelectionTypes()
		{
			if (FullInstance != null)
			{
				return FullInstance.ResourcePoolLinks
					.Where(x => (x.LinkedResourcePool ?? Guid.Empty) != Guid.Empty)
					.Select(x => MapSelectionType(x.ResourceSelectionType))
					.ToList();
			}

			// Only reached when no link has a selection type, see CanCombineLinkSelectionTypes.
			return GetValues<Guid>(Links.LinkedResourcePool)
				.Where(x => x != Guid.Empty)
				.Select(_ => MapSelectionType(null))
				.ToList();
		}

		/// <summary>
		/// Gets the profile parameter of every capability, as <see cref="ResourcePoolExposers.Capabilities.CapabilityId"/> returns them.
		/// Always read from the full instance: a capability without (a valid) profile parameter has an empty ID in a full
		/// read, and the partial instance can't tell how many capability sections there are.
		/// </summary>
		public IEnumerable<Guid> GetCapabilityIds()
		{
			return FullInstance?.ResourcePoolCapabilities.Select(x => x.ProfileParameterId).ToList() ?? new List<Guid>();
		}

		/// <summary>
		/// Gets the discrete values of all capabilities, in the order of the capabilities, as
		/// <see cref="ResourcePoolExposers.Capabilities.Discretes"/> returns them.
		/// </summary>
		public IEnumerable<string> GetCapabilityDiscretes()
		{
			// The discretes of every capability are stored as one value, so they don't need to be matched to their section.
			// A capability keeps its discretes in a set, so duplicates within one capability are dropped.
			return GetValues<string>(Capabilities.StringValue)
				.SelectMany(x => new ResourcePoolCapabilitiesSection { StringValue = x }.DiscreteValues.Distinct())
				.ToList();
		}

		private static ResourceSelectionType MapSelectionType(Resourceselectiontype? type)
		{
			return type.HasValue
				? EnumExtensions.MapEnum<Resourceselectiontype, ResourceSelectionType>(type.Value)
				: ResourceSelectionType.Manual;
		}

	}
}
