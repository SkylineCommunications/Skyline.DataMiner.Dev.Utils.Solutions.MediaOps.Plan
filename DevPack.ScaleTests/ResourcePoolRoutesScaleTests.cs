namespace RT_MediaOps.Plan.Scale
{
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Connection;

	/// <summary>
	/// Verifies that the resource pool routes of the Planning app make as many round-trips to DataMiner for many pools as
	/// for one. On mediaopsgeotestweu, a DataMiner as a Service system with 100 pools, GET resource-pools took longer than
	/// the 30 s dataminer.services limit, so the Planning app could not add nodes to a job.
	/// </summary>
	[TestClass]
	public sealed class ResourcePoolRoutesScaleTests
	{
		private const int SmallPoolCount = 1;

		// The number of pools on mediaopsgeotestweu; both counts fit in a single page of a paged read.
		private const int LargePoolCount = 100;

		// While the parent pools are read once per pool, the simulation evaluates the link filter of every pool for every
		// pool, which takes about a minute for 100 pools; the extra round-trips per pool show at any number of pools.
		private const int LargeChildPoolCount = 30;

		[TestMethod]
		public void ListResourcePools_RoundTripsDoNotGrowWithThePools()
		{
			var small = MeasureListResourcePools(SmallPoolCount);
			var large = MeasureListResourcePools(LargePoolCount);

			ScaleAssert.RoundTripsDoNotGrow("GET mediaops/plan/v1/resource-pools", small, SmallPoolCount, large, LargePoolCount, "pools");
		}

		[TestMethod]
		public void GetParentPools_RoundTripsDoNotGrowWithThePools()
		{
			var small = MeasureGetParentPools(SmallPoolCount);
			var large = MeasureGetParentPools(LargeChildPoolCount);

			ScaleAssert.RoundTripsDoNotGrow("POST mediaops/plan/v1/resource-pools/parent-pools", small, SmallPoolCount, large, LargeChildPoolCount, "pools");
		}

		private static RoundTripMeasurement MeasureListResourcePools(int poolCount)
		{
			var system = new ScaleSystem();
			system.CreatePools(poolCount);

			return system.Counter.Measure(() => UdapiRoutes.ListResourcePools(system.ReadApi));
		}

		private static RoundTripMeasurement MeasureGetParentPools(int poolCount)
		{
			var system = new ScaleSystem();
			var pools = system.CreatePools(poolCount);
			system.CreateParentPool(pools);

			return system.Counter.Measure(() => UdapiRoutes.GetParentPools(system.ReadApi, pools.Select(pool => pool.Id).ToList()));
		}
	}
}
