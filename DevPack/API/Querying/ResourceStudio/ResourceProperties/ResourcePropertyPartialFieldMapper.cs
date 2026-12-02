namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System.Collections.Generic;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;

	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using PropertyInfo = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.PropertyInfo;

	/// <summary>
	/// Maps the <see cref="ResourcePropertyExposers"/> that can be selected in a partial read to the DOM fields they are read
	/// from, and converts those values the same way <see cref="ResourceProperty"/> does when it parses a full DOM instance.
	/// All resource property data is stored in the single property info section, so every field holds one value.
	/// </summary>
		internal sealed class ResourcePropertyPartialFieldMapper : DomPartialFieldMapper<ResourceProperty, DomPartialReadContext>
	{
		private static readonly Dictionary<string, PartialField> FieldsByName = new Dictionary<string, PartialField>
		{
			[ResourcePropertyExposers.Id.fieldName] = PartialField.Scalar(x => x.Id),
			[ResourcePropertyExposers.Name.fieldName] = PartialField.ForString(PropertyInfo.PropertyName),
		};

		private ResourcePropertyPartialFieldMapper()
			: base("resource property")
		{
		}

		public static ResourcePropertyPartialFieldMapper Instance { get; } = new ResourcePropertyPartialFieldMapper();

		protected override IReadOnlyDictionary<string, PartialField> Fields => FieldsByName;

		protected override DomPartialReadContext CreateContext(DomPartialObject domPartialObject)
		{
			return new DomPartialReadContext(domPartialObject);
		}
	}
}
