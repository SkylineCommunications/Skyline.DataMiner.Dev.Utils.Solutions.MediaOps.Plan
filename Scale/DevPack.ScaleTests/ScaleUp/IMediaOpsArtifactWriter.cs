namespace DevPack.ScaleTests.ScaleUp
{
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Lets the workload describe Plan objects without managing their persistence or state transitions.
	/// </summary>
	internal interface IMediaOpsArtifactWriter
	{
		void Write(IReadOnlyCollection<Capability> capabilities);

		void Write(IReadOnlyCollection<Capacity> capacities);

		void Write(IReadOnlyCollection<ResourcePool> pools);

		void Write(IReadOnlyCollection<Resource> resources);

		void Write(IReadOnlyCollection<Workflow> workflows);

		void Write(IReadOnlyCollection<Job> jobs);
	}
}
