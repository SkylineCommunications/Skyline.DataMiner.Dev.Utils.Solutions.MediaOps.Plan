namespace RT_MediaOps.Plan.RST.Resources
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using RT_MediaOps.Plan.Querying;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Apps.ManagerStore.Select;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.Sections;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio;

	using Capabilities = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourceCapabilities;
	using Capacities = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourceCapacities;
	using Properties = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourceProperties;
	using ResourceInfo = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourceInfo;
	using ResourceInternalProperties = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourceInternalProperties;
	using ResourceType = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Enums.Type;

	[TestClass]
	public sealed class ResourcePartialFieldMapperTests
	{
		[TestMethod]
		public void CreateSelectedFields_AlwaysSelectsTheTypeAndEachDomFieldOnce()
		{
			var selectedFields = ResourcePartialFieldMapper.Instance.CreateSelectedFields(new FieldExposer[] { ResourceExposers.Name, ResourceExposers.Type, ElementResourceExposers.AgentId, ElementResourceExposers.ElementId });

			CollectionAssert.AreEquivalent(
				new[] { FieldName(ResourceInfo.Type), FieldName(ResourceInfo.Name), FieldName(ResourceInternalProperties.ResourceMetadata), FieldName(ResourceInfo.Element) },
				selectedFields.Fields.Select(x => x.FieldName).ToList());
		}

		[TestMethod]
		public void CreateSelectedFields_State_SelectsStatus()
		{
			CollectionAssert.AreEquivalent(
				new[] { FieldName(ResourceInfo.Type), "StatusId" },
				ResourcePartialFieldMapper.Instance.CreateSelectedFields(new[] { ResourceExposers.State }).Fields.Select(x => x.FieldName).ToList());
		}

		[TestMethod]
		public void CreateSelectedFields_MultiSectionFields_SelectTheFieldsTheyAreCombinedWith()
		{
			var selectedFields = ResourcePartialFieldMapper.Instance.CreateSelectedFields(new FieldExposer[] { ResourceExposers.Capabilities.CapabilityId, ResourceExposers.Capacities.CapacityId, ResourceExposers.Properties.PropertyId });

			CollectionAssert.AreEquivalent(
				new[]
				{
					FieldName(ResourceInfo.Type),
					FieldName(Capabilities.ProfileParameterID),
					FieldName(Capabilities.StringValue),
					FieldName(Capacities.ProfileParameterID),
					FieldName(Capacities.DoubleMaxValue),
					FieldName(Capacities.DoubleMinValue),
					FieldName(Properties.Property),
					FieldName(Properties.PropertyValue),
				},
				selectedFields.Fields.Select(x => x.FieldName).ToList());
		}

		[TestMethod]
		public void CreateSelectedFields_SupportsEveryPublicExposer()
		{
			PartialFieldMapperAssert.SupportsEveryPublicExposer(ResourcePartialFieldMapper.Instance, typeof(ResourceExposers), typeof(ElementResourceExposers), typeof(ServiceResourceExposers), typeof(VirtualFunctionResourceExposers));
		}

		[TestMethod]
		public void CreateSelectedFields_UnsupportedField_ThrowsNotSupportedException()
		{
			var unknownField = new Exposer<Resource, string>(x => x.Name, "Unknown");

			Assert.ThrowsException<NotSupportedException>(() => ResourcePartialFieldMapper.Instance.CreateSelectedFields(new[] { unknownField }));
			Assert.ThrowsException<NotSupportedException>(() => ResourcePartialFieldMapper.Instance.CreateSelectedFields(new[] { JobExposers.Name }));
		}

		[TestMethod]
		public void CreateSelectedFields_WrongExposerType_ThrowsNotSupportedException()
		{
			var nameWithWrongType = new Exposer<Resource, int>(x => x.Name.Length, ResourceExposers.Name.fieldName);

			Assert.ThrowsException<NotSupportedException>(() => ResourcePartialFieldMapper.Instance.CreateSelectedFields(new[] { nameWithWrongType }));
		}

		[TestMethod]
		public void CreatePartialResource_ConvertsValuesLikeAFullRead()
		{
			var id = Guid.NewGuid();
			var poolId = Guid.NewGuid();
			var otherPoolId = Guid.NewGuid();

			var domPartialObject = CreateDomPartialObject(
				id,
				ResourceType.Unmanaged,
				Field<string>(ResourceInfo.Name, "Resource"),
				Field<bool>(ResourceInfo.Favorite, true),
				Field<long>(ResourceInfo.Concurrency, 5),
				Field<string>(ResourceInternalProperties.Pool_Ids, $"{poolId};{otherPoolId};{poolId}"),
				("StatusId", new PartialObjectValue<string> { Value = SlcResource_StudioIds.Behaviors.Resource_Behavior.Statuses.Complete }));

			var partialResource = CreatePartialResource(domPartialObject, ResourceExposers.Id, ResourceExposers.Name, ResourceExposers.IsFavorite, ResourceExposers.Concurrency, ResourceExposers.State, ResourceExposers.ResourcePoolIds, ResourceExposers.Type);

			Assert.AreEqual(id, partialResource.GetValue(ResourceExposers.Id));
			Assert.AreEqual("Resource", partialResource.GetValue(ResourceExposers.Name));
			Assert.IsTrue(partialResource.GetValue(ResourceExposers.IsFavorite));
			Assert.AreEqual(5, partialResource.GetValue(ResourceExposers.Concurrency));
			Assert.AreEqual(ResourceState.Complete, partialResource.GetValue(ResourceExposers.State));
			CollectionAssert.AreEqual(new[] { poolId, otherPoolId }, partialResource.GetValues(ResourceExposers.ResourcePoolIds).ToList(), "Pool IDs are unique, like a full read.");
			Assert.AreEqual(typeof(UnmanagedResource), partialResource.GetValue(ResourceExposers.Type));
		}

		[TestMethod]
		public void CreatePartialResource_MissingValues_UseTheDefaultsOfAFullRead()
		{
			var partialResource = CreatePartialResource(
				CreateDomPartialObject(Guid.NewGuid(), ResourceType.Unmanaged),
				ResourceExposers.Name,
				ResourceExposers.IsFavorite,
				ResourceExposers.Concurrency,
				ResourceExposers.ResourcePoolIds,
				ResourceExposers.Capabilities.CapabilityId,
				ResourceExposers.Capabilities.Discretes,
				ResourceExposers.Capacities.CapacityId,
				ResourceExposers.Properties.PropertyId,
				ResourceExposers.Properties.Value);

			Assert.IsNull(partialResource.GetValue(ResourceExposers.Name));
			Assert.IsFalse(partialResource.GetValue(ResourceExposers.IsFavorite));
			Assert.AreEqual(1, partialResource.GetValue(ResourceExposers.Concurrency));
			Assert.AreEqual(0, partialResource.GetValues(ResourceExposers.ResourcePoolIds).Count());
			Assert.AreEqual(0, partialResource.GetValues(ResourceExposers.Capabilities.CapabilityId).Count());
			Assert.AreEqual(0, partialResource.GetValues(ResourceExposers.Capabilities.Discretes).Count());
			Assert.AreEqual(0, partialResource.GetValues(ResourceExposers.Capacities.CapacityId).Count());
			Assert.AreEqual(0, partialResource.GetValues(ResourceExposers.Properties.PropertyId).Count());
			Assert.AreEqual(0, partialResource.GetValues(ResourceExposers.Properties.Value).Count());
		}

		[TestMethod]
		public void CreatePartialResources_ResourcesWithoutKnownType_AreSkippedLikeAFullRead()
		{
			var resourceId = Guid.NewGuid();

			var partialResources = ResourcePartialFieldMapper.Instance.CreatePartialObjects(
				null,
				new[]
				{
					CreateDomPartialObject(Guid.NewGuid(), null),
					CreateDomPartialObject(Guid.NewGuid(), (ResourceType)99),
					CreateDomPartialObject(resourceId, ResourceType.Service),
				},
				new FieldExposer[] { ResourceExposers.Id, ResourceExposers.Type });

			Assert.AreEqual(resourceId, partialResources.Single().GetValue(ResourceExposers.Id));
			Assert.AreEqual(typeof(ServiceResource), partialResources.Single().GetValue(ResourceExposers.Type));
		}

		[TestMethod]
		public void CreatePartialResource_TypeSpecificFields_AreReadFromTheMetadataOfThatType()
		{
			var functionId = Guid.NewGuid();
			var fields = TypeSpecificFields;

			var element = CreatePartialResource(CreateDomPartialObject(Guid.NewGuid(), ResourceType.Element, Metadata("{\"LinkedElementInfo\":\"100/200\"}")), fields);
			var legacyElement = CreatePartialResource(CreateDomPartialObject(Guid.NewGuid(), ResourceType.Element, Field<string>(ResourceInfo.Element, "101/201")), fields);
			var service = CreatePartialResource(CreateDomPartialObject(Guid.NewGuid(), ResourceType.Service, Metadata("{\"LinkedServiceInfo\":\"100/20\"}")), fields);
			var virtualFunction = CreatePartialResource(
				CreateDomPartialObject(Guid.NewGuid(), ResourceType.VirtualFunction, Metadata($"{{\"LinkedElementInfo\":\"100/200\",\"LinkedFunctionId\":\"{functionId}\",\"LinkedFunctionTableIndex\":\"1\"}}")),
				fields);
			var unmanaged = CreatePartialResource(CreateDomPartialObject(Guid.NewGuid(), ResourceType.Unmanaged, Metadata("{\"LinkedElementInfo\":\"100/200\"}")), fields);

			AssertTypeSpecificFields(element, elementAgent: 100, element: 200);
			AssertTypeSpecificFields(legacyElement, elementAgent: 101, element: 201);
			AssertTypeSpecificFields(service, serviceAgent: 100, service: 20);
			AssertTypeSpecificFields(virtualFunction, functionAgent: 100, functionElement: 200, functionId: functionId, functionTableIndex: "1");
			AssertTypeSpecificFields(unmanaged);
		}

		[TestMethod]
		public void CreatePartialResource_TypeSpecificFieldsWithoutMetadata_UseTheDefaultsOfAFullRead()
		{
			var element = CreatePartialResource(CreateDomPartialObject(Guid.NewGuid(), ResourceType.Element, Metadata("invalid")), TypeSpecificFields);
			var virtualFunction = CreatePartialResource(CreateDomPartialObject(Guid.NewGuid(), ResourceType.VirtualFunction), TypeSpecificFields);

			AssertTypeSpecificFields(element, elementAgent: 0, element: 0);
			AssertTypeSpecificFields(virtualFunction, functionAgent: 0, functionElement: 0, functionId: Guid.Empty, functionTableIndex: null);
		}

		[TestMethod]
		public void CreatePartialResource_NullMetadata_IsHandledLikeMissingMetadata()
		{
			var element = CreatePartialResource(CreateDomPartialObject(Guid.NewGuid(), ResourceType.Element, Metadata("null"), Field<string>(ResourceInfo.Element, "101/201")), TypeSpecificFields);
			var elementWithoutElement = CreatePartialResource(CreateDomPartialObject(Guid.NewGuid(), ResourceType.Element, Metadata("null")), TypeSpecificFields);
			var virtualFunction = CreatePartialResource(CreateDomPartialObject(Guid.NewGuid(), ResourceType.VirtualFunction, Metadata("null")), TypeSpecificFields);

			AssertTypeSpecificFields(element, elementAgent: 101, element: 201);
			AssertTypeSpecificFields(elementWithoutElement, elementAgent: 0, element: 0);
			AssertTypeSpecificFields(virtualFunction, functionAgent: 0, functionElement: 0, functionId: Guid.Empty, functionTableIndex: null);
		}

		[TestMethod]
		public void CreatePartialResource_CapabilitySections_AreParsedLikeAFullRead()
		{
			var location = Guid.NewGuid();
			var resolution = Guid.NewGuid();

			// Without discretes, every capability section has a profile parameter, so the IDs don't need the full instance.
			var ids = CreateDomPartialObject(
				Guid.NewGuid(),
				ResourceType.Unmanaged,
				Fields(Capabilities.ProfileParameterID, location.ToString(), resolution.ToString(), "invalid"));

			// Discretes are unique per section, and a section without discretes stores an empty string.
			var discretes = CreateDomPartialObject(
				Guid.NewGuid(),
				ResourceType.Unmanaged,
				Fields(Capabilities.StringValue, "USA;Belgium;USA", "4K;;USA", String.Empty));

			CollectionAssert.AreEqual(new[] { location, resolution, Guid.Empty }, CreatePartialResource(ids, ResourceExposers.Capabilities.CapabilityId).GetValues(ResourceExposers.Capabilities.CapabilityId).ToList());
			CollectionAssert.AreEqual(new[] { "USA", "Belgium", "4K", "USA" }, CreatePartialResource(discretes, ResourceExposers.Capabilities.Discretes).GetValues(ResourceExposers.Capabilities.Discretes).ToList());
		}

		[TestMethod]
		public void CreatePartialResource_PropertySections_AreParsedLikeAFullRead()
		{
			var channel = Guid.NewGuid();
			var format = Guid.NewGuid();

			// Without values, every property section has a property, so the IDs don't need the full instance.
			var ids = CreateDomPartialObject(
				Guid.NewGuid(),
				ResourceType.Unmanaged,
				Fields(Properties.Property, channel, format));

			// Sections without a value are skipped for the values, like a full read.
			var values = CreateDomPartialObject(
				Guid.NewGuid(),
				ResourceType.Unmanaged,
				Fields(Properties.PropertyValue, "VRT"));

			CollectionAssert.AreEqual(new[] { channel, format }, CreatePartialResource(ids, ResourceExposers.Properties.PropertyId).GetValues(ResourceExposers.Properties.PropertyId).ToList());
			CollectionAssert.AreEqual(new[] { "VRT" }, CreatePartialResource(values, ResourceExposers.Properties.Value).GetValues(ResourceExposers.Properties.Value).ToList());
		}

		[TestMethod]
		public void CreatePartialResource_CapacitySections_ListNumberCapacitiesBeforeRangeCapacities()
		{
			var range = Guid.NewGuid();
			var number = Guid.NewGuid();
			var otherNumber = Guid.NewGuid();
			IReadOnlyCollection<Guid>? requestedIds = null;

			var domPartialObject = CreateDomPartialObject(
				Guid.NewGuid(),
				ResourceType.Unmanaged,
				Fields(Capacities.ProfileParameterID, range.ToString(), number.ToString(), otherNumber.ToString()));

			var mapper = new ResourcePartialFieldMapper(ids =>
			{
				requestedIds = ids;
				return new[] { range };
			});

			var partialResource = mapper.CreatePartialObjects(null, new[] { domPartialObject }, new[] { ResourceExposers.Capacities.CapacityId }).Single();

			CollectionAssert.AreEquivalent(new[] { range, number, otherNumber }, requestedIds!.ToList());
			CollectionAssert.AreEqual(new[] { number, otherNumber, range }, partialResource.GetValues(ResourceExposers.Capacities.CapacityId).ToList());
		}

		[TestMethod]
		public void CreatePartialResource_SectionsThatCantBeCombined_ReadTheFullInstance()
		{
			var cases = new (FieldExposer Field, PartialObject<DomInstance, DomInstanceId> DomPartialObject)[]
			{
				// One of the two capability sections has no profile parameter.
				(ResourceExposers.Capabilities.CapabilityId, CreateDomPartialObject(Guid.NewGuid(), ResourceType.Unmanaged, Fields(Capabilities.ProfileParameterID, Guid.NewGuid().ToString()), Fields(Capabilities.StringValue, "A", "B"))),

				// An ID-only section followed by a section without ID has as many IDs as values.
				(ResourceExposers.Capabilities.CapabilityId, CreateDomPartialObject(Guid.NewGuid(), ResourceType.Unmanaged, Fields(Capabilities.ProfileParameterID, Guid.NewGuid().ToString()), Fields(Capabilities.StringValue, "A"))),
				(ResourceExposers.Capacities.CapacityId, CreateDomPartialObject(Guid.NewGuid(), ResourceType.Unmanaged, Fields(Capacities.ProfileParameterID, Guid.NewGuid().ToString()), Fields(Capacities.DoubleMaxValue, 10d))),
				(ResourceExposers.Capacities.CapacityId, CreateDomPartialObject(Guid.NewGuid(), ResourceType.Unmanaged, Fields(Capacities.ProfileParameterID, Guid.NewGuid().ToString()), Fields(Capacities.DoubleMinValue, 1d))),
				(ResourceExposers.Properties.PropertyId, CreateDomPartialObject(Guid.NewGuid(), ResourceType.Unmanaged, Fields(Properties.Property, Guid.NewGuid()), Fields(Properties.PropertyValue, "VRT"))),

				// The property ID is missing on the section that has a value.
				(ResourceExposers.Properties.PropertyId, CreateDomPartialObject(Guid.NewGuid(), ResourceType.Unmanaged, Fields(Properties.PropertyValue, "VRT"))),
			};

			foreach (var (field, domPartialObject) in cases)
			{
				var exception = Assert.ThrowsException<InvalidOperationException>(() => CreatePartialResource(domPartialObject, field), field.fieldName);
				StringAssert.Contains(exception.Message, "full resource DOM instance");
			}
		}

		private static FieldExposer[] TypeSpecificFields => new FieldExposer[]
		{
			ElementResourceExposers.AgentId,
			ElementResourceExposers.ElementId,
			ServiceResourceExposers.AgentId,
			ServiceResourceExposers.ServiceId,
			VirtualFunctionResourceExposers.AgentId,
			VirtualFunctionResourceExposers.ElementId,
			VirtualFunctionResourceExposers.FunctionId,
			VirtualFunctionResourceExposers.FunctionTableIndex,
		};

		private static void AssertTypeSpecificFields(
			Skyline.DataMiner.SDM.PartialObject<Resource> partialResource,
			int elementAgent = -1,
			int element = -1,
			int serviceAgent = -1,
			int service = -1,
			int functionAgent = -1,
			int functionElement = -1,
			Guid functionId = default,
			string? functionTableIndex = null)
		{
			Assert.AreEqual(elementAgent, partialResource.GetValue(ElementResourceExposers.AgentId));
			Assert.AreEqual(element, partialResource.GetValue(ElementResourceExposers.ElementId));
			Assert.AreEqual(serviceAgent, partialResource.GetValue(ServiceResourceExposers.AgentId));
			Assert.AreEqual(service, partialResource.GetValue(ServiceResourceExposers.ServiceId));
			Assert.AreEqual(functionAgent, partialResource.GetValue(VirtualFunctionResourceExposers.AgentId));
			Assert.AreEqual(functionElement, partialResource.GetValue(VirtualFunctionResourceExposers.ElementId));
			Assert.AreEqual(functionId, partialResource.GetValue(VirtualFunctionResourceExposers.FunctionId));
			Assert.AreEqual(functionTableIndex, partialResource.GetValue(VirtualFunctionResourceExposers.FunctionTableIndex));
		}

		private static Skyline.DataMiner.SDM.PartialObject<Resource> CreatePartialResource(PartialObject<DomInstance, DomInstanceId> domPartialObject, params FieldExposer[] fields)
		{
			return ResourcePartialFieldMapper.Instance.CreatePartialObjects(null, new[] { domPartialObject }, fields).Single();
		}

		private static string FieldName(FieldDescriptorID descriptor)
		{
			return $"FieldValues.{descriptor.Id}";
		}

		private static (string Key, IPartialObjectValue Value) Metadata(string json)
		{
			return Field<string>(ResourceInternalProperties.ResourceMetadata, json);
		}

		// The DOM stores a selected field value as a list under the name of its field exposer, to support multiple sections.
		private static (string Key, IPartialObjectValue Value) Field<T>(FieldDescriptorID descriptor, T value)
		{
			return Fields(descriptor, value);
		}

		private static (string Key, IPartialObjectValue Value) Fields<T>(FieldDescriptorID descriptor, params T[] values)
		{
			return (FieldName(descriptor), new PartialObjectValue<List<T>> { Value = values.ToList() });
		}

		private static PartialObject<DomInstance, DomInstanceId> CreateDomPartialObject(Guid id, ResourceType? type, params (string Key, IPartialObjectValue Value)[] values)
		{
			var allValues = values.ToList();
			if (type.HasValue)
			{
				allValues.Add(Field<int>(ResourceInfo.Type, (int)type.Value));
			}

			return new PartialObject<DomInstance, DomInstanceId>(new DomInstanceId(id), allValues.ToDictionary(x => x.Key, x => x.Value));
		}
	}
}
