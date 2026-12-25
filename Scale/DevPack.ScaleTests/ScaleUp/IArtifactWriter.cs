namespace DevPack.ScaleTests.ScaleUp
{
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Persists the synthetic dataset and removes its resources after the last load.
	/// </summary>
	internal interface IArtifactWriter
	{
		void Write(IReadOnlyCollection<Capability> capabilities);

		void Write(IReadOnlyCollection<Capacity> capacities);

		void Write(IReadOnlyCollection<ResourcePool> pools);

		void Write(IReadOnlyCollection<Resource> resources);

		void Write(IReadOnlyCollection<Workflow> workflows);

		void Write(IReadOnlyCollection<Job> jobs);

		void DeleteResources(IReadOnlyCollection<Guid> resourceIds);
	}
}
