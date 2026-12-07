namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcProperties;

	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using PropertyValue = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcProperties.SlcPropertiesIds.Sections.PropertyValue;

	/// <summary>
	/// Holds what is known about one property setting collection during a partial read: the selected fields of the
	/// collection DOM instance and, when needed, the full instance and the properties its settings refer to. Every
	/// setting is stored in its own property value section, which DOM returns as one list per field without the sections
	/// in which the field is empty, so the lists only line up in a few cases. A section without a property ID is a custom
	/// setting, so the names and values belong to custom settings when no section has a property ID, and a name can only
	/// belong to a custom setting when no section has a name. A custom setting doesn't need a name, so a value can't be
	/// matched to its setting as soon as there are both property IDs and values. Otherwise the full collection DOM
	/// instance is used instead.
	/// </summary>
	internal sealed class PropertySettingCollectionPartialReadContext : DomPartialReadContext
	{
		private static readonly IReadOnlyDictionary<Guid, Property> NoProperties = new Dictionary<Guid, Property>();

		public PropertySettingCollectionPartialReadContext(DomPartialObject partialObject)
			: base(partialObject)
		{
		}

		/// <summary>
		/// Gets or sets the full collection DOM instance, only read when the selected multi-section values can't be combined.
		/// </summary>
		public PropertyValuesInstance FullInstance { get; set; }

		/// <summary>
		/// Gets or sets the properties the settings refer to, which define the type of each setting.
		/// </summary>
		public IReadOnlyDictionary<Guid, Property> PropertiesById { get; set; } = NoProperties;

		/// <summary>
		/// Reads the properties the settings of the collections refer to in a single batch.
		/// </summary>
		public static void LoadProperties(MediaOpsPlanApi planApi, IReadOnlyCollection<PropertySettingCollectionPartialReadContext> contexts)
		{
			var propertyIds = contexts.SelectMany(x => x.GetPropertySections().Select(s => s.PropertyId)).Distinct().ToList();
			if (propertyIds.Count == 0)
			{
				return;
			}

			// Read through the helper, which splits the filter so a large batch doesn't exceed the clause limit.
			var propertiesById = Property.InstantiateProperties(planApi.DomHelpers.SlcPropertiesHelper.GetProperties(propertyIds))
				.GroupBy(x => x.Id)
				.ToDictionary(x => x.Key, x => x.First());

			foreach (var context in contexts)
			{
				context.PropertiesById = propertiesById;
			}
		}

		public bool CanCombineCustomNames()
		{
			return GetValues<Guid>(PropertyValue.PropertyID).Count == 0 || GetValues<string>(PropertyValue.PropertyName).Count == 0;
		}

		public bool CanCombineValues()
		{
			return GetValues<Guid>(PropertyValue.PropertyID).Count == 0 || GetValues<string>(PropertyValue.Value).Count == 0;
		}

		/// <summary>
		/// Gets the names of the custom settings, as <see cref="PropertySettingCollectionExposers.CustomPropertySettings.Name"/> returns them.
		/// </summary>
		public IEnumerable<string> GetCustomNames()
		{
			if (FullInstance != null)
			{
				return FullInstance.PropertyValue.Where(x => !x.PropertyID.HasValue).Select(x => x.PropertyName).Where(x => x != null).ToList();
			}

			// Only combined when all sections are custom or none has a name, so every name belongs to a custom setting.
			return GetValues<Guid>(PropertyValue.PropertyID).Count == 0
				? GetValues<string>(PropertyValue.PropertyName).Where(x => x != null).ToList()
				: new List<string>();
		}

		/// <summary>
		/// Gets the values of the custom settings, as <see cref="PropertySettingCollectionExposers.CustomPropertySettings.Value"/> returns them.
		/// </summary>
		public IEnumerable<string> GetCustomValues()
		{
			if (FullInstance != null)
			{
				return FullInstance.PropertyValue.Where(x => !x.PropertyID.HasValue).Select(x => x.Value).Where(x => x != null).ToList();
			}

			// Only combined when all sections are custom or none has a value.
			return GetValues<Guid>(PropertyValue.PropertyID).Count == 0
				? GetValues<string>(PropertyValue.Value).Where(x => x != null).ToList()
				: new List<string>();
		}

		/// <summary>
		/// Gets the properties of the settings, as <see cref="PropertySettingCollectionExposers.PropertySettings.PropertyId"/>
		/// returns them: grouped per type in the order of <see cref="PropertySettingCollection.PropertySettings"/>, and
		/// without the settings of which the property doesn't exist.
		/// </summary>
		public IEnumerable<Guid> GetPropertyIds()
		{
			var sections = GetTypedPropertySections().ToList();

			return sections.Where(x => x.Property is StringProperty)
				.Concat(sections.Where(x => x.Property is BooleanProperty))
				.Concat(sections.Where(x => x.Property is DiscreteProperty))
				.Concat(sections.Where(x => x.Property is FileProperty))
				.Select(x => x.Section.PropertyId)
				.ToList();
		}

		public IEnumerable<string> GetStringValues()
		{
			return GetTypedPropertySections().Where(x => x.Property is StringProperty).Select(x => x.Section.Value).Where(x => x != null).ToList();
		}

		public IEnumerable<bool> GetBooleanValues()
		{
			// Parsed the same way as InnerBooleanPropertySetting, so a missing value is false.
			return GetTypedPropertySections().Where(x => x.Property is BooleanProperty).Select(x => Convert.ToBoolean(x.Section.Value)).ToList();
		}

		public IEnumerable<string> GetDiscreteValues()
		{
			return GetTypedPropertySections().Where(x => x.Property is DiscreteProperty).Select(x => x.Section.Value).Where(x => x != null).ToList();
		}

		private IEnumerable<(PropertySection Section, Property Property)> GetTypedPropertySections()
		{
			foreach (var section in GetPropertySections())
			{
				if (PropertiesById.TryGetValue(section.PropertyId, out var property))
				{
					yield return (section, property);
				}
			}
		}

		/// <summary>
		/// Gets the sections of the settings that refer to a property, in the order they are stored. Without the full
		/// instance, the values are only combined (see <see cref="CanCombineValues"/>) when no section has a value.
		/// </summary>
		private IReadOnlyList<PropertySection> GetPropertySections()
		{
			if (FullInstance != null)
			{
				return FullInstance.PropertyValue
					.Where(x => x.PropertyID.HasValue)
					.Select(x => new PropertySection(x.PropertyID.Value, x.Value))
					.ToList();
			}

			return GetValues<Guid>(PropertyValue.PropertyID).Select(id => new PropertySection(id, null)).ToList();
		}

		private sealed class PropertySection
		{
			public PropertySection(Guid propertyId, string value)
			{
				PropertyId = propertyId;
				Value = value;
			}

			public Guid PropertyId { get; }

			public string Value { get; }
		}
	}
}
