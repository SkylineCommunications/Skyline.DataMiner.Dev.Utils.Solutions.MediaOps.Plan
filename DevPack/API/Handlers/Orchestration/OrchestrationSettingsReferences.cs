namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel.General;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM;

	using StorageResourceStudio = Storage.DOM.SlcResource_Studio;
	using StorageWorkflow = Storage.DOM.SlcWorkflow;

	/// <summary>
	/// Remembers which stored orchestration settings the owners referenced before they were saved, so the settings an
	/// owner no longer references can be removed once that owner was saved. Also remembers the settings created for the
	/// owners, so they can be removed again when their owner was not saved.
	/// </summary>
	/// <remarks>
	/// An owner stops referencing settings when they are no longer configured, or when their node left the node graph.
	/// A node that is kept in the graph as history keeps its reference, and therefore its settings.
	/// </remarks>
	internal sealed class OrchestrationSettingsReferences
	{
		private readonly Dictionary<Guid, HashSet<Guid>> storedIdsByOwnerId = new Dictionary<Guid, HashSet<Guid>>();
		private readonly Dictionary<Guid, HashSet<Guid>> createdIdsByOwnerId = new Dictionary<Guid, HashSet<Guid>>();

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

		/// <summary>
		/// Returns the settings that the owners will no longer reference and that were changed in storage after the caller
		/// read them. Removing those settings would lose that change, which the conflict check of the owner does not see
		/// because the owner still references the same settings.
		/// </summary>
		/// <typeparam name="TInstance">The type of the stored settings.</typeparam>
		/// <param name="owners">The owners with the IDs their merged instances reference.</param>
		/// <param name="getRead">Returns the settings of an owner as the caller read them, or <see langword="null"/> when the caller did not read them.</param>
		/// <param name="readStored">Reads the stored settings with the specified IDs.</param>
		/// <returns>The owners with the settings that were changed after they were read.</returns>
		internal ICollection<(Guid OwnerId, Guid SettingsId)> GetNoLongerReferencedAndChangedSinceRead<TInstance>(
			IEnumerable<(Guid OwnerId, IEnumerable<Guid?> ReferencedIds)> owners,
			Func<Guid, Guid, TInstance> getRead,
			Func<ICollection<Guid>, IEnumerable<TInstance>> readStored)
			where TInstance : DomInstanceBase
		{
			// Settings the caller never read cannot be stale; a reference the caller did not see is never removed by the merge.
			var candidates = owners
				.SelectMany(owner => GetNoLongerReferenced(owner.OwnerId, owner.ReferencedIds).Select(id => (owner.OwnerId, SettingsId: id, Read: getRead(owner.OwnerId, id))))
				.Where(x => x.Read != null)
				.ToList();

			if (candidates.Count == 0)
			{
				return [];
			}

			var storedById = readStored(candidates.Select(x => x.SettingsId).Distinct().ToList()).ToDictionary(x => x.ID.Id);

			return candidates
				.Where(x => storedById.TryGetValue(x.SettingsId, out var stored) && HasChanged(x.Read, stored))
				.Select(x => (x.OwnerId, x.SettingsId))
				.ToList();
		}

		/// <summary>
		/// Creates the error reported on an owner whose settings were changed after they were read.
		/// </summary>
		/// <param name="settingsId">The ID of the settings.</param>
		/// <returns>The error.</returns>
		internal static OrchestrationSettingsValueAlreadyChangedError CreateChangedSinceReadError(Guid settingsId)
		{
			return new OrchestrationSettingsValueAlreadyChangedError
			{
				Id = settingsId,
				ErrorMessage = $"Orchestration settings with ID '{settingsId}' were changed after they were read, so they cannot be removed.",
			};
		}

		/// <summary>
		/// Remembers that the settings were created for the owner.
		/// </summary>
		/// <param name="ownerId">The ID of the owner.</param>
		/// <param name="settingsId">The ID of the created settings.</param>
		internal void CaptureCreated(Guid ownerId, Guid settingsId)
		{
			if (!createdIdsByOwnerId.TryGetValue(ownerId, out var ids))
			{
				ids = new HashSet<Guid>();
				createdIdsByOwnerId[ownerId] = ids;
			}

			ids.Add(settingsId);
		}

		/// <summary>
		/// Returns the settings that were created for owners that were not saved. Settings the stored owner references are
		/// left out, so settings that already existed are never returned.
		/// </summary>
		/// <param name="isSaved">Returns whether the owner with the specified ID was saved.</param>
		/// <returns>The IDs of the settings that nothing references.</returns>
		internal ICollection<Guid> GetCreatedForOwnersNotSaved(Func<Guid, bool> isSaved)
		{
			return createdIdsByOwnerId
				.Where(x => !isSaved(x.Key))
				.SelectMany(x => x.Value.Where(id => !storedIdsByOwnerId.TryGetValue(x.Key, out var storedIds) || !storedIds.Contains(id)))
				.ToList();
		}

		private static bool HasChanged(DomInstance read, DomInstance stored)
		{
			return DomTools.CompareDomInstances(read, stored).FieldValues.Any();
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
