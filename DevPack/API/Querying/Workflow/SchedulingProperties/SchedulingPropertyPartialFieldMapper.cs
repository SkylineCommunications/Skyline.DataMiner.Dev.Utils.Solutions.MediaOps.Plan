namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System.Collections.Generic;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Sections;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;

	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using Layout = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcProperties.SlcPropertiesIds.Sections.Layout;
	using PropertyInfo = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcProperties.SlcPropertiesIds.Sections.PropertyInfo;
	using Propertytype = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcProperties.SlcPropertiesIds.Enums.Propertytype;

	/// <summary>
	/// Maps the <see cref="PropertyExposers"/> that can be selected in a partial read of the scheduling properties to the
	/// DOM fields they are read from, and converts those values the same way <see cref="Property"/> does when it parses a
	/// full DOM instance. All fields are stored in single sections of the property DOM instance, so every field holds one value.
	/// Like a full read, property DOM instances without a property type are skipped and an unknown property type throws.
	/// </summary>
		internal sealed class SchedulingPropertyPartialFieldMapper : DomPartialFieldMapper<Property, DomPartialReadContext>
	{
		private static readonly Dictionary<string, PartialField> FieldsByName = new Dictionary<string, PartialField>
		{
			[PropertyExposers.Id.fieldName] = PartialField.Scalar(x => x.Id),
			[PropertyExposers.Name.fieldName] = PartialField.ForString(PropertyInfo.Name),
			[PropertyExposers.Scope.fieldName] = PartialField.ForString(PropertyInfo.Scope),
			[PropertyExposers.SectionName.fieldName] = PartialField.ForString(Layout.SectionName),
			[PropertyExposers.Order.fieldName] = PartialField.Single(x => x.TryGetValue<long>(Layout.Order, out var value) ? (int)value : 0, Layout.Order),
		};

		private SchedulingPropertyPartialFieldMapper()
			: base("property")
		{
		}

		public static SchedulingPropertyPartialFieldMapper Instance { get; } = new SchedulingPropertyPartialFieldMapper();

		protected override IReadOnlyDictionary<string, PartialField> Fields => FieldsByName;

		protected override IEnumerable<FieldDescriptorID> AlwaysSelectedDescriptors => new[] { PropertyInfo.PropertyType };

		protected override DomPartialReadContext CreateContext(DomPartialObject domPartialObject)
		{
			return new DomPartialReadContext(domPartialObject);
		}

		protected override bool IsReturned(DomPartialReadContext context)
		{
			return HasPropertyType(context.PartialObject);
		}

		private static bool HasPropertyType(DomPartialObject domPartialObject)
		{
			if (!domPartialObject.TryGetValue<string>(PropertyInfo.PropertyType, out var value) || value == null)
			{
				return false;
			}

			// Same conversion as the full read, which throws for an unknown property type.
			Propertytype.ToEnum(value);
			return true;
		}
	}
}
