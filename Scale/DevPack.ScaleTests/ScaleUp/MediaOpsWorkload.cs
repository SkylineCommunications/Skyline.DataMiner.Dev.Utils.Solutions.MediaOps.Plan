namespace DevPack.ScaleTests.ScaleUp
{
	using DevPack.ScaleTests.Configuration;

	using Skyline.DataMiner.Net.Helper;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Retains resources across loads and rebuilds workflows and confirmed jobs at each load's node counts.
	/// </summary>
	internal sealed class MediaOpsWorkload
	{
		private const string CapabilityValue = "Available";
		private const int CapacityValue = 10;
		private const int BatchSize = 100;

		private readonly IMediaOpsPlanApi api;
		private readonly IArtifactWriter writer;
		private readonly Action<string> log;
		private readonly Random random = new Random(42);
		private readonly Random exampleRandom = new Random();
		private readonly DateTime day;
		private readonly DateTime bookingStart;
		private readonly int bookingWindowMinutes;
		private readonly string prefix;
		private readonly List<Guid> capabilityIds = [];
		private readonly List<Guid> capacityIds = [];
		private readonly List<Guid> poolIds = [];
		private readonly List<Resource> resources = [];

		internal MediaOpsWorkload(IMediaOpsPlanApi api, IArtifactWriter writer, DateTime startedUtc, int parallelRuns, Action<string> log)
		{
			this.api = api;
			this.writer = writer;
			this.log = log;

			day = startedUtc.Date.AddDays(2);
			bookingStart = day.AddHours(18);
			bookingWindowMinutes = parallelRuns * ScaleLevel.SlotMinutes;
			prefix = $"SCALETEST({startedUtc:yyyyMMdd-HHmmss})";
		}

		internal List<BookingSelection> Bookings { get; } = [];

		internal List<Guid> JobIds { get; } = [];

		internal void Grow(ScaleLevel level)
		{
			AddCapabilities(level.Capabilities);
			AddCapacities(level.Capacities);
			AddPools(level.Pools);
			AddResources(level);
			AddWorkflows(level);
			AddJobs(level);
		}

		internal Dictionary<string, ApiNamedObject> ReadExamples()
		{
			var examples = new Dictionary<string, ApiNamedObject>();
			AddExample("resources", resources, resource => api.Resources.Read(resource.Id));
			AddExample("pools", poolIds, api.ResourcePools.Read);
			AddExample("workflows", Bookings, booking => api.Workflows.Read(booking.WorkflowId));
			AddExample("jobs", JobIds, api.Jobs.Read);
			AddExample("capabilities", capabilityIds, api.Capabilities.Read);
			AddExample("capacities", capacityIds, api.Capacities.Read);
			return examples;

			void AddExample<T>(string type, IReadOnlyList<T> items, Func<T, ApiNamedObject?> read)
			{
				if (items.Count == 0)
				{
					return;
				}

				var example = read(items[exampleRandom.Next(items.Count)])
					?? throw new InvalidOperationException($"Could not read a seeded workload example for {type}.");
				examples.Add(type, example);
			}
		}

		internal void Cleanup(bool removeResources)
		{
			int deleted = 0;
			foreach (var batch in JobIds.Batch(BatchSize))
			{
				var ids = batch.ToArray();
				api.Jobs.Delete(ids, new JobDeleteOptions { ForceDelete = true });
				deleted += ids.Length;
				log($"Jobs deleted: {deleted}/{JobIds.Count}");
			}

			JobIds.Clear();
			api.Workflows.Delete(Bookings.Select(booking => booking.WorkflowId).ToArray());
			Bookings.Clear();
			log("Workflows deleted");

			if (!removeResources)
			{
				return;
			}

			deleted = 0;
			foreach (var batch in resources.Batch(BatchSize))
			{
				var ids = batch.Select(resource => resource.Id).ToArray();
				writer.DeleteResources(ids);
				deleted += ids.Length;
				log($"Resources deleted: {deleted}/{resources.Count}");
			}

			api.ResourcePools.Deprecate(poolIds);
			api.ResourcePools.Delete(poolIds);
			log("Pools deleted");

			api.Capabilities.Delete(capabilityIds);
			log("Capabilities deleted");
			api.Capacities.Delete(capacityIds);
			log("Capacities deleted");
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
			log($"Capabilities: {capabilityIds.Count}/{target}");
		}

		private void AddCapacities(int target)
		{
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
			log($"Capacities: {capacityIds.Count}/{target}");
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
			log($"Pools: {poolIds.Count}/{target}");
		}

		private void AddResources(ScaleLevel level)
		{
			var batch = new List<Resource>();
			var retained = resources.ToLookup(resource => resource.ResourcePoolIds.Single());
			int[] poolSizes = poolIds.Select(id => retained[id].Count()).ToArray();
			int largestWorkflow = level.NodeCounts.Max();

			while (resources.Count < level.Resources)
			{
				int poolIndex;
				if (retained.Count == 0)
				{
					// Keep enough members together for the largest workflow on the initial load.
					poolIndex = resources.Count < largestWorkflow ? 0 : resources.Count % poolIds.Count;
				}
				else
				{
					// Fill the smallest pools first without moving any retained resources.
					poolIndex = Array.IndexOf(poolSizes, poolSizes.Min());
					poolSizes[poolIndex]++;
				}

				var pool = poolIds[poolIndex];
				var capability = capabilityIds[resources.Count % capabilityIds.Count];
				var capacity = capacityIds[resources.Count % capacityIds.Count];

				var resource = new UnmanagedResource { Name = $"{prefix} Resource {resources.Count + 1}", Concurrency = 1 };
				resource.AssignToPool(pool);
				resource.AddCapability(new CapabilitySettings(capability).AddDiscrete(CapabilityValue));
				resource.AddCapacity(new NumberCapacitySetting(capacity) { Value = CapacityValue });

				batch.Add(resource);
				resources.Add(resource);

				if (batch.Count == BatchSize || resources.Count == level.Resources)
				{
					writer.Write(batch);
					batch.Clear();
					log($"Resources: {resources.Count}/{level.Resources}");
				}
			}
		}

		private void AddWorkflows(ScaleLevel level)
		{
			var membersByPool = resources.ToLookup(resource => resource.ResourcePoolIds.Single());
			int largestWorkflow = level.NodeCounts.Max();
			var workflowPools = poolIds.Where(id => membersByPool[id].Count() >= largestWorkflow).ToArray();
			var workflows = new List<Workflow>();
			for (int index = 0; index < level.Workflows; index++)
			{
				var pool = workflowPools[index % workflowPools.Length];
				int nodeCount = level.NodeCounts[index % level.NodeCounts.Length];
				var members = membersByPool[pool].Take(nodeCount).ToArray();
				var workflow = new Workflow { Name = $"{prefix} Workflow {index + 1}" };

				foreach (var member in members)
				{
					AppendNode(workflow.NodeGraph, new WorkflowResourceNode(pool, member));
				}

				var memberIds = members.Select(member => member.Id).ToArray();
				Bookings.Add(new BookingSelection(workflow.Id, pool, memberIds, bookingStart));
				workflows.Add(workflow);
			}

			writer.Write(workflows);
			log($"Workflows completed: {workflows.Count}/{level.Workflows}");
		}

		private void AddJobs(ScaleLevel level)
		{
			// Direct jobs can still overlap measurements because they use other resources in the standard loads.
			var bookingEnd = bookingStart.AddMinutes(bookingWindowMinutes);
			var fromWorkflow = Enumerable.Range(0, level.Jobs)
				.Where(index =>
				{
					var start = JobStart(index, level);
					return start < bookingStart || start >= bookingEnd;
				})
				.OrderBy(_ => random.Next())
				.Take(level.WorkflowJobs)
				.ToHashSet();

			var directResources = GetDirectJobResources(level);
			var batch = new List<Job>();
			for (int index = 0; index < level.Jobs; index++)
			{
				// Cycle through distinct workflows so simultaneous jobs never share their members.
				var booking = Bookings[index % Bookings.Count];
				var job = fromWorkflow.Contains(index)
					? Job.FromWorkflow(api, booking.WorkflowId)
					: CreateDirectJob(directResources, booking.ResourceIds.Length);

				var start = JobStart(index, level);
				var end = start.AddMinutes(ScaleLevel.SlotMinutes);
				job.Name = $"{prefix} Job {index + 1}";
				job.PreRollStart = start;
				job.Start = start;
				job.End = end;
				job.PostRollEnd = end;
				JobIds.Add(job.Id);

				batch.Add(job);
				if (batch.Count == BatchSize || JobIds.Count == level.Jobs)
				{
					writer.Write(batch);
					batch.Clear();
					log($"Jobs confirmed: {JobIds.Count}/{level.Jobs}");
				}
			}

			log($"Jobs created from workflows: {fromWorkflow.Count}/{level.Jobs}");
		}

		private Queue<Resource> GetDirectJobResources(ScaleLevel level)
		{
			if (level.IsCustom)
			{
				return new Queue<Resource>(resources);
			}

			// Interleave pools so overlapping jobs don't consume one pool's resources first.
			var assigned = Bookings.SelectMany(booking => booking.ResourceIds).ToHashSet();
			var available = resources.Where(resource => !assigned.Contains(resource.Id))
				.GroupBy(resource => resource.ResourcePoolIds.Single())
				.SelectMany(pool => pool.Select((resource, index) => new { Resource = resource, Index = index }))
				.OrderBy(member => member.Index)
				.Select(member => member.Resource);

			return new Queue<Resource>(available);
		}

		private DateTime JobStart(int index, ScaleLevel level)
		{
			if (level.IsCustom)
			{
				// Custom jobs can reuse the workflow resources, so keep the entire measurement window free.
				var start = day.AddMinutes(index * ScaleLevel.SlotMinutes);
				return start < bookingStart ? start : start.AddMinutes(bookingWindowMinutes);
			}

			int slots = 24 * 60 / ScaleLevel.SlotMinutes;
			int slot = index * slots / level.Jobs;
			return day.AddMinutes(slot * ScaleLevel.SlotMinutes);
		}

		private static Job CreateDirectJob(Queue<Resource> resources, int nodeCount)
		{
			var job = new Job();
			for (int index = 0; index < nodeCount; index++)
			{
				var resource = resources.Dequeue();
				AppendNode(job.NodeGraph, new JobResourceNode(resource.ResourcePoolIds.Single(), resource));
				resources.Enqueue(resource);
			}

			return job;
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
