namespace RT_MediaOps.Plan.RST.ResourcePools
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using RT_MediaOps.Plan.Simulation;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Apps.ManagerStore.Select;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.Sections;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	using Capabilities = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourcePoolCapabilities;
	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using Links = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Sections.ResourcePoolLinks;
	using Resourceselectiontype = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Enums.Resourceselectiontype;

	/// <summary>
	/// Verifies that partial resource pool reads return the same values as a full read when the values of the pool links
	/// or capabilities can't be matched to their section from the partial DOM instance, and that the full resource pool
	/// DOM instances are then read once per batch.
	/// </summary>
	[TestClass]
	public sealed class ResourcePoolPartialReadSimulationTests
	{
		private static readonly FieldExposer[] MultiSectionFields =
		{
			ResourcePoolExposers.LinkedResourcePools.LinkedResourcePoolId,
			ResourcePoolExposers.LinkedResourcePools.SelectionType,
			ResourcePoolExposers.Capabilities.CapabilityId,
			ResourcePoolExposers.Capabilities.Discretes,
		};

		[TestMethod]
		public void CreatePartialResourcePools_SparseSections_MatchFullReadAndReadTheFullInstancesInOneBatch()
		{
			var setup = new Setup();
			var capabilityA = Guid.NewGuid();
			var capabilityB = Guid.NewGuid();

			// As many selection types as linked pools, but the type belongs to the link without a pool. The capabilities have
			// an ID only, discretes only and nothing at all, so there are as many IDs as discrete values but three capabilities.
			var sparsePool = setup.CreatePool(
				new[]
				{
					new ResourcePoolLinksSection { LinkedResourcePool = setup.LinkedPoolX.Id },
					new ResourcePoolLinksSection { ResourceSelectionType = Resourceselectiontype.Automatic },
				},
				new[]
				{
					new ResourcePoolCapabilitiesSection { ProfileParameterID = capabilityA.ToString() },
					new ResourcePoolCapabilitiesSection { StringValue = "A;B" },
					new ResourcePoolCapabilitiesSection(),
				});

			// Fewer selection types than linked pools, and a capability with discretes only before one with an ID.
			var mismatchedPool = setup.CreatePool(
				new[]
				{
					new ResourcePoolLinksSection { LinkedResourcePool = setup.LinkedPoolY.Id, ResourceSelectionType = Resourceselectiontype.Automatic },
					new ResourcePoolLinksSection { LinkedResourcePool = setup.LinkedPoolX.Id },
				},
				new[]
				{
					new ResourcePoolCapabilitiesSection { StringValue = "C" },
					new ResourcePoolCapabilitiesSection { ProfileParameterID = capabilityB.ToString(), StringValue = "D" },
				});

			var pools = new[] { sparsePool, mismatchedPool };
			var domPartialObjects = pools.Select(x => setup.ReadDomPartialObject(x.Id)).ToList();

			setup.Counter.Reset();
			var partialPools = ResourcePoolPartialFieldMapper.Instance.CreatePartialObjects(setup.ReadApi, domPartialObjects, MultiSectionFields);

			Assert.AreEqual(1, setup.Counter.ResourcePoolReads, "The full resource pool DOM instances were not read in a single batch.");

			for (int i = 0; i < pools.Length; i++)
			{
				var fullPool = setup.Api.ResourcePools.Read(pools[i].Id);
				var partialPool = partialPools[i];

				CollectionAssert.AreEqual(fullPool.LinkedResourcePools.Select(x => x.LinkedResourcePoolId).ToList(), partialPool.GetValues(ResourcePoolExposers.LinkedResourcePools.LinkedResourcePoolId).ToList());
				CollectionAssert.AreEqual(fullPool.LinkedResourcePools.Select(x => x.SelectionType).ToList(), partialPool.GetValues(ResourcePoolExposers.LinkedResourcePools.SelectionType).ToList());
				CollectionAssert.AreEqual(fullPool.Capabilities.Select(x => x.Id).ToList(), partialPool.GetValues(ResourcePoolExposers.Capabilities.CapabilityId).ToList());
				CollectionAssert.AreEqual(fullPool.Capabilities.SelectMany(x => x.Discretes).ToList(), partialPool.GetValues(ResourcePoolExposers.Capabilities.Discretes).ToList());
			}

			// The defaults of a full read: a link without a selection type is Manual, a capability without an ID has an empty ID.
			CollectionAssert.AreEqual(new[] { setup.LinkedPoolX.Id }, partialPools[0].GetValues(ResourcePoolExposers.LinkedResourcePools.LinkedResourcePoolId).ToList());
			CollectionAssert.AreEqual(new[] { ResourceSelectionType.Manual }, partialPools[0].GetValues(ResourcePoolExposers.LinkedResourcePools.SelectionType).ToList());
			CollectionAssert.AreEqual(new[] { capabilityA, Guid.Empty, Guid.Empty }, partialPools[0].GetValues(ResourcePoolExposers.Capabilities.CapabilityId).ToList());
			CollectionAssert.AreEqual(new[] { "A", "B" }, partialPools[0].GetValues(ResourcePoolExposers.Capabilities.Discretes).ToList());

			CollectionAssert.AreEqual(new[] { ResourceSelectionType.Automatic, ResourceSelectionType.Manual }, partialPools[1].GetValues(ResourcePoolExposers.LinkedResourcePools.SelectionType).ToList());
			CollectionAssert.AreEqual(new[] { Guid.Empty, capabilityB }, partialPools[1].GetValues(ResourcePoolExposers.Capabilities.CapabilityId).ToList());
		}

		[TestMethod]
		public void CreatePartialResourcePools_SectionsThatDontNeedMatching_DontReadTheFullInstances()
		{
			var setup = new Setup();

			// No link has a selection type, so every linked pool is Manual.
			var pool = setup.CreatePool(
				new[]
				{
					new ResourcePoolLinksSection { LinkedResourcePool = setup.LinkedPoolX.Id },
					new ResourcePoolLinksSection { LinkedResourcePool = setup.LinkedPoolY.Id },
				},
				new[] { new ResourcePoolCapabilitiesSection { StringValue = "A;B" } });

			setup.Counter.Reset();
			var partialPool = ResourcePoolPartialFieldMapper.Instance.CreatePartialObjects(
				setup.ReadApi,
				new[] { setup.ReadDomPartialObject(pool.Id) },
				new FieldExposer[] { ResourcePoolExposers.LinkedResourcePools.SelectionType, ResourcePoolExposers.Capabilities.Discretes }).Single();

			Assert.AreEqual(0, setup.Counter.ResourcePoolReads, "The full resource pool DOM instance was read although it wasn't needed.");

			var fullPool = setup.Api.ResourcePools.Read(pool.Id);
			CollectionAssert.AreEqual(fullPool.LinkedResourcePools.Select(x => x.SelectionType).ToList(), partialPool.GetValues(ResourcePoolExposers.LinkedResourcePools.SelectionType).ToList());
			CollectionAssert.AreEqual(fullPool.Capabilities.SelectMany(x => x.Discretes).ToList(), partialPool.GetValues(ResourcePoolExposers.Capabilities.Discretes).ToList());
		}

		private sealed class Setup
		{
			internal Setup()
			{
				var dms = MediaOpsPlanSimulation.Create();
				Api = dms.CreateConnection().GetMediaOpsPlanApi();

				Counter = new CountingConnection(dms.CreateConnection());
				ReadApi = (MediaOpsPlanApi)Counter.GetMediaOpsPlanApi();

				LinkedPoolX = Api.ResourcePools.Create(new ResourcePool { Name = $"{Prefix}_X" });
				LinkedPoolY = Api.ResourcePools.Create(new ResourcePool { Name = $"{Prefix}_Y" });
			}

			internal Guid Prefix { get; } = Guid.NewGuid();

			internal IMediaOpsPlanApi Api { get; }

			internal MediaOpsPlanApi ReadApi { get; }

			internal CountingConnection Counter { get; }

			internal ResourcePool LinkedPoolX { get; }

			internal ResourcePool LinkedPoolY { get; }

			private Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResourceStudioHelper Helper => ((MediaOpsPlanApi)Api).DomHelpers.SlcResourceStudioHelper;

			/// <summary>
			/// Creates a pool and stores the specified sections directly in its DOM instance, as the API always fills in every field.
			/// </summary>
			internal ResourcePool CreatePool(IEnumerable<ResourcePoolLinksSection> links, IEnumerable<ResourcePoolCapabilitiesSection> capabilities)
			{
				var pool = Api.ResourcePools.Create(new ResourcePool { Name = $"{Prefix}_Pool_{Guid.NewGuid()}" });

				var instance = Helper.GetResourcePools(new[] { pool.Id }).Single();
				foreach (var link in links)
				{
					instance.ResourcePoolLinks.Add(link);
				}

				foreach (var capability in capabilities)
				{
					instance.ResourcePoolCapabilities.Add(capability);
				}

				Helper.DomHelper.DomInstances.Update(instance.ToInstance());
				return pool;
			}

			/// <summary>
			/// Creates the partial DOM instance DOM returns for the multi-section fields: one flat list of values per field, over all sections.
			/// </summary>
			internal DomPartialObject ReadDomPartialObject(Guid id)
			{
				var instance = Helper.DomHelper.DomInstances.Read(DomInstanceExposers.Id.Equal(id)).Single();

				var values = new[]
				{
					Flatten<Guid>(instance, Links.LinkedResourcePool),
					Flatten<int>(instance, Links.ResourceSelectionType),
					Flatten<string>(instance, Capabilities.ProfileParameterID),
					Flatten<string>(instance, Capabilities.StringValue),
				};

				return new DomPartialObject(instance.ID, values.Where(x => x.Value != null).ToDictionary(x => x.Key, x => x.Value));
			}

			private static (string Key, IPartialObjectValue? Value) Flatten<T>(DomInstance instance, FieldDescriptorID descriptor)
			{
				var values = instance.Sections
					.Select(x => x.GetValue<T>(descriptor))
					.Where(x => x != null)
					.Select(x => x.Value)
					.ToList();

				// DOM doesn't return a field that isn't filled in on any section.
				return ($"FieldValues.{descriptor.Id}", values.Count == 0 ? null : new PartialObjectValue<List<T>> { Value = values });
			}
		}
	}
}
