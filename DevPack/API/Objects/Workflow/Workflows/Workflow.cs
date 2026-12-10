namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.Extensions;

	using StorageWorkflow = Storage.DOM.SlcWorkflow;

	/// <summary>
	/// Represents a workflow in MediaOps Plan.
	/// </summary>
	public class Workflow : ApiNamedObject
	{
		private StorageWorkflow.WorkflowsInstance originalInstance;
		private StorageWorkflow.WorkflowsInstance updatedInstance;
		private PropertySettingsContext propertiesContext;
		private PropertySettingsScope propertySettingsScope;
		private WorkflowOrchestrationSettingsContext orchestrationSettingsContext;
		private OrchestrationSettingsHolder<WorkflowOrchestrationSettings> orchestrationSettingsHolder;

		/// <summary>
		/// Initializes a new instance of the <see cref="Workflow"/> class.
		/// </summary>
		public Workflow() : base()
		{
			IsNew = true;

			OrchestrationSettings = new WorkflowOrchestrationSettings();
			NodeGraph = new NodeGraph<WorkflowNode>();
			ConfigureNodeGraphSwapHooks();
		}

		/// <summary>
		/// Initializes a new instance of the <see cref="Workflow"/> class with a specific workflow ID.
		/// </summary>
		/// <param name="workflowId">The unique identifier of the workflow.</param>
		public Workflow(Guid workflowId) : base(workflowId)
		{
			IsNew = true;
			HasUserDefinedId = true;

			OrchestrationSettings = new WorkflowOrchestrationSettings();
			NodeGraph = new NodeGraph<WorkflowNode>();
			ConfigureNodeGraphSwapHooks();
		}

		internal Workflow(MediaOpsPlanApi planApi, StorageWorkflow.WorkflowsInstance instance, ProfileParameterLookup parameters = null) : base(instance.ID.Id)
		{
			orchestrationSettingsContext = WorkflowOrchestrationSettingsContext.ForOwner(planApi, parameters, instance.WorkflowExecution?.WorkflowConfiguration, instance.Nodes);

			ParseInstance(planApi, instance);

			orchestrationSettingsContext.Attach(NodeGraph.Nodes);

			propertiesContext = new PropertySettingsContext(planApi, Id, NodeGraph.Nodes.Select(n => n.Id));
			foreach (var node in NodeGraph.Nodes)
			{
				node.SetPropertiesContext(propertiesContext);
			}

			InitTracking();
		}

		/// <summary>
		/// Initializes a new instance of the <see cref="Workflow"/> class as a deep copy of the specified original
		/// workflow, using the supplied identifier for the new workflow. The resulting instance is a brand new,
		/// unsaved workflow that shares no references with <paramref name="original"/>.
		/// </summary>
		/// <param name="original">The workflow to duplicate.</param>
		/// <param name="id">The unique identifier of the duplicated workflow.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="original"/> is <see langword="null"/>.</exception>
		/// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is <see cref="Guid.Empty"/>.</exception>
		internal Workflow(Workflow original, Guid id) : base(id)
		{
			if (original == null)
			{
				throw new ArgumentNullException(nameof(original));
			}

			IsNew = true;
			HasUserDefinedId = true;

			Name = original.Name;
			Description = original.Description;
			Priority = original.Priority;
			IsFavorite = original.IsFavorite;
			PreRoll = original.PreRoll;
			PostRoll = original.PostRoll;
			Notes = original.Notes;
			JobTypeCategoryId = original.JobTypeCategoryId;

			OrchestrationSettings = new WorkflowOrchestrationSettings();
			NodeGraph = new NodeGraph<WorkflowNode>();
			ConfigureNodeGraphSwapHooks();

			// 1. Clone the node graph first so we have a complete original-node-id -> duplicated-node-id map
			//    before retargeting any DataReferences (orchestration settings may reference nodes).
			var nodeIdMap = NodeGraphCloner.Clone(original.NodeGraph, NodeGraph, CreateDuplicatedNode);

			var originalNodesById = original.NodeGraph.Nodes.ToDictionary(n => n.Id);
			var duplicatedNodesById = NodeGraph.Nodes.ToDictionary(n => n.Id);

			// 2. Copy the per-node orchestration settings, pairing each new node with its source workflow node.
			foreach (var entry in nodeIdMap)
			{
				var originalNode = originalNodesById[entry.Key];
				var duplicatedNode = duplicatedNodesById[entry.Value];
				OrchestrationSettingsCloner.Clone(originalNode.OrchestrationSettings, duplicatedNode.OrchestrationSettings, nodeIdMap);
			}

			// 3. Copy the workflow-level orchestration settings.
			OrchestrationSettingsCloner.Clone(original.OrchestrationSettings, OrchestrationSettings, nodeIdMap);

			// 4. Copy the property settings from the original workflow (owner) and from each original node onto the
			//    corresponding new node. The property scope copies every incoming setting into an independent
			//    instance, so the duplicate never shares references with the original workflow.
			foreach (var setting in original.CustomPropertySettings)
			{
				AddCustomProperty(setting);
			}

			foreach (var setting in original.PropertySettings)
			{
				AddProperty(setting);
			}

			foreach (var entry in nodeIdMap)
			{
				var originalNode = originalNodesById[entry.Key];
				var duplicatedNode = duplicatedNodesById[entry.Value];

				foreach (var setting in originalNode.CustomPropertySettings)
				{
					duplicatedNode.AddCustomProperty(setting);
				}

				foreach (var setting in originalNode.PropertySettings)
				{
					duplicatedNode.AddProperty(setting);
				}
			}
		}

		/// <summary>
		/// Gets or sets the name of the workflow.
		/// </summary>
		public override string Name { get; set; }

		/// <summary>
		/// Gets or sets the description of the workflow.
		/// </summary>
		public string Description { get; set; }

		/// <summary>
		/// Gets or sets the priority of the workflow.
		/// </summary>
		public WorkflowPriority Priority { get; set; } = WorkflowPriority.Normal;

		/// <summary>
		/// Gets or sets a value indicating whether the workflow is a favorite.
		/// </summary>
		public bool IsFavorite { get; set; }

		/// <summary>
		/// Gets or sets the pre-roll of the workflow.
		/// </summary>
		public TimeSpan PreRoll { get; set; }

		/// <summary>
		/// Gets or sets the post-roll of the workflow.
		/// </summary>
		public TimeSpan PostRoll { get; set; }

		/// <summary>
		/// Gets or sets the notes of the workflow.
		/// </summary>
		public string Notes { get; set; }

		/// <summary>
		/// Gets or sets the ID of the job type category that has to be used for jobs created from this workflow.
		/// The category belongs to the <see cref="CategoryScopes.JobTypes"/> scope.
		/// </summary>
		public string JobTypeCategoryId { get; set; }

		/// <summary>
		/// Gets the state of the workflow.
		/// </summary>
		public WorkflowState State { get; private set; }

		/// <summary>
		/// Gets the orchestration settings assigned to this workflow.
		/// Orchestration settings are loaded lazily in a single batch together with the orchestration settings of all nodes.
		/// </summary>
		public OrchestrationSettings OrchestrationSettings
		{
			get => orchestrationSettingsHolder.Value;
			private set => orchestrationSettingsHolder = OrchestrationSettingsHolder<WorkflowOrchestrationSettings>.FromValue((WorkflowOrchestrationSettings)value);
		}

		/// <summary>
		/// Gets the node graph containing all nodes and connections that define the workflow structure.
		/// </summary>
		public NodeGraph<WorkflowNode> NodeGraph { get; private set; }

		/// <summary>
		/// Gets the custom property settings associated with this workflow.
		/// Property settings are loaded lazily in a single batch together with the property settings of all nodes.
		/// Use <see cref="AddCustomProperty"/>, <see cref="SetCustomProperties"/> and <see cref="RemoveCustomProperty"/> to modify them.
		/// Values changed directly on the returned settings are saved as well.
		/// </summary>
		public IReadOnlyCollection<CustomPropertySetting> CustomPropertySettings => GetOrCreateScope().CustomPropertySettings;

		/// <summary>
		/// Gets the property settings associated with this workflow.
		/// Property settings are loaded lazily in a single batch together with the property settings of all nodes.
		/// Use <see cref="AddProperty"/>, <see cref="SetProperties"/> and <see cref="RemoveProperty"/> to modify them.
		/// Values changed directly on the returned settings are saved as well.
		/// </summary>
		public IReadOnlyCollection<PropertySetting> PropertySettings => GetOrCreateScope().PropertySettings;

		internal StorageWorkflow.WorkflowsInstance OriginalInstance => originalInstance;

		internal PropertySettingsScope PropertySettingsScope => propertySettingsScope;

		internal PropertySettingsContext PropertySettingsContext => propertiesContext;

		// Orchestration settings are stored outside the workflow instance, so they are not covered by the hash-based tracking.
		internal override bool HasChanges => base.HasChanges
			|| (!IsNew && (orchestrationSettingsHolder.HasChanges || NodeGraph.Nodes.Any(x => x.HasOrchestrationSettingChanges)));

		/// <summary>
		/// Reads the orchestration settings of the specified workflows and their nodes that were not read yet, using a
		/// single call for all of them.
		/// </summary>
		/// <param name="workflows">The workflows.</param>
		internal static void LoadOrchestrationSettings(IEnumerable<Workflow> workflows)
		{
			if (workflows == null)
			{
				throw new ArgumentNullException(nameof(workflows));
			}

			WorkflowOrchestrationSettingsContext.LoadAll(workflows.Where(x => x != null).Select(x => x.orchestrationSettingsContext));
		}

		/// <summary>
		/// Returns the stored orchestration settings of this workflow or one of its nodes as they were read, without reading anything.
		/// </summary>
		/// <param name="id">The ID of the stored settings.</param>
		/// <returns>The settings as they were read, or <see langword="null"/> when they were not read.</returns>
		internal StorageWorkflow.ConfigurationInstance GetReadOrchestrationSettings(Guid id)
		{
			return orchestrationSettingsContext?.GetRead(id);
		}

		/// <summary>
		/// Parses the specified workflow instances. The orchestration settings are not read: they are read lazily per
		/// workflow, while the profile parameters they refer to are shared by all parsed workflows.
		/// </summary>
		/// <param name="planApi">The API used to read the referenced data.</param>
		/// <param name="instances">The workflow instances to parse.</param>
		/// <returns>The parsed workflows.</returns>
		internal static List<Workflow> Parse(MediaOpsPlanApi planApi, IEnumerable<StorageWorkflow.WorkflowsInstance> instances)
		{
			if (planApi == null)
			{
				throw new ArgumentNullException(nameof(planApi));
			}

			if (instances == null)
			{
				throw new ArgumentNullException(nameof(instances));
			}

			var parameters = new ProfileParameterLookup(planApi);
			return instances.Select(x => new Workflow(planApi, x, parameters)).ToList();
		}

		/// <summary>
		/// Creates a duplicate of this workflow with a newly generated identifier. The duplicate is a brand new,
		/// unsaved workflow instance without any ties to the original: all properties, orchestration settings,
		/// nodes, connections, links and property settings are deep copied.
		/// </summary>
		/// <returns>A new <see cref="Workflow"/> instance that is a deep copy of the current workflow.</returns>
		public Workflow Duplicate()
		{
			return new Workflow(this, Guid.NewGuid());
		}

		/// <summary>
		/// Creates a duplicate of this workflow with the specified identifier. The duplicate is a brand new,
		/// unsaved workflow instance without any ties to the original: all properties, orchestration settings,
		/// nodes, connections, links and property settings are deep copied.
		/// </summary>
		/// <param name="id">The unique identifier of the duplicated workflow.</param>
		/// <returns>A new <see cref="Workflow"/> instance that is a deep copy of the current workflow.</returns>
		/// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is <see cref="Guid.Empty"/>.</exception>
		public Workflow Duplicate(Guid id)
		{
			return new Workflow(this, id);
		}

		/// <summary>
		/// Adds a custom property setting to this workflow.
		/// </summary>
		/// <param name="setting">The custom property setting to add.</param>
		/// <returns>The current <see cref="Workflow"/> instance.</returns>
		public Workflow AddCustomProperty(CustomPropertySetting setting)
		{
			GetOrCreateScope().AddCustomProperty(setting);
			return this;
		}

		/// <summary>
		/// Replaces the entire collection of custom property settings associated with this workflow with the specified settings.
		/// </summary>
		/// <param name="settings">The custom property settings that should replace the current collection.</param>
		/// <returns>The current <see cref="Workflow"/> instance.</returns>
		public Workflow SetCustomProperties(IEnumerable<CustomPropertySetting> settings)
		{
			GetOrCreateScope().SetCustomProperties(settings);
			return this;
		}

		/// <summary>
		/// Removes the specified custom property setting from this workflow.
		/// </summary>
		/// <param name="setting">The custom property setting to remove.</param>
		/// <returns>The current <see cref="Workflow"/> instance.</returns>
		public Workflow RemoveCustomProperty(CustomPropertySetting setting)
		{
			GetOrCreateScope().RemoveCustomProperty(setting);
			return this;
		}

		/// <summary>
		/// Adds a property setting to this workflow.
		/// </summary>
		/// <param name="setting">The property setting to add.</param>
		/// <returns>The current <see cref="Workflow"/> instance.</returns>
		public Workflow AddProperty(PropertySetting setting)
		{
			GetOrCreateScope().AddProperty(setting);
			return this;
		}

		/// <summary>
		/// Replaces the entire collection of property settings associated with this workflow with the specified settings.
		/// </summary>
		/// <param name="settings">The property settings that should replace the current collection.</param>
		/// <returns>The current <see cref="Workflow"/> instance.</returns>
		public Workflow SetProperties(IEnumerable<PropertySetting> settings)
		{
			GetOrCreateScope().SetProperties(settings);
			return this;
		}

		/// <summary>
		/// Removes the specified property setting from this workflow.
		/// </summary>
		/// <param name="setting">The property setting to remove.</param>
		/// <returns>The current <see cref="Workflow"/> instance.</returns>
		public Workflow RemoveProperty(PropertySetting setting)
		{
			GetOrCreateScope().RemoveProperty(setting);
			return this;
		}

		private PropertySettingsScope GetOrCreateScope()
			=> propertySettingsScope ??= EnsureContext().CreateOwnerScope();

		internal PropertySettingsContext EnsureContext()
		{
			if (propertiesContext == null)
			{
				// New, unsaved workflow: no backend data to load. A null planApi is fine because the
				// lazy load will only ever return empty results for owner+nodes.
				propertiesContext = new PropertySettingsContext(null, Id, NodeGraph.Nodes.Select(n => n.Id));
			}

			// Always (re)wire every node currently in the graph so nodes added after the context was
			// first created still pick up the correct LinkedObjectId when their scope is persisted.
			foreach (var node in NodeGraph.Nodes)
			{
				node.SetPropertiesContext(propertiesContext);
			}

			return propertiesContext;
		}

		/// <inheritdoc/>
		public override int GetHashCode()
		{
			unchecked
			{
				int hash = 17;
				hash = (hash * 23) + Id.GetHashCode();
				hash = (hash * 23) + (Name != null ? Name.GetHashCode() : 0);
				hash = (hash * 23) + (Description != null ? Description.GetHashCode() : 0);
				hash = (hash * 23) + Priority.GetHashCode();
				hash = (hash * 23) + IsFavorite.GetHashCode();
				hash = (hash * 23) + PreRoll.GetHashCode();
				hash = (hash * 23) + PostRoll.GetHashCode();
				hash = (hash * 23) + (Notes != null ? Notes.GetHashCode() : 0);
				hash = (hash * 23) + (JobTypeCategoryId != null ? JobTypeCategoryId.GetHashCode() : 0);
				hash = (hash * 23) + orchestrationSettingsHolder.GetOwnerHashCode();
				hash = (hash * 23) + (NodeGraph != null ? NodeGraph.GetHashCode() : 0);
				hash = (hash * 23) + State.GetHashCode();

				return hash;
			}
		}

		/// <summary>
		/// Determines whether the specified object is equal to the current workflow instance.
		/// </summary>
		/// <param name="obj">The object to compare with the current workflow instance.</param>
		/// <returns>true if the specified object is a workflow and has the same values for all properties as the current
		/// instance; otherwise, false.</returns>
		public override bool Equals(object obj)
		{
			if (obj is not Workflow other)
			{
				return false;
			}

			return Id == other.Id &&
				   Name == other.Name &&
				   Description == other.Description &&
				   Priority == other.Priority &&
				   IsFavorite == other.IsFavorite &&
				   PreRoll == other.PreRoll &&
				   PostRoll == other.PostRoll &&
				   Notes == other.Notes &&
				   JobTypeCategoryId == other.JobTypeCategoryId &&
				   OrchestrationSettings == other.OrchestrationSettings &&
				   NodeGraph == other.NodeGraph &&
				   State == other.State;
		}

		internal StorageWorkflow.WorkflowsInstance GetInstanceWithChanges()
		{
			if (updatedInstance == null)
			{
				updatedInstance = IsNew ? new StorageWorkflow.WorkflowsInstance(Id) : originalInstance.Clone();
			}

			updatedInstance.WorkflowInfo.WorkflowName = Name;
			updatedInstance.WorkflowInfo.WorkflowDescription = Description;
			updatedInstance.WorkflowInfo.Favorite = IsFavorite;
			updatedInstance.WorkflowInfo.Preroll = PreRoll != TimeSpan.Zero ? PreRoll : null;
			updatedInstance.WorkflowInfo.Postroll = PostRoll != TimeSpan.Zero ? PostRoll : null;
			updatedInstance.WorkflowInfo.WorkflowNotes = Notes;
			updatedInstance.WorkflowInfo.JobType = !string.IsNullOrEmpty(JobTypeCategoryId) ? JobTypeCategoryId : null;

			updatedInstance.WorkflowExecution.WorkflowConfiguration = orchestrationSettingsHolder.ReferenceId;

			updatedInstance.WorkflowInfo.Priority = EnumExtensions.MapEnum<WorkflowPriority, StorageWorkflow.SlcWorkflowIds.Enums.Priority>(Priority);

			updatedInstance.Nodes.Clear();
			foreach (var node in NodeGraph.Nodes)
			{
				updatedInstance.Nodes.Add(node.GetSectionWithChanges());
			}

			updatedInstance.Connections.Clear();
			foreach (var connection in NodeGraph.Connections)
			{
				updatedInstance.Connections.Add(connection.GetSectionWithChanges());
			}

			updatedInstance.NodeRelationships.Clear();
			foreach (var link in NodeGraph.Links)
			{
				updatedInstance.NodeRelationships.Add(new StorageWorkflow.NodeRelationshipsSection
				{
					ParentNodeID = link.Value.Id,
					ChildNodeID = link.Key.Id,
				});
			}

			updatedInstance.NodeGroups.Clear();
			foreach (var group in NodeGraph.Groups)
			{
				var groupSection = new StorageWorkflow.NodeGroupsSection
				{
					GroupName = group.Name,
				};

				foreach (var node in group.Nodes)
				{
					groupSection.GroupNodeIds.Add(node.Id);
				}

				updatedInstance.NodeGroups.Add(groupSection);
			}

			return updatedInstance;
		}

		private void ParseInstance(MediaOpsPlanApi planApi, StorageWorkflow.WorkflowsInstance instance)
		{
			originalInstance = instance ?? throw new ArgumentNullException(nameof(instance));

			Name = instance.WorkflowInfo.WorkflowName;
			Description = instance.WorkflowInfo.WorkflowDescription;
			IsFavorite = instance.WorkflowInfo.Favorite.GetValueOrDefault();
			PreRoll = instance.WorkflowInfo.Preroll.HasValue ? instance.WorkflowInfo.Preroll.Value : TimeSpan.Zero;
			PostRoll = instance.WorkflowInfo.Postroll.HasValue ? instance.WorkflowInfo.Postroll.Value : TimeSpan.Zero;
			Notes = instance.WorkflowInfo.WorkflowNotes;
			JobTypeCategoryId = instance.WorkflowInfo.JobType;

			Priority = instance.WorkflowInfo.Priority.HasValue ? EnumExtensions.MapEnum<StorageWorkflow.SlcWorkflowIds.Enums.Priority, WorkflowPriority>(instance.WorkflowInfo.Priority.Value) : WorkflowPriority.Normal;
			State = EnumExtensions.MapEnum<StorageWorkflow.SlcWorkflowIds.Behaviors.Workflow_Behavior.StatusesEnum, WorkflowState>(instance.Status);

			orchestrationSettingsHolder = orchestrationSettingsContext.CreateHolder(instance.WorkflowExecution.WorkflowConfiguration);

			ParseNodesAndConnections(planApi, instance.Nodes, instance.Connections, instance.NodeRelationships, instance.NodeGroups);
		}

		private void ParseNodesAndConnections(MediaOpsPlanApi planApi, ICollection<StorageWorkflow.NodesSection> nodes, ICollection<StorageWorkflow.ConnectionsSection> connections, ICollection<StorageWorkflow.NodeRelationshipsSection> relationships, ICollection<StorageWorkflow.NodeGroupsSection> nodeGroups)
		{
			if (nodes == null || nodes.Count == 0)
			{
				NodeGraph = new NodeGraph<WorkflowNode>();
				ConfigureNodeGraphSwapHooks();
				ParseGroups(planApi, new Dictionary<string, WorkflowNode>(), nodeGroups);
				return;
			}

			var parsedNodesById = ParseNodes(planApi, nodes);
			var parsedConnections = ParseConnections(planApi, parsedNodesById, connections);
			var parsedLinks = ParseLinks(planApi, parsedNodesById, relationships);

			NodeGraph = new NodeGraph<WorkflowNode>(parsedNodesById.Values, parsedConnections, parsedLinks);
			ConfigureNodeGraphSwapHooks();

			ParseGroups(planApi, parsedNodesById, nodeGroups);
		}

		private void ParseGroups(MediaOpsPlanApi planApi, IReadOnlyDictionary<string, WorkflowNode> parsedNodesById, ICollection<StorageWorkflow.NodeGroupsSection> nodeGroups)
		{
			if (nodeGroups == null)
			{
				return;
			}

			foreach (var groupSection in nodeGroups)
			{
				var group = NodeGraph.AddGroup(groupSection.GroupName);
				foreach (var nodeId in groupSection.GroupNodeIds ?? [])
				{
					if (!parsedNodesById.TryGetValue(nodeId ?? string.Empty, out var node))
					{
						planApi.Logger.Warning(this, $"Node group '{groupSection.GroupName}' references unknown node '{nodeId}'. This node will be ignored.");
						continue;
					}

					group.Add(node);
				}
			}
		}

		private Dictionary<string, WorkflowNode> ParseNodes(MediaOpsPlanApi planApi, ICollection<StorageWorkflow.NodesSection> nodes)
		{
			var parsedNodesById = new Dictionary<string, WorkflowNode>();
			foreach (var nodeSecion in nodes)
			{
				var node = CreateNode(planApi, nodeSecion);
				if (node == null)
				{
					continue;
				}

				parsedNodesById.Add(node.Id, node);
			}

			return parsedNodesById;
		}

		private WorkflowNode CreateNode(MediaOpsPlanApi planApi, StorageWorkflow.NodesSection nodeSecion)
		{
			switch (nodeSecion.NodeType.Value)
			{
				case StorageWorkflow.SlcWorkflowIds.Enums.Nodetype.Resource:
					return new WorkflowResourceNode(planApi, nodeSecion);
				case StorageWorkflow.SlcWorkflowIds.Enums.Nodetype.ResourcePool:
					return new WorkflowResourcePoolNode(planApi, nodeSecion);
				default:
					planApi.Logger.Warning(this, $"Node with ID {nodeSecion.NodeID} has unsupported node type {nodeSecion.NodeType.Value}. This node will be ignored.");
					return null;
			}
		}

		/// <summary>
		/// Produces the <see cref="WorkflowNode"/> that should replace the given source <see cref="WorkflowNode"/>
		/// inside the duplicated graph. The generic cloning and reference retargeting is performed by
		/// <see cref="NodeGraphCloner"/> and <see cref="OrchestrationSettingsCloner"/>.
		/// </summary>
		private static WorkflowNode CreateDuplicatedNode(WorkflowNode source)
		{
			return source switch
			{
				WorkflowResourceNode resourceNode => new WorkflowResourceNode(resourceNode.ResourcePoolId, resourceNode.ResourceId)
				{
					Alias = resourceNode.Alias,
					IconImage = resourceNode.IconImage,
				},
				WorkflowResourcePoolNode resourcePoolNode => new WorkflowResourcePoolNode(resourcePoolNode.ResourcePoolId)
				{
					Alias = resourcePoolNode.Alias,
					IconImage = resourcePoolNode.IconImage,
				},
				_ => null,
			};
		}

		private List<NodeConnection<WorkflowNode>> ParseConnections(MediaOpsPlanApi planApi, IReadOnlyDictionary<string, WorkflowNode> parsedNodesById, ICollection<StorageWorkflow.ConnectionsSection> connections)
		{
			var parsedConnections = new List<NodeConnection<WorkflowNode>>();
			if (connections == null)
			{
				return parsedConnections;
			}

			foreach (var connectionSection in connections)
			{
				try
				{
					parsedConnections.Add(new NodeConnection<WorkflowNode>(connectionSection, id => parsedNodesById.TryGetValue(id, out var n) ? n : null));
				}
				catch (InvalidOperationException ex)
				{
					planApi.Logger.Warning(this, $"Connection with ID {connectionSection.ConnectionID} has invalid source or destination node. This connection will be ignored. Exception details: {ex}");
				}
			}

			return parsedConnections;
		}

		/// <summary>
		/// Configures the swap behavior of <see cref="NodeGraph"/> for the workflow context: retargets the workflow-level
		/// orchestration settings after a swap. The workflow-specific swap type rules are validated against the net
		/// original-to-final transition by <see cref="WorkflowNodeGraphValidator"/> when the workflow is saved.
		/// </summary>
		private void ConfigureNodeGraphSwapHooks()
		{
			NodeGraph.SetExternalReferenceRetargeter(nodeIdMap => OrchestrationSettingsCloner.RetargetReferences(OrchestrationSettings, nodeIdMap));
		}

		private List<KeyValuePair<WorkflowNode, WorkflowNode>> ParseLinks(MediaOpsPlanApi planApi, IReadOnlyDictionary<string, WorkflowNode> parsedNodesById, ICollection<StorageWorkflow.NodeRelationshipsSection> relationships)
		{
			var parsedLinks = new List<KeyValuePair<WorkflowNode, WorkflowNode>>();
			if (relationships == null)
			{
				return parsedLinks;
			}

			foreach (var relationship in relationships)
			{
				if (!parsedNodesById.TryGetValue(relationship.ParentNodeID ?? string.Empty, out var parent) ||
					!parsedNodesById.TryGetValue(relationship.ChildNodeID ?? string.Empty, out var child))
				{
					planApi.Logger.Warning(this, $"Node relationship referencing parent '{relationship.ParentNodeID}' and child '{relationship.ChildNodeID}' has an invalid node. This link will be ignored.");
					continue;
				}

				parsedLinks.Add(new KeyValuePair<WorkflowNode, WorkflowNode>(child, parent));
			}

			return parsedLinks;
		}
	}
}
