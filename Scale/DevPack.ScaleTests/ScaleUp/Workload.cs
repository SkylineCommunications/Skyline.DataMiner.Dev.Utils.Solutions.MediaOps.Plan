namespace DevPack.ScaleTests.ScaleUp
{
	using DevPack.ScaleTests.Configuration;

	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Net.SRM.Capabilities;
	using Skyline.DataMiner.Net.SRM.Capacities;
	using Skyline.DataMiner.Net.Time;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow;

	using Core = Skyline.DataMiner.Net.Messages;
	using Profiles = Skyline.DataMiner.Net.Profiles;
	using StudioBehaviors = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio.SlcResource_StudioIds.Behaviors;
	using WorkflowBehaviors = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Behaviors;

	/// <summary>
	/// Grows one Plan dataset across levels and keeps the generated IDs for cleanup.
	/// </summary>
	internal sealed class Workload
	{
		private const string CapabilityValue = "Available";
		private const int CapacityValue = 10;

		private readonly MediaOpsPlanApi api;
		private readonly IArtifactWriter writer;
		private readonly DateTime day;
		private readonly string prefix;
		private readonly List<Guid> capabilities = [];
		private readonly List<Guid> capacities = [];
		private readonly List<ResourcepoolInstance> pools = [];
		private readonly List<ResourceInstance> resources = [];
		private readonly List<Guid> workflowIds = [];
		private readonly List<Guid> jobIds = [];
		private int nextJobResource;

		internal Workload(MediaOpsPlanApi api, IArtifactWriter writer, DateTime startedUtc)
		{
			this.api = api;
			this.writer = writer;
			day = startedUtc.Date.AddDays(2);
			prefix = $"SCALETEST({startedUtc:yyyyMMdd-HHmmss})";
		}

		internal BookingSelection Booking { get; private set; } = null!;

		internal void Grow(ScaleLevel level)
		{
			int previousPools = pools.Count;
			AddParameters(level);
			AddPools(level.Pools);
			AddResources(level.Resources, previousPools);
			AddWorkflows(level.Workflows);
			AddJobs(level);
		}

		internal void Cleanup()
		{
			api.Jobs.Delete(jobIds, new JobDeleteOptions { ForceDelete = true });
			api.Workflows.Delete(workflowIds);

			var resourceIds = resources.Select(resource => resource.ID.Id).ToArray();
			api.Resources.Deprecate(resourceIds);
			api.Resources.Delete(resourceIds);

			var poolIds = pools.Select(pool => pool.Id).ToArray();
			api.ResourcePools.Deprecate(poolIds);
			api.ResourcePools.Delete(poolIds);

			api.Capabilities.Delete(capabilities);
			api.Capacities.Delete(capacities);
		}

		private void AddParameters(ScaleLevel level)
		{
			var parameters = new List<Profiles.Parameter>();
			while (capabilities.Count < level.Capabilities)
			{
				var capability = new Profiles.Parameter(Guid.NewGuid())
				{
					Name = $"{prefix} Capability {capabilities.Count + 1}",
					Categories = Profiles.ProfileParameterCategory.Capability,
					Type = Profiles.Parameter.ParameterType.Discrete,
					IsOptional = true,
					Discretes = [CapabilityValue],
					DiscreetDisplayValues = [CapabilityValue],
					InterpreteType = new Profiles.InterpreteType
					{
						Type = Profiles.InterpreteType.TypeEnum.String,
						RawType = Profiles.InterpreteType.RawTypeEnum.Other,
					},
				};

				parameters.Add(capability);
				capabilities.Add(capability.ID);
			}

			while (capacities.Count < level.Capacities)
			{
				var capacity = new NumberCapacity
				{
					Name = $"{prefix} Capacity {capacities.Count + 1}",
					RangeMin = 0,
					RangeMax = CapacityValue,
					StepSize = 1,
					Decimals = 0,
				};

				parameters.Add(capacity.GetParameterWithChanges());
				capacities.Add(capacity.Id);
			}

			writer.Write(parameters);
		}

		private void AddPools(int target)
		{
			var core = new List<Core.ResourcePool>();
			var rules = new List<DomInstanceBase>();
			var instances = new List<ResourcepoolInstance>();

			while (pools.Count < target)
			{
				var capability = capabilities[pools.Count % capabilities.Count];
				var pool = new ResourcePool { Name = $"{prefix} Pool {pools.Count + 1}" };
				pool.AddCapability(new CapabilitySettings(capability).AddDiscrete(CapabilityValue));

				var linked = new Core.ResourcePool(Guid.NewGuid()) { Name = pool.Name };
				var instance = pool.GetInstanceWithChanges();
				instance.ResourcePoolInternalProperties.ResourcePoolId = linked.ID;

				core.Add(linked);
				rules.Add(pool.FlowRules.GetInstanceWithChanges());
				instances.Add(instance);
				pools.Add(instance);
			}

			writer.Write(core);
			writer.Write(rules);
			writer.Write(instances);
			Transition(instances, StudioBehaviors.Resourcepool_Behavior.Transitions.Draft_To_Complete);
		}

		private void AddResources(int target, int previousPools)
		{
			var core = new List<Core.Resource>();
			var instances = new List<ResourceInstance>();
			var resourceType = api.Capabilities.SystemCapabilities.ResourceType.Id;

			while (resources.Count < target)
			{
				var pool = pools[(previousPools + instances.Count) % pools.Count];
				var capability = capabilities[resources.Count % capabilities.Count];
				var capacity = capacities[resources.Count % capacities.Count];

				var resource = new UnmanagedResource { Name = $"{prefix} Resource {resources.Count + 1}", Concurrency = 1 };
				resource.SetPools([pool.Id]);
				resource.AddCapability(new CapabilitySettings(capability).AddDiscrete(CapabilityValue));
				resource.AddCapacity(new NumberCapacitySetting(capacity) { Value = CapacityValue });

				var linked = CreateCoreResource(resource.Name, resourceType, pool, capability, capacity);
				var instance = resource.GetInstanceWithChanges();
				instance.ResourceInternalProperties.Resource_Id = linked.ID;

				core.Add(linked);
				instances.Add(instance);
				resources.Add(instance);
			}

			writer.Write(core);
			writer.Write(instances);
			Transition(instances, StudioBehaviors.Resource_Behavior.Transitions.Draft_To_Complete);
		}

		private static Core.Resource CreateCoreResource(string name, Guid type, ResourcepoolInstance pool, Guid capability, Guid capacity)
		{
			var resource = new Core.Resource(Guid.NewGuid()) { Name = name, MaxConcurrency = 1, Mode = Core.ResourceMode.Available };
			resource.PoolGUIDs.Add(pool.ResourcePoolInternalProperties.ResourcePoolId);
			resource.Capabilities.Add(new ResourceCapability(type)
			{
				Value = new Profiles.CapabilityParameterValue(["Unlinked Resource"]),
			});

			// Core also needs the capabilities inherited from the pool.
			var inherited = pool.ResourcePoolCapabilities.Single().ProfileParameterId;
			foreach (var id in new[] { capability, inherited }.Distinct())
			{
				resource.Capabilities.Add(new ResourceCapability(id)
				{
					Value = new Profiles.CapabilityParameterValue([CapabilityValue]),
				});
			}

			resource.Capacities.Add(new MultiResourceCapacity
			{
				CapacityProfileID = capacity,
				Value = new Profiles.CapacityParameterValue { MaxDecimalQuantity = CapacityValue },
			});

			return resource;
		}

		private void AddWorkflows(int target)
		{
			var instances = new List<WorkflowsInstance>();
			while (workflowIds.Count < target)
			{
				var workflow = new Workflow { Name = $"{prefix} Workflow {workflowIds.Count + 1}" };
				var members = workflowIds.Count == 0
					? resources.Where(r => r.ResourceInternalProperties.PoolIds.Contains(pools[0].Id)).Take(3).ToArray()
					: resources.Skip(workflowIds.Count * 3).Take(3).ToArray();

				WorkflowResourceNode? previous = null;
				foreach (var member in members)
				{
					var node = new WorkflowResourceNode(member.ResourceInternalProperties.PoolIds.Single(), member.ID.Id);
					workflow.NodeGraph.Add(node);
					if (previous != null)
					{
						workflow.NodeGraph.Connect(previous, node);
					}

					previous = node;
				}

				if (workflowIds.Count == 0)
				{
					Booking = new BookingSelection(workflow.Id, pools[0].Id, members.Select(r => r.ID.Id).ToArray(), day.AddHours(18));
				}

				workflowIds.Add(workflow.Id);
				instances.Add(workflow.GetInstanceWithChanges());
			}

			writer.Write(instances);
			Transition(instances, WorkflowBehaviors.Workflow_Behavior.Transitions.Draft_To_Complete);
		}

		private void AddJobs(ScaleLevel level)
		{
			int count = level.Jobs - jobIds.Count;
			bool allocated = DomJobSettingHandler.TryGetNextKeys(api, count, out var keys, out _);
			ScaleFailure.Require(allocated, "Could not allocate job keys.");

			var instances = new List<JobsInstance>();
			var reservations = new List<ReservationInstance>();
			for (int index = 0; index < count; index++)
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
				job.AssignKey(keys[index]);

				int nodes = level.NodesPerNewJob[index % level.NodesPerNewJob.Length];
				reservations.Add(AssignResources(job, nodes));
				instances.Add(job.GetInstanceWithChanges());
				jobIds.Add(job.Id);
			}

			writer.Write(instances);
			writer.Write(reservations);
			Transition(instances, WorkflowBehaviors.Job_Behavior.Transitions.Draft_To_Tentative);
		}

		private ReservationInstance AssignResources(Job job, int count)
		{
			var time = new TimeRangeUtc(job.Start.UtcDateTime, job.End.UtcDateTime);
			var reservation = new ReservationInstance { ID = Guid.NewGuid() }.NewTimeRange(time);
			reservation.Name = job.Name;
			reservation.Status = Core.ReservationStatus.Pending;
			reservation.Properties.Add(new KeyValuePair<string, object>(CoreJobHandler.JobIdPropertyName, job.Id.ToString()));

			JobResourceNode? previous = null;
			for (int index = 0; index < count; index++)
			{
				var resource = resources[nextJobResource++ % resources.Count];
				var node = new JobResourceNode(resource.ResourceInternalProperties.PoolIds.Single(), resource.ID.Id);
				job.NodeGraph.Add(node);
				if (previous != null)
				{
					job.NodeGraph.Connect(previous, node);
				}

				previous = node;
				reservation.ResourcesInReservationInstance.Add(new ServiceResourceUsageDefinition
				{
					GUID = resource.ResourceInternalProperties.Resource_Id!.Value,
					ServiceDefinitionNodeID = node.CoreReservationNodeId!.Value,
				});
			}

			JobNodeTimingResolver.Apply(JobState.Draft, JobTimingWindow.FromJob(job), DateTimeOffset.UtcNow, job.NodeGraph);
			return reservation;
		}

		private void Transition(IEnumerable<DomInstanceBase> instances, string transition)
		{
			foreach (var instance in instances)
			{
				var helper = instance.ModuleId == SlcWorkflowIds.ModuleId
					? api.DomHelpers.SlcWorkflowHelper.DomHelper
					: api.DomHelpers.SlcResourceStudioHelper.DomHelper;

				helper.DomInstances.DoStatusTransition(instance.ID, transition);
			}
		}
	}
}