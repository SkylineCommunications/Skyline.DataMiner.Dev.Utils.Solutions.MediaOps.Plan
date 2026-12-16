namespace RT_MediaOps.Plan.RST.ResourcePools
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using RT_MediaOps.Plan.Simulation;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	/// <summary>
	/// Verifies that the parent pools and the resources of several resource pools are read in a single query, instead of
	/// once more for every pool.
	/// </summary>
	[TestClass]
	public sealed class PoolMembershipReadSimulationTests
	{
		[TestMethod]
		public void GetParentPoolLinks_SeveralPools_ReadsTheParentPoolsOnce()
		{
			var setup = new Setup();
			var childA = setup.CreatePool("ChildA");
			var childB = setup.CreatePool("ChildB");
			var childWithoutParents = setup.CreatePool("ChildWithoutParents");
			var parent1 = setup.CreatePool("Parent1", childA, childB);
			var parent2 = setup.CreatePool("Parent2", childB);
			var pools = setup.ReadApi.ResourcePools.Read(new[] { childA.Id, childB.Id, childWithoutParents.Id }).ToList();

			setup.Counter.Reset();
			var parentsPerPool = setup.ReadApi.ResourcePools.GetParentPoolLinks(pools);

			Assert.AreEqual(1, setup.Counter.ResourcePoolReads, "The parent pools were read again for every pool.");
			var parentIdsPerPool = parentsPerPool.ToDictionary(x => x.Key.Id, x => x.Value.Select(p => p.Id).OrderBy(id => id).ToList());
			CollectionAssert.AreEqual(new[] { parent1.Id }, parentIdsPerPool[childA.Id]);
			CollectionAssert.AreEqual(new[] { parent1.Id, parent2.Id }.OrderBy(id => id).ToList(), parentIdsPerPool[childB.Id]);
			Assert.AreEqual(0, parentIdsPerPool[childWithoutParents.Id].Count);
		}

		[TestMethod]
		[DataRow(false)]
		[DataRow(true)]
		public void GetResourcesPerPool_SeveralPools_ReadsTheResourcesOnce(bool filterOnState)
		{
			var setup = new Setup();
			var poolA = setup.Api.ResourcePools.Complete(setup.CreatePool("PoolA"));
			var poolB = setup.Api.ResourcePools.Complete(setup.CreatePool("PoolB"));
			var emptyPool = setup.CreatePool("EmptyPool");
			var onlyInA = setup.CreateResource("OnlyInA", poolA);
			var inBoth = setup.CreateResource("InBoth", poolA, poolB);
			var draftInB = setup.CreateResource("DraftInB", complete: false, poolB);
			var pools = setup.ReadApi.ResourcePools.Read(new[] { poolA.Id, poolB.Id, emptyPool.Id }).ToList();

			setup.Counter.Reset();
			var resourcesPerPool = filterOnState
				? setup.ReadApi.Resources.GetResourcesPerPool(pools, ResourceState.Complete)
				: setup.ReadApi.Resources.GetResourcesPerPool(pools);

			Assert.AreEqual(1, setup.Counter.ResourceReads, "The resources were read again for every pool.");
			var resourceIdsPerPool = resourcesPerPool.ToDictionary(x => x.Key.Id, x => x.Value.Select(r => r.Id).OrderBy(id => id).ToList());
			CollectionAssert.AreEqual(new[] { onlyInA.Id, inBoth.Id }.OrderBy(id => id).ToList(), resourceIdsPerPool[poolA.Id]);
			CollectionAssert.AreEqual((filterOnState ? new[] { inBoth.Id } : new[] { inBoth.Id, draftInB.Id }).OrderBy(id => id).ToList(), resourceIdsPerPool[poolB.Id]);
			Assert.AreEqual(0, resourceIdsPerPool[emptyPool.Id].Count);
		}

		[TestMethod]
		public void Delete_TwoPoolsSharingAResource_UnassignsTheResourceFromBoth()
		{
			// The resource is unassigned through the entry of every deleted pool and then saved once, so both pools must
			// hand out the same resource object; separate copies per pool would save only one of the unassignments.
			var setup = new Setup();
			var poolA = setup.CreatePool("PoolA");
			var poolB = setup.CreatePool("PoolB");
			var keptPool = setup.CreatePool("KeptPool");
			var shared = setup.CreateResource("Shared", complete: false, poolA, poolB, keptPool);

			setup.Api.ResourcePools.Delete(new[] { poolA, poolB });

			CollectionAssert.AreEquivalent(new[] { keptPool.Id }, setup.Api.Resources.Read(shared.Id).ResourcePoolIds.ToList(), "The resource still refers to a deleted pool.");
		}

		private sealed class Setup
		{
			internal Setup()
			{
				var dms = MediaOpsPlanSimulation.Create();
				Api = dms.CreateConnection().GetMediaOpsPlanApi();

				Counter = new CountingConnection(dms.CreateConnection());
				ReadApi = Counter.GetMediaOpsPlanApi();
			}

			internal Guid Prefix { get; } = Guid.NewGuid();

			internal IMediaOpsPlanApi Api { get; }

			internal IMediaOpsPlanApi ReadApi { get; }

			internal CountingConnection Counter { get; }

			internal ResourcePool CreatePool(string name, params ResourcePool[] linkedPools)
			{
				var pool = new ResourcePool { Name = $"{Prefix}_{name}" };
				foreach (var linkedPool in linkedPools)
				{
					pool.AddLinkedResourcePool(new LinkedResourcePool(linkedPool));
				}

				return Api.ResourcePools.Create(pool);
			}

			internal Resource CreateResource(string name, params ResourcePool[] pools) => CreateResource(name, complete: true, pools);

			internal Resource CreateResource(string name, bool complete, params ResourcePool[] pools)
			{
				var resource = new UnmanagedResource { Name = $"{Prefix}_{name}" };
				foreach (var pool in pools)
				{
					resource.AssignToPool(pool);
				}

				var created = Api.Resources.Create(resource);
				return complete ? Api.Resources.Complete(created) : created;
			}
		}
	}
}
