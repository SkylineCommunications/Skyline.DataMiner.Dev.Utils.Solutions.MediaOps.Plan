namespace RT_MediaOps.Plan.Scale
{
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Connection;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	/// <summary>
	/// An in-memory DataMiner System with MediaOps Plan, of which the reads are counted.
	/// </summary>
	internal sealed class ScaleSystem
	{
		internal ScaleSystem()
		{
			var dms = MediaOpsPlanSimulation.Create();
			Api = dms.CreateConnection().GetMediaOpsPlanApi();

			Counter = new RoundTripCountingConnection(dms.CreateConnection()) { LatencyPerRoundTrip = ScaleAssert.CloudLatencyPerRoundTrip };
			ReadApi = Counter.GetMediaOpsPlanApi();

			TextConfiguration = (TextConfiguration)Api.Configurations.Create(new TextConfiguration { Name = $"{Prefix}_Text" });
		}

		internal Guid Prefix { get; } = Guid.NewGuid();

		/// <summary>
		/// Gets the API to set up data with; its reads are not counted.
		/// </summary>
		internal IMediaOpsPlanApi Api { get; }

		/// <summary>
		/// Gets the API to measure with; its reads are counted by <see cref="Counter"/>.
		/// </summary>
		internal IMediaOpsPlanApi ReadApi { get; }

		internal RoundTripCountingConnection Counter { get; }

		internal TextConfiguration TextConfiguration { get; }

		/// <summary>
		/// Creates resource pools with configured orchestration settings, like the pools of a real system. The settings
		/// are stored in a configuration DOM instance next to the pool.
		/// </summary>
		/// <param name="count">The number of pools.</param>
		/// <returns>The pools.</returns>
		internal IReadOnlyList<ResourcePool> CreatePools(int count)
		{
			return Enumerable.Range(0, count)
				.Select(i =>
				{
					var pool = new ResourcePool { Name = $"{Prefix}_Pool_{i:D4}" };
					pool.OrchestrationSettings.AddConfiguration(new TextConfigurationSetting(TextConfiguration) { Value = $"Pool {i}" });
					return Api.ResourcePools.Create(pool);
				})
				.ToList();
		}

		/// <summary>
		/// Creates a resource pool that links to the specified pools, which makes it their parent pool.
		/// </summary>
		/// <param name="children">The pools to link to.</param>
		/// <returns>The parent pool.</returns>
		internal ResourcePool CreateParentPool(IEnumerable<ResourcePool> children)
		{
			var parent = new ResourcePool { Name = $"{Prefix}_Parent" };
			parent.OrchestrationSettings.AddConfiguration(new TextConfigurationSetting(TextConfiguration) { Value = "Parent" });
			foreach (var child in children)
			{
				parent.AddLinkedResourcePool(new LinkedResourcePool(child));
			}

			return Api.ResourcePools.Create(parent);
		}
	}
}
