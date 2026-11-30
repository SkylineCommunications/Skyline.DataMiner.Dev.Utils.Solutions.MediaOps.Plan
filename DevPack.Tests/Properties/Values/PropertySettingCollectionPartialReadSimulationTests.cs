namespace RT_MediaOps.Plan.Properties.Values
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using RT_MediaOps.Plan.Simulation;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Apps.ManagerStore.Select;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.SDM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	using SLDataGateway.API.Querying;

	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using PropertyValue = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcProperties.SlcPropertiesIds.Sections.PropertyValue;

	/// <summary>
	/// Verifies that partial property setting collection reads return the same values as a full read for data that wasn't
	/// written through the API, and that the properties of a large batch are read without exceeding the clause limit.
	/// </summary>
	[TestClass]
	public sealed class PropertySettingCollectionPartialReadSimulationTests
	{
		private const string Scope = "global";

		[TestMethod]
		public void ReadPartial_UnnamedCustomSettingFollowedByPropertySettingWithoutValue_ReturnsSameValuesAsFullRead()
		{
			var dms = MediaOpsPlanSimulation.Create();
			var api = dms.CreateConnection().GetMediaOpsPlanApi();
			var planApi = (MediaOpsPlanApi)api;

			var stringProperty = (StringProperty)api.Properties.Create(new StringProperty(new PropertyData { Scope = Scope }) { Name = $"{Guid.NewGuid()}_String", SectionName = "General" });

			var collection = new PropertySettingCollection(new PropertySettingCollectionData { LinkedObjectId = $"obj-{Guid.NewGuid()}", Scope = Scope, SubId = String.Empty });
			collection.Add(new CustomPropertySetting("Custom") { Value = "custom value" });
			collection.Add(new StringPropertySetting(stringProperty));
			collection = api.PropertySettingCollections.Create(collection);

			// Written externally: a custom setting without a name is valid for the DOM definition.
			var instance = planApi.DomHelpers.SlcPropertiesHelper.GetPropertyValues(new[] { collection.Id }).Single();
			instance.PropertyValue.Single(x => !x.PropertyID.HasValue).PropertyName = null;
			planApi.DomHelpers.SlcPropertiesHelper.DomHelper.DomInstances.Update(instance.ToInstance());

			var fullCollection = api.PropertySettingCollections.Read(collection.Id);
			var partialCollection = api.PropertySettingCollections.ReadPartial(
				new PartialQuery<PropertySettingCollection>(PropertySettingCollectionExposers.Id.Equal(collection.Id).ToQuery())
					.Include(PropertySettingCollectionExposers.Id)
					.Include(PropertySettingCollectionExposers.CustomPropertySettings.Value)
					.Include(PropertySettingCollectionExposers.StringPropertySettings.Value))
				.Single();

			CollectionAssert.AreEqual(new[] { "custom value" }, fullCollection.CustomSettings.Select(x => x.Value).ToList());
			Assert.AreEqual(1, fullCollection.StringSettings.Count);
			Assert.IsNull(fullCollection.StringSettings.Single().Value);

			CollectionAssert.AreEqual(fullCollection.CustomSettings.Select(x => x.Value).Where(x => x != null).ToList(), partialCollection.GetValues(PropertySettingCollectionExposers.CustomPropertySettings.Value).ToList());
			CollectionAssert.AreEqual(fullCollection.StringSettings.Select(x => x.Value).Where(x => x != null).ToList(), partialCollection.GetValues(PropertySettingCollectionExposers.StringPropertySettings.Value).ToList());
		}

		[TestMethod]
		public void CreatePartialObjects_ManyPropertyIds_SplitsThePropertyReadsBelowTheClauseLimit()
		{
			var dms = MediaOpsPlanSimulation.Create();
			var api = dms.CreateConnection().GetMediaOpsPlanApi();
			var counter = new CountingConnection(dms.CreateConnection());
			var readApi = (MediaOpsPlanApi)counter.GetMediaOpsPlanApi();

			var stringProperty = (StringProperty)api.Properties.Create(new StringProperty(new PropertyData { Scope = Scope }) { Name = $"{Guid.NewGuid()}_String", SectionName = "General" });

			// 100 collections with 20 distinct properties each, of which only the first one exists.
			var domPartialObjects = Enumerable.Range(0, 100)
				.Select(i => CreateDomPartialObject(
					Guid.NewGuid(),
					new[] { stringProperty.Id }.Concat(Enumerable.Range(0, 19).Select(_ => Guid.NewGuid())).ToList()))
				.ToList();

			counter.Reset();
			var partialCollections = PropertySettingCollectionPartialFieldMapper.Instance.CreatePartialObjects(
				readApi,
				domPartialObjects,
				new FieldExposer[] { PropertySettingCollectionExposers.Id, PropertySettingCollectionExposers.PropertySettings.PropertyId });

			Assert.IsTrue(counter.PropertyReads > 1, "The properties were not read in multiple filters.");
			Assert.IsTrue(counter.MaxPropertyReadClauses <= 1000, $"A property read has {counter.MaxPropertyReadClauses} clauses.");
			Assert.AreEqual(100, partialCollections.Count);
			Assert.IsTrue(partialCollections.All(x => x.GetValues(PropertySettingCollectionExposers.PropertySettings.PropertyId).SequenceEqual(new[] { stringProperty.Id })));
		}

		// The DOM stores a selected field value as a list under the name of its field exposer, to support multiple sections.
		private static DomPartialObject CreateDomPartialObject(Guid id, List<Guid> propertyIds)
		{
			return new DomPartialObject(
				new DomInstanceId(id),
				new Dictionary<string, IPartialObjectValue>
				{
					[$"FieldValues.{PropertyValue.PropertyID.Id}"] = new PartialObjectValue<List<Guid>> { Value = propertyIds },
				});
		}
	}
}
