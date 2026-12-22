namespace DevPack.ScaleTests.ScaleUp
{
	using DevPack.ScaleTests.Configuration;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Grows the dataset with Plan objects and keeps the first workflow available for every booking.
	/// </summary>
	internal sealed class MediaOpsWorkload
	{
		private const string CapabilityValue = "Available";
		private const int CapacityValue = 10;

		private readonly IMediaOpsPlanApi api;
		private readonly IMediaOpsArtifactWriter writer;
		private readonly DateTime day;
		private readonly string prefix;
		private readonly List<Guid> capabilityIds = [];
		private readonly List<Guid> capacityIds = [];
		private readonly List<Guid> poolIds = [];
		private readonly List<Resource> resources = [];
		private readonly List<Guid> workflowIds = [];
		private readonly List<Guid> jobIds = [];
		private int nextJobResource;

		internal MediaOpsWorkload(IMediaOpsPlanApi api, IMediaOpsArtifactWriter writer, DateTime startedUtc)
		{
			this.api = api;
			this.writer = writer;
			day = startedUtc.Date.AddDays(2);
			prefix = $"SCALETEST({startedUtc:yyyyMMdd-HHmmss})";
		}

		internal BookingSelection Booking { get; private set; } = null!;

		internal void Grow(ScaleLevel level)
		{
			int previousPools = poolIds.Count;
			AddCapabilities(level.Capabilities);
			AddCapacities(level.Capacities);
			AddPools(level.Pools);
			AddResources(level.Resources, previousPools);
			AddWorkflows(level.Workflows);
			AddJobs(level);
		}

		internal void Cleanup()
		{
			api.Jobs.Delete(jobIds, new JobDeleteOptions { ForceDelete = true });
			api.Workflows.Delete(workflowIds);

			var resourceIds = resources.Select(resource => resource.Id).ToArray();
			api.Resources.Deprecate(resourceIds);
			api.Resources.Delete(resourceIds);

			api.ResourcePools.Deprecate(poolIds);
			api.ResourcePools.Delete(poolIds);

			api.Capabilities.Delete(capabilityIds);
			api.Capacities.Delete(capacityIds);
		}

		private void AddCapabilities(int target)
		{
			var capabilities = new List<Capability>();
			while (capabilityIds.Count < target)
			{
				var capability = new Capability { Name = $"{prefix} Capability {capabilityIds.Count + 1}" };
				capability.AddDiscrete(CapabilityValue);

				capabilities.Add(capability);
				capabilityIds.Add(capability.Id);
			}

			writer.Write(capabilities);
		}

		private void AddCapacities(int target)
		{
			if (capacityIds.Count == target)
			{
				return;
			}

			var capacities = new List<Capacity>();
			while (capacityIds.Count < target)
			{
				var capacity = new NumberCapacity
				{
					Name = $"{prefix} Capacity {capacityIds.Count + 1}",
					RangeMin = 0,
					RangeMax = CapacityValue,
					StepSize = 1,
					Decimals = 0,
				};

				capacities.Add(capacity);
				capacityIds.Add(capacity.Id);
			}

			writer.Write(capacities);
		}

		private void AddPools(int target)
		{
			var pools = new List<ResourcePool>();
			while (poolIds.Count < target)
			{
				var capability = capabilityIds[poolIds.Count % capabilityIds.Count];
				var pool = new ResourcePool { Name = $"{prefix} Pool {poolIds.Count + 1}" };
				pool.AddCapability(new CapabilitySettings(capability).AddDiscrete(CapabilityValue));

				pools.Add(pool);
				poolIds.Add(pool.Id);
			}

			writer.Write(pools);
		}

		private void AddResources(int target, int previousPools)
		{
			var batch = new List<Resource>();
			while (resources.Count < target)
			{
				var pool = poolIds[(previousPools + batch.Count) % poolIds.Count];
				var capability = capabilityIds[resources.Count % capabilityIds.Count];
				var capacity = capacityIds[resources.Count % capacityIds.Count];

				var resource = new UnmanagedResource { Name = $"{prefix} Resource {resources.Count + 1}", Concurrency = 1 };
				resource.AssignToPool(pool);
				resource.AddCapability(new CapabilitySettings(capability).AddDiscrete(CapabilityValue));
				resource.AddCapacity(new NumberCapacitySetting(capacity) { Value = CapacityValue });

				batch.Add(resource);
				resources.Add(resource);
			}

			writer.Write(batch);
		}

		private void AddWorkflows(int target)
		{
			var workflows = new List<Workflow>();
			while (workflowIds.Count < target)
			{
				var workflow = new Workflow { Name = $"{prefix} Workflow {workflowIds.Count + 1}" };
				var members = workflowIds.Count == 0
					? resources.Where(resource => resource.ResourcePoolIds.Contains(poolIds[0])).Take(3).ToArray()
					: resources.Skip(workflowIds.Count * 3).Take(3).ToArray();

				foreach (var member in members)
				{
					AppendNode(workflow.NodeGraph, new WorkflowResourceNode(member.ResourcePoolIds.Single(), member));
				}

				if (workflowIds.Count == 0)
				{
					var memberIds = members.Select(member => member.Id).ToArray();
					Booking = new BookingSelection(workflow.Id, poolIds[0], memberIds, day.AddHours(18));
				}

				workflows.Add(workflow);
				workflowIds.Add(workflow.Id);
			}

			writer.Write(workflows);
		}

		private void AddJobs(ScaleLevel level)
		{
			var jobs = new List<Job>();
			while (jobIds.Count < level.Jobs)
			{
				var start = day.AddMinutes(jobIds.Count * ScaleLevel.SlotMinutes);
				var end = start.AddMinutes(ScaleLevel.SlotMinutes);
				var job = new Job
				{
					Name = $"{prefix} Job {jobIds.Count + 1}",
					PreRollStart = start,
					Start = start,
					End = end,
					PostRollEnd = end,
				};

				int nodes = level.NodesPerNewJob[jobs.Count % level.NodesPerNewJob.Length];
				for (int index = 0; index < nodes; index++)
				{
					var resource = resources[nextJobResource++ % resources.Count];
					AppendNode(job.NodeGraph, new JobResourceNode(resource.ResourcePoolIds.Single(), resource));
				}

				jobs.Add(job);
				jobIds.Add(job.Id);
			}

			writer.Write(jobs);
		}

		private static void AppendNode<TNode>(NodeGraph<TNode> graph, TNode node) where TNode : NodeBase
		{
			var previous = graph.Nodes.LastOrDefault();
			graph.Add(node);

			if (previous != null)
			{
				graph.Connect(previous, node);
			}
		}
	}
}
