namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using StorageResourceStudio = Storage.DOM.SlcResource_Studio;
	using StorageWorkflow = Storage.DOM.SlcWorkflow;

	/// <summary>
	/// Remembers which stored orchestration settings the owners referenced before they were saved, so the settings an
	/// owner no longer references can be removed once that owner was saved.
	/// </summary>
	/// <remarks>
	/// An owner stops referencing settings when they are no longer configured, or when their node left the node graph.
	/// A node that is kept in the graph as history keeps its reference, and therefore its settings.
	/// </remarks>
	internal sealed class OrchestrationSettingsReferences
	{
		private readonly Dictionary<Guid, HashSet<Guid>> storedIdsByOwnerId = new Dictionary<Guid, HashSet<Guid>>();

		/// <summary>
		/// Returns the IDs of the orchestration settings referenced by the specified workflow and its nodes.
		/// </summary>
		/// <param name="instance">The workflow instance.</param>
		/// <returns>The referenced IDs.</returns>
		internal static IEnumerable<Guid?> GetIds(StorageWorkflow.WorkflowsInstance instance)
		{
			return new[] { instance.WorkflowExecution?.WorkflowConfiguration }.Concat(GetNodeIds(instance.Nodes));
		}

		/// <summary>
		/// Returns the IDs of the orchestration settings referenced by the specified job and its nodes.
		/// </summary>
		/// <param name="instance">The job instance.</param>
		/// <returns>The referenced IDs.</returns>
		internal static IEnumerable<Guid?> GetIds(StorageWorkflow.JobsInstance instance)
		{
			return new[] { instance.JobExecution?.JobConfiguration }.Concat(GetNodeIds(instance.Nodes));
		}

		/// <summary>
		/// Returns the ID of the orchestration settings referenced by the specified resource pool.
		/// </summary>
		/// <param name="instance">The resource pool instance.</param>
		/// <returns>The referenced ID.</returns>
		internal static IEnumerable<Guid?> GetIds(StorageResourceStudio.ResourcepoolInstance instance)
		{
			return new[] { instance.ConfigurationInfo?.PoolConfiguration };
		}

		/// <summary>
		/// Remembers the orchestration settings the stored owner references. Must be called before changes are merged
		/// into the stored owner, because that merge replaces its references.
		/// </summary>
		/// <param name="ownerId">The ID of the owner.</param>
		/// <param name="referencedIds">The IDs referenced by the stored owner.</param>
		internal void CaptureStored(Guid ownerId, IEnumerable<Guid?> referencedIds)
		{
			storedIdsByOwnerId[ownerId] = ToSet(referencedIds);
		}

		/// <summary>
		/// Returns the orchestration settings the owner referenced before it was saved and no longer references now.
		/// </summary>
		/// <param name="ownerId">The ID of the owner.</param>
		/// <param name="referencedIds">The IDs referenced by the saved owner.</param>
		/// <returns>The IDs that are no longer referenced; empty for an owner that was not captured.</returns>
		internal ICollection<Guid> GetNoLongerReferenced(Guid ownerId, IEnumerable<Guid?> referencedIds)
		{
			if (!storedIdsByOwnerId.TryGetValue(ownerId, out var storedIds))
			{
				return [];
			}

			var savedIds = ToSet(referencedIds);
			return storedIds.Where(x => !savedIds.Contains(x)).ToList();
		}

		private static IEnumerable<Guid?> GetNodeIds(IEnumerable<StorageWorkflow.NodesSection> nodes)
		{
			return nodes?.Select(x => x.NodeConfiguration) ?? [];
		}

		private static HashSet<Guid> ToSet(IEnumerable<Guid?> ids)
		{
			return new HashSet<Guid>((ids ?? []).Where(x => x.HasValue && x.Value != Guid.Empty).Select(x => x.Value));
		}
	}
}
