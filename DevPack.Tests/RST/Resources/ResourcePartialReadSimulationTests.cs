namespace RT_MediaOps.Plan.RST.Resources
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using RT_MediaOps.Plan.Simulation;

	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.SDM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	using SLDataGateway.API.Querying;

	/// <summary>
	/// Verifies that partial resource reads return the same capability, capacity and property IDs as a full read when the
	/// sections of the persisted resources are sparse, so the values of the selected fields can't be matched to their sections.
	/// </summary>
	[TestClass]
	public sealed class ResourcePartialReadSimulationTests
	{
		[TestMethod]
		public void ReadPartial_SparseSections_MatchFullReadAndReadTheFullInstancesInOneBatch()
		{
			var setup = new Setup();
			var capability = Guid.NewGuid();
			var property = Guid.NewGuid();

			// Each ID-only section is followed by a section without an ID, so every list has the same number of values.
			var sparse = setup.CreateResource(instance =>
			{
				instance.ResourceCapabilities.Add(new ResourceCapabilitiesSection { ProfileParameterID = capability.ToString() });
				instance.ResourceCapabilities.Add(new ResourceCapabilitiesSection { StringValue = "USA" });

				instance.ResourceCapacities.Add(new ResourceCapacitiesSection { ProfileParameterID = setup.RangeCapacity.Id.ToString() });
				instance.ResourceCapacities.Add(new ResourceCapacitiesSection { DoubleMaxValue = 10 });
				instance.ResourceCapacities.Add(new ResourceCapacitiesSection { ProfileParameterID = setup.NumberCapacity.Id.ToString() });
				instance.ResourceCapacities.Add(new ResourceCapacitiesSection { DoubleMinValue = 1 });

				instance.ResourceProperties.Add(new ResourcePropertiesSection { Property = property });
				instance.ResourceProperties.Add(new ResourcePropertiesSection { PropertyValue = "VRT" });
			});

			// The values without an ID belong to the sections with an ID, but that can't be told from the selected fields.
			var complete = setup.CreateResource(instance =>
			{
				instance.ResourceCapabilities.Add(new ResourceCapabilitiesSection { ProfileParameterID = capability.ToString(), StringValue = "USA" });
				instance.ResourceCapacities.Add(new ResourceCapacitiesSection { ProfileParameterID = setup.RangeCapacity.Id.ToString(), DoubleMaxValue = 10, DoubleMinValue = 1 });
				instance.ResourceCapacities.Add(new ResourceCapacitiesSection { ProfileParameterID = setup.NumberCapacity.Id.ToString(), DoubleMaxValue = 5 });
				instance.ResourceProperties.Add(new ResourcePropertiesSection { Property = property, PropertyValue = "VRT" });
			});

			var resources = new[] { sparse, complete };

			setup.Counter.Reset();
			_ = setup.ReadPartial(resources, x => x.Include(ResourceExposers.Id).Include(ResourceExposers.Name));
			var partialReadOnly = setup.Counter.ResourceReads;

			setup.Counter.Reset();
			var partialResourcesById = setup.ReadPartial(
				resources,
				x => x.Include(ResourceExposers.Id)
					.Include(ResourceExposers.Capabilities.CapabilityId)
					.Include(ResourceExposers.Capabilities.Discretes)
					.Include(ResourceExposers.Capacities.CapacityId)
					.Include(ResourceExposers.Properties.PropertyId)
					.Include(ResourceExposers.Properties.Value))
				.ToDictionary(x => x.GetValue(ResourceExposers.Id));

			Assert.AreEqual(partialReadOnly + 1, setup.Counter.ResourceReads, "The full resource DOM instances were not read in a single batch.");

			foreach (var id in resources)
			{
				var fullResource = setup.Api.Resources.Read(id);
				var partialResource = partialResourcesById[id];

				CollectionAssert.AreEqual(fullResource.Capabilities.Select(x => x.Id).ToList(), partialResource.GetValues(ResourceExposers.Capabilities.CapabilityId).ToList());
				CollectionAssert.AreEqual(fullResource.Capabilities.SelectMany(x => x.Discretes).ToList(), partialResource.GetValues(ResourceExposers.Capabilities.Discretes).ToList());
				CollectionAssert.AreEqual(fullResource.Capacities.Select(x => x.Id).ToList(), partialResource.GetValues(ResourceExposers.Capacities.CapacityId).ToList());
				CollectionAssert.AreEqual(fullResource.Properties.Select(x => x.Id).ToList(), partialResource.GetValues(ResourceExposers.Properties.PropertyId).ToList());
				CollectionAssert.AreEqual(fullResource.Properties.Select(x => x.Value).Where(x => x != null).ToList(), partialResource.GetValues(ResourceExposers.Properties.Value).ToList());
			}

			// A section without an ID has an empty ID, and number capacities (including those without an ID) come before range capacities.
			CollectionAssert.AreEqual(new[] { capability, Guid.Empty }, partialResourcesById[sparse].GetValues(ResourceExposers.Capabilities.CapabilityId).ToList());
			CollectionAssert.AreEqual(new[] { Guid.Empty, setup.NumberCapacity.Id, Guid.Empty, setup.RangeCapacity.Id }, partialResourcesById[sparse].GetValues(ResourceExposers.Capacities.CapacityId).ToList());
			CollectionAssert.AreEqual(new[] { property, Guid.Empty }, partialResourcesById[sparse].GetValues(ResourceExposers.Properties.PropertyId).ToList());
			CollectionAssert.AreEqual(new[] { setup.NumberCapacity.Id, setup.RangeCapacity.Id }, partialResourcesById[complete].GetValues(ResourceExposers.Capacities.CapacityId).ToList());
		}

		[TestMethod]
		public void ReadPartial_SectionsWithOnlyIds_DontReadTheFullInstances()
		{
			var setup = new Setup();
			var capability = Guid.NewGuid();
			var property = Guid.NewGuid();

			var id = setup.CreateResource(instance =>
			{
				instance.ResourceCapabilities.Add(new ResourceCapabilitiesSection { ProfileParameterID = capability.ToString() });
				instance.ResourceCapacities.Add(new ResourceCapacitiesSection { ProfileParameterID = setup.RangeCapacity.Id.ToString() });
				instance.ResourceCapacities.Add(new ResourceCapacitiesSection { ProfileParameterID = setup.NumberCapacity.Id.ToString() });
				instance.ResourceProperties.Add(new ResourcePropertiesSection { Property = property });
			});

			setup.Counter.Reset();
			_ = setup.ReadPartial(new[] { id }, x => x.Include(ResourceExposers.Id).Include(ResourceExposers.Name));
			var partialReadOnly = setup.Counter.ResourceReads;

			setup.Counter.Reset();
			var partialResource = setup.ReadPartial(
				new[] { id },
				x => x.Include(ResourceExposers.Id)
					.Include(ResourceExposers.Capabilities.CapabilityId)
					.Include(ResourceExposers.Capacities.CapacityId)
					.Include(ResourceExposers.Properties.PropertyId)).Single();

			Assert.AreEqual(partialReadOnly, setup.Counter.ResourceReads, "The full resource DOM instance was read.");
			CollectionAssert.AreEqual(new[] { capability }, partialResource.GetValues(ResourceExposers.Capabilities.CapabilityId).ToList());
			CollectionAssert.AreEqual(new[] { setup.NumberCapacity.Id, setup.RangeCapacity.Id }, partialResource.GetValues(ResourceExposers.Capacities.CapacityId).ToList());
			CollectionAssert.AreEqual(new[] { property }, partialResource.GetValues(ResourceExposers.Properties.PropertyId).ToList());
		}

		private sealed class Setup
		{
			internal Setup()
			{
				var dms = MediaOpsPlanSimulation.Create();
				Api = (MediaOpsPlanApi)dms.CreateConnection().GetMediaOpsPlanApi();

				Counter = new CountingConnection(dms.CreateConnection());
				ReadApi = (MediaOpsPlanApi)Counter.GetMediaOpsPlanApi();

				NumberCapacity = (NumberCapacity)Api.Capacities.Create(new NumberCapacity { Name = $"{Prefix}_NumberCapacity" });
				RangeCapacity = (RangeCapacity)Api.Capacities.Create(new RangeCapacity { Name = $"{Prefix}_RangeCapacity" });
			}

			internal Guid Prefix { get; } = Guid.NewGuid();

			internal MediaOpsPlanApi Api { get; }

			internal MediaOpsPlanApi ReadApi { get; }

			internal CountingConnection Counter { get; }

			internal NumberCapacity NumberCapacity { get; }

			internal RangeCapacity RangeCapacity { get; }

			/// <summary>
			/// Creates a resource and stores the specified sections directly in its DOM instance, the way other applications may store them.
			/// </summary>
			internal Guid CreateResource(Action<ResourceInstance> addSections)
			{
				var resource = Api.Resources.Create(new UnmanagedResource { Name = $"{Prefix}_Resource_{Guid.NewGuid()}" });

				var helper = Api.DomHelpers.SlcResourceStudioHelper;
				var instance = helper.GetResources(new[] { resource.Id }).Single();
				addSections(instance);
				instance.Save(helper.DomHelper);

				return resource.Id;
			}

			internal List<PartialObject<Resource>> ReadPartial(IEnumerable<Guid> ids, Func<IPartialQuery<Resource>, IPartialQuery<Resource>> include)
			{
				FilterElement<Resource> filter = new ORFilterElement<Resource>(ids.Select(x => ResourceExposers.Id.Equal(x)).ToArray());
				return ReadApi.Resources.ReadPartial(include(new PartialQuery<Resource>(filter.ToQuery()))).ToList();
			}
		}
	}
}
