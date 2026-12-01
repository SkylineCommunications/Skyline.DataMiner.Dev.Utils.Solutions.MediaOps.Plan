namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;

	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using PropertyValue = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcProperties.SlcPropertiesIds.Sections.PropertyValue;
	using PropertyValueInfo = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcProperties.SlcPropertiesIds.Sections.PropertyValueInfo;

	/// <summary>
	/// Maps the <see cref="PropertySettingCollectionExposers"/> that can be selected in a partial read to the DOM fields
	/// they are read from, and converts those values the same way <see cref="PropertySettingCollection"/> does when it
	/// parses a full DOM instance. Fields of the settings, which are stored in a section per setting, return a list of
	/// values. The type of a setting is defined by its property, so those fields read the properties once per batch.
	/// </summary>
	internal sealed class PropertySettingCollectionPartialFieldMapper : DomPartialFieldMapper<PropertySettingCollection, PropertySettingCollectionPartialReadContext>
	{
		private static readonly Dictionary<string, PartialField> FieldsByName = new Dictionary<string, PartialField>
		{
			[PropertySettingCollectionExposers.Id.fieldName] = PartialField.Scalar(x => x.Id),
			[PropertySettingCollectionExposers.LinkedObjectId.fieldName] = PartialField.ForString(PropertyValueInfo.LinkedObjectID),
			[PropertySettingCollectionExposers.Scope.fieldName] = PartialField.ForString(PropertyValueInfo.Scope),
			[PropertySettingCollectionExposers.SubId.fieldName] = PartialField.ForString(PropertyValueInfo.SubID),

			[PropertySettingCollectionExposers.CustomPropertySettings.Name.fieldName] = PartialField.Collection(x => x.GetCustomNames(), PropertyValue.PropertyID, PropertyValue.PropertyName)
				.WithCanCombineSections(x => x.CanCombineCustomNames()),
			[PropertySettingCollectionExposers.CustomPropertySettings.Value.fieldName] = PartialField.Collection(x => x.GetCustomValues(), PropertyValue.PropertyID, PropertyValue.Value)
				.WithCanCombineSections(x => x.CanCombineValues()),
			[PropertySettingCollectionExposers.PropertySettings.PropertyId.fieldName] = PartialField.Collection(x => x.GetPropertyIds(), PropertyValue.PropertyID)
				.WithLoad(LoadProperties),
			[PropertySettingCollectionExposers.StringPropertySettings.Value.fieldName] = ForPropertyValues(x => x.GetStringValues()),
			[PropertySettingCollectionExposers.BooleanPropertySettings.Value.fieldName] = ForPropertyValues(x => x.GetBooleanValues()),
			[PropertySettingCollectionExposers.DiscretePropertySettings.Value.fieldName] = ForPropertyValues(x => x.GetDiscreteValues()),
		};

		private PropertySettingCollectionPartialFieldMapper()
			: base("property setting collection")
		{
		}

		public static PropertySettingCollectionPartialFieldMapper Instance { get; } = new PropertySettingCollectionPartialFieldMapper();

		protected override IReadOnlyDictionary<string, PartialField> Fields => FieldsByName;

		protected override PropertySettingCollectionPartialReadContext CreateContext(DomPartialObject domPartialObject)
		{
			return new PropertySettingCollectionPartialReadContext(domPartialObject);
		}

		protected override IReadOnlyCollection<PropertySettingCollectionPartialReadContext> LoadFullInstances(MediaOpsPlanApi planApi, IReadOnlyList<PropertySettingCollectionPartialReadContext> contexts)
		{
			var instancesById = planApi.DomHelpers.SlcPropertiesHelper.GetPropertyValues(contexts.Select(x => x.Id).ToList())
				.GroupBy(x => x.ID.Id)
				.ToDictionary(x => x.Key, x => x.First());

			var loaded = new List<PropertySettingCollectionPartialReadContext>(contexts.Count);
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

		private static void LoadProperties(Func<MediaOpsPlanApi> getApi, IReadOnlyList<PropertySettingCollectionPartialReadContext> contexts)
		{
			PropertySettingCollectionPartialReadContext.LoadProperties(getApi(), contexts);
		}

		/// <summary>
		/// Creates a field holding the values of the settings of one property type, of which the values are in the same list
		/// as those of the custom settings.
		/// </summary>
		private static PartialField ForPropertyValues<TField>(Func<PropertySettingCollectionPartialReadContext, IEnumerable<TField>> read)
		{
			return PartialField.Collection(read, PropertyValue.PropertyID, PropertyValue.Value)
				.WithLoad(LoadProperties)
				.WithCanCombineSections(x => x.CanCombineValues());
		}
	}
}
