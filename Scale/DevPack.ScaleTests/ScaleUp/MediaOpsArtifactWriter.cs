namespace DevPack.ScaleTests.ScaleUp
{
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Creates batches through Plan so its normal lifecycle handles core resources and reservations.
	/// </summary>
	internal sealed class MediaOpsArtifactWriter : IArtifactWriter
	{
		private readonly IMediaOpsPlanApi api;

		internal MediaOpsArtifactWriter(IMediaOpsPlanApi api)
		{
			this.api = api;
		}

		public void Write(IReadOnlyCollection<Capability> capabilities)
		{
			api.Capabilities.Create(capabilities);
		}

		public void Write(IReadOnlyCollection<Capacity> capacities)
		{
			api.Capacities.Create(capacities);
		}

		public void Write(IReadOnlyCollection<ResourcePool> pools)
		{
			var drafts = api.ResourcePools.Create(pools);
			api.ResourcePools.Complete(drafts);
		}

		public void Write(IReadOnlyCollection<Resource> resources)
		{
			// On a clean Agent, the first read creates the built-in Resource Type capability.
			_ = api.Capabilities.SystemCapabilities.ResourceType;

			var drafts = api.Resources.Create(resources);
			api.Resources.Complete(drafts);
		}

		public void Write(IReadOnlyCollection<Workflow> workflows)
		{
			var drafts = api.Workflows.Create(workflows);
			api.Workflows.Complete(drafts);
		}

		public void Write(IReadOnlyCollection<Job> jobs)
		{
			var drafts = api.Jobs.Create(jobs);
			var tentative = api.Jobs.SaveAsTentative(drafts);
			api.Jobs.Confirm(tentative);
		}

		public void DeleteResources(IReadOnlyCollection<Guid> resourceIds)
		{
			api.Resources.Deprecate(resourceIds);
			api.Resources.Delete(resourceIds);
		}
	}
}
