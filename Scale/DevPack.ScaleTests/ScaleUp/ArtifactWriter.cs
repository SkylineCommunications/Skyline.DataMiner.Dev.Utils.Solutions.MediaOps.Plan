namespace DevPack.ScaleTests.ScaleUp
{
	using DevPack.ScaleTests.Configuration;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow;
	using Skyline.DataMiner.Utils.DOM.Extensions;

	/// <summary>
	/// Seeds unmanaged resources and future jobs in their final states to avoid a DOM transition per object.
	/// Only the synthetic workload uses this writer. Measured bookings use the public Plan API.
	/// </summary>
	internal sealed class ArtifactWriter : IArtifactWriter
	{
		private readonly MediaOpsPlanApi api;
		private readonly MediaOpsArtifactWriter planWriter;
		private readonly Dictionary<Guid, ResourcepoolInstance> poolsById = [];
		private readonly Dictionary<Guid, ResourceInstance> resourcesById = [];

		internal ArtifactWriter(MediaOpsPlanApi api)
		{
			this.api = api;
			planWriter = new MediaOpsArtifactWriter(api);
		}

		public void Write(IReadOnlyCollection<Capability> capabilities)
		{
			planWriter.Write(capabilities);
		}

		public void Write(IReadOnlyCollection<Capacity> capacities)
		{
			planWriter.Write(capacities);
		}

		public void Write(IReadOnlyCollection<ResourcePool> pools)
		{
			var drafts = api.ResourcePools.Create(pools);
			foreach (var pool in api.ResourcePools.Complete(drafts))
			{
				poolsById.Add(pool.Id, pool.OriginalInstance);
			}
		}

		public void Write(IReadOnlyCollection<Resource> resources)
		{
			// The first read initializes the built-in capability on a clean Agent.
			_ = api.Capabilities.SystemCapabilities.ResourceType;

			var instances = resources.Select(PrepareResource).ToArray();
			CoreResourceHandler.TryCreateOrUpdate(api, instances, out var core);

			var linked = core.SuccessfulItems.Where(HasCoreResource).ToArray();
			foreach (var instance in linked)
			{
				instance.ToInstance().StatusId = SlcResource_StudioIds.Behaviors.Resource_Behavior.Statuses.Complete;
				resourcesById.Add(instance.ID.Id, instance);
			}

			WriteLinked(api.DomHelpers.SlcResourceStudioHelper.DomHelper, linked, DeleteOrphanedResources);
			CheckCoreResult(core, instances);
		}

		public void Write(IReadOnlyCollection<Workflow> workflows)
		{
			planWriter.Write(workflows);
		}

		public void Write(IReadOnlyCollection<Job> jobs)
		{
			if (!DomJobSettingHandler.TryGetNextKeys(api, jobs.Count, out var keys, out var result))
			{
				result.ThrowBulkException();
			}

			var calculator = new ConfigurationStateCalculator(api, api.LiveApi, jobs);
			var instances = jobs.Select((job, index) => PrepareJob(job, keys[index], calculator)).ToArray();

			CoreJobHandler.TryCreateOrUpdate(api, instances, out var core);
			WriteLinked(api.DomHelpers.SlcWorkflowHelper.DomHelper, core.SuccessfulItems, DeleteOrphanedReservations);
			CheckCoreResult(core, instances);
		}

		public void DeleteResources(IReadOnlyCollection<Guid> resourceIds)
		{
			// Setup may have stopped partway through a batch. Only remove resources this writer linked.
			var instances = resourceIds.Where(resourcesById.ContainsKey).Select(id => resourcesById[id]).ToArray();
			CoreResourceHandler.TryDelete(api, instances, out var core);

			var linked = core.SuccessfulItems.Select(item => item.ToInstance()).ToArray();
			var helper = api.DomHelpers.SlcResourceStudioHelper.DomHelper;
			helper.DomInstances.TryDeleteInBatches(linked, out var deleted);
			foreach (var id in deleted.SuccessfulIds)
			{
				resourcesById.Remove(id.Id);
			}

			RequireAll("DOM resource deletion", core.SuccessfulIds, deleted.SuccessfulIds.Select(id => id.Id));
			CheckCoreResult(core, instances);
		}

		private ResourceInstance PrepareResource(Resource resource)
		{
			bool isNewUnmanaged = resource is UnmanagedResource && resource.IsNew;
			ScaleFailure.Require(isNewUnmanaged, "Only new unmanaged resources can be seeded directly.");

			var instance = resource.GetInstanceWithChanges();
			instance.DomInstanceCache.SetCache(resource.ResourcePoolIds.Select(id => poolsById[id]));
			return instance;
		}

		private static bool HasCoreResource(ResourceInstance resource)
		{
			return resource.ResourceInternalProperties.Resource_Id.GetValueOrDefault() != Guid.Empty;
		}

		private JobsInstance PrepareJob(Job job, string key, ConfigurationStateCalculator calculator)
		{
			ScaleFailure.Require(IsSeedJob(job), "Direct job creation requires a new future job with assigned resources and no orchestration.");

			job.AssignKey(key);
			JobNodeTimingResolver.Apply(job.State, JobTimingWindow.FromJob(job), DateTimeOffset.UtcNow, job.NodeGraph);
			foreach (var node in job.NodeGraph.Nodes)
			{
				node.ConfigurationState = calculator.GetNodeConfigurationState(node);
			}

			job.ConfigurationState = calculator.GetJobConfigurationState(job);
			job.ActionRequired = calculator.HasMissingMandatoryValues(job);

			// Core derives reservation status and usages from the DOM job and its resource cache.
			var instance = job.GetInstanceWithChanges();
			instance.ToInstance().StatusId = SlcWorkflowIds.Behaviors.Job_Behavior.Statuses.Confirmed;
			var ids = instance.Nodes.Select(node => node.ReferenceId).Distinct();
			instance.DomInstanceCache.SetCache(ids.Select(id => resourcesById[id]));
			return instance;
		}

		private static bool IsSeedJob(Job job)
		{
			return job.IsNew && job.PreRollStart > DateTimeOffset.UtcNow && !job.OrchestrationSettings.IsConfigured
				&& job.NodeGraph.Nodes.All(node => node is JobResourceNode && !node.OrchestrationSettings.IsConfigured);
		}

		private static void WriteLinked<T>(DomHelper helper, IReadOnlyCollection<T> linked, Action<T[]> deleteOrphans) where T : DomInstanceBase
		{
			if (linked.Count == 0)
			{
				return;
			}

			try
			{
				helper.DomInstances.TryCreateOrUpdateInBatches(linked.Select(item => item.ToInstance()), out var saved);
				RequireAll("DOM creation", linked.Select(item => item.ID.Id), saved.SuccessfulIds.Select(id => id.Id));
			}
			catch
			{
				// A partial write can leave Core objects with no DOM owner for normal cleanup to find.
				var filter = new ORFilterElement<DomInstance>(linked.Select(item => DomInstanceExposers.Id.Equal(item.ID)).ToArray());
				var stored = helper.DomInstances.Read(filter).Select(item => item.ID.Id).ToHashSet();
				var orphans = linked.Where(item => !stored.Contains(item.ID.Id)).ToArray();
				if (orphans.Length > 0)
				{
					deleteOrphans(orphans);
				}

				throw;
			}
		}

		private void DeleteOrphanedResources(ResourceInstance[] orphans)
		{
			CoreResourceHandler.TryDelete(api, orphans, out var deleted);
			foreach (var id in deleted.SuccessfulIds)
			{
				resourcesById.Remove(id);
			}

			CheckCoreResult(deleted, orphans);
		}

		private void DeleteOrphanedReservations(JobsInstance[] orphans)
		{
			CoreJobHandler.TryDelete(api, orphans, out var deleted);
			CheckCoreResult(deleted, orphans);
		}

		private static void CheckCoreResult<T>(DomInstanceBulkOperationResult<T> result, IEnumerable<T> requested) where T : DomInstanceBase
		{
			if (result.HasFailures)
			{
				result.ThrowBulkException();
			}

			RequireAll("Core operation", requested.Select(item => item.ID.Id), result.SuccessfulIds);
		}

		private static void RequireAll(string operation, IEnumerable<Guid> requested, IEnumerable<Guid> successful)
		{
			var missing = requested.Except(successful).ToArray();
			ScaleFailure.Require(missing.Length == 0, $"{operation} failed for IDs: {String.Join(", ", missing)}");
		}
	}
}
