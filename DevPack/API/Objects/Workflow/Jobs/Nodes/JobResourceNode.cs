namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;

	using StorageWorkflow = Storage.DOM.SlcWorkflow;

	/// <summary>
	/// Represents a job node associated with a resource within a resource pool.
	/// </summary>
	public class JobResourceNode : JobNode, IResourceNode
	{
		/// <summary>
		/// Initializes a new instance of the <see cref="JobResourceNode"/> class with a resource pool and resource.
		/// </summary>
		/// <param name="resourcePool">The resource pool associated with this node.</param>
		/// <param name="resource">The resource associated with this node.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="resourcePool"/> or <paramref name="resource"/> is null.</exception>
		public JobResourceNode(ResourcePool resourcePool, Resource resource)
			: this(resourcePool?.Id ?? throw new ArgumentNullException(nameof(resourcePool)), resource?.Id ?? throw new ArgumentNullException(nameof(resource)))
		{
		}

		/// <summary>
		/// Initializes a new instance of the <see cref="JobResourceNode"/> class with a resource pool identifier and resource.
		/// </summary>
		/// <param name="resourcePoolId">The unique identifier of the resource pool.</param>
		/// <param name="resource">The resource associated with this node.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="resource"/> is null.</exception>
		public JobResourceNode(Guid resourcePoolId, Resource resource)
			: this(resourcePoolId, resource?.Id ?? throw new ArgumentNullException(nameof(resource)))
		{
		}

		/// <summary>
		/// Initializes a new instance of the <see cref="JobResourceNode"/> class with a resource pool and resource identifier.
		/// </summary>
		/// <param name="resourcePool">The resource pool associated with this node.</param>
		/// <param name="resourceId">The unique identifier of the resource.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="resourcePool"/> is null.</exception>
		public JobResourceNode(ResourcePool resourcePool, Guid resourceId)
			: this(resourcePool?.Id ?? throw new ArgumentNullException(nameof(resourcePool)), resourceId)
		{
		}

		/// <summary>
		/// Initializes a new instance of the <see cref="JobResourceNode"/> class with resource pool and resource identifiers.
		/// </summary>
		/// <param name="resourcePoolId">The unique identifier of the resource pool.</param>
		/// <param name="resourceId">The unique identifier of the resource.</param>
		/// <exception cref="ArgumentException">Thrown when <paramref name="resourcePoolId"/> or <paramref name="resourceId"/> is <see cref="Guid.Empty"/>.</exception>
		public JobResourceNode(Guid resourcePoolId, Guid resourceId) : base()
		{
			if (resourcePoolId == Guid.Empty)
			{
				throw new ArgumentException(nameof(resourcePoolId));
			}

			if (resourceId == Guid.Empty)
			{
				throw new ArgumentException(nameof(resourceId));
			}

			ResourcePoolId = resourcePoolId;
			ResourceId = resourceId;
		}

		internal JobResourceNode(MediaOpsPlanApi planApi, StorageWorkflow.NodesSection section) : base(planApi, section)
		{
			ParseSection(section);
			InitTracking();
		}

		/// <inheritdoc/>
		public Guid ResourcePoolId { get; private set; }

		/// <inheritdoc/>
		public Guid ResourceId { get; private set; }

		/// <summary>
		/// Gets a value indicating whether resource selection for this node is in an error state.
		/// </summary>
		public bool HasError { get; internal set; }

		/// <inheritdoc/>
		public override bool Equals(object obj)
		{
			return obj is JobResourceNode other
				&& base.Equals(other)
				&& HasError == other.HasError;
		}

		/// <inheritdoc/>
		public override int GetHashCode()
		{
			unchecked
			{
				// Part of the change tracking, so a save that only changes the error state is not skipped.
				return (base.GetHashCode() * 23) + HasError.GetHashCode();
			}
		}

		internal override void ApplyJobNodeChanges(StorageWorkflow.NodesSection section)
		{
			section.NodeType = StorageWorkflow.SlcWorkflowIds.Enums.Nodetype.Resource;
			section.ReferenceId = ResourceId;
			section.ParentReferenceId = ResourcePoolId;
			section.ResourceSelectState = ToResourceSelectState(HasError);
		}

		internal static StorageWorkflow.SlcWorkflowIds.Enums.Resourceselectstate? ToResourceSelectState(bool hasError)
		{
			return hasError
				? StorageWorkflow.SlcWorkflowIds.Enums.Resourceselectstate.Error
				: (StorageWorkflow.SlcWorkflowIds.Enums.Resourceselectstate?)null;
		}

		private void ParseSection(StorageWorkflow.NodesSection section)
		{
			ResourcePoolId = section.ParentReferenceId;
			ResourceId = section.ReferenceId;
			HasError = section.ResourceSelectState == StorageWorkflow.SlcWorkflowIds.Enums.Resourceselectstate.Error;
		}
	}
}
