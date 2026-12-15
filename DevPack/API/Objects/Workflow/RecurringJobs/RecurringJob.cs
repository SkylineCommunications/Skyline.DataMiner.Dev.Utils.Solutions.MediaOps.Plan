namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.Extensions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow;

	using StorageWorkflow = Storage.DOM.SlcWorkflow;

	/// <summary>
	/// Represents a recurring job in MediaOps Plan.
	/// </summary>
	public class RecurringJob : ApiNamedObject
	{
		private readonly HashSet<Guid> contactIds = [];

		private RecurringJobsInstance originalInstance;
		private RecurringJobsInstance updatedInstance;
		private PropertySettingsContext propertiesContext;
		private PropertySettingsScope propertySettingsScope;
		private JobRelationshipsContext jobRelationshipsContext;
		private JobRelationshipsScope jobRelationshipsScope;
		private WorkflowOrchestrationSettingsContext orchestrationSettingsContext;
		private OrchestrationSettingsHolder<WorkflowOrchestrationSettings> orchestrationSettingsHolder;

		/// <summary>
		/// Initializes a new instance of the <see cref="RecurringJob"/> class.
		/// </summary>
		public RecurringJob() : base()
		{
			IsNew = true;

			OrchestrationSettings = new WorkflowOrchestrationSettings();
			NodeGraph = new NodeGraph<RecurringJobNode>();
			ConfigureNodeGraphSwapHooks();
		}

		/// <summary>
		/// Initializes a new instance of the <see cref="RecurringJob"/> class with a specific recurring job ID.
		/// </summary>
		public RecurringJob(Guid jobId) : base(jobId)
		{
			IsNew = true;
			HasUserDefinedId = true;

			OrchestrationSettings = new WorkflowOrchestrationSettings();
			NodeGraph = new NodeGraph<RecurringJobNode>();
			ConfigureNodeGraphSwapHooks();
		}

		internal RecurringJob(MediaOpsPlanApi planApi, RecurringJobsInstance instance, ProfileParameterLookup parameters = null) : base(instance.ID.Id)
		{
			orchestrationSettingsContext = WorkflowOrchestrationSettingsContext.ForOwner(planApi, parameters, instance.JobExecution?.JobConfiguration, instance.Nodes);

			ParseInstance(planApi, instance);

			orchestrationSettingsContext.Attach(NodeGraph.Nodes);

			propertiesContext = new PropertySettingsContext(planApi, Id, NodeGraph.Nodes.Select(n => n.Id));
			foreach (var node in NodeGraph.Nodes)
			{
				node.SetPropertiesContext(propertiesContext);
			}

			jobRelationshipsContext = new JobRelationshipsContext(planApi, Id, () => Name);

			InitTracking();
		}

		/// <summary>
		/// Initializes a new instance of the <see cref="RecurringJob"/> class as a deep copy of the specified original
		/// recurring job, using the supplied identifier for the new recurring job. The resulting instance is a brand new,
		/// unsaved recurring job that shares no references with <paramref name="original"/>.
		/// </summary>
		/// <param name="original">The recurring job to duplicate.</param>
		/// <param name="id">The unique identifier of the duplicated recurring job.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="original"/> is <see langword="null"/>.</exception>
		/// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is <see cref="Guid.Empty"/>.</exception>
		internal RecurringJob(RecurringJob original, Guid id) : base(id)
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
			Start = original.Start;
			Duration = original.Duration;
			PreRollDuration = original.PreRollDuration;
			PostRollDuration = original.PostRollDuration;
			TimeZone = original.TimeZone;
			DesiredJobState = original.DesiredJobState;
			Notes = original.Notes;
			OrganizationId = original.OrganizationId;
			OwnerId = original.OwnerId;
			JobTypeCategoryId = original.JobTypeCategoryId;

			Pattern = new RecurringPattern
			{
				RepeatType = original.Pattern.RepeatType,
				RepeatEvery = original.Pattern.RepeatEvery,
				EndDate = original.Pattern.EndDate,
				WeekDays = original.Pattern.WeekDays,
			};

			foreach (var contactId in original.ContactIds)
			{
				contactIds.Add(contactId);
			}

			OrchestrationSettings = new WorkflowOrchestrationSettings();
			NodeGraph = new NodeGraph<RecurringJobNode>();
			ConfigureNodeGraphSwapHooks();

			// 1. Clone the node graph first so we have a complete original-node-id -> duplicated-node-id map
			//    before retargeting any DataReferences (orchestration settings may reference nodes).
			var nodeIdMap = NodeGraphCloner.Clone(original.NodeGraph, NodeGraph, CreateDuplicatedNode);

			var originalNodesById = original.NodeGraph.Nodes.ToDictionary(n => n.Id);
			var duplicatedNodesById = NodeGraph.Nodes.ToDictionary(n => n.Id);

			// 2. Copy the per-node orchestration settings, pairing each new node with its source recurring job node.
			foreach (var entry in nodeIdMap)
			{
				var originalNode = originalNodesById[entry.Key];
				var duplicatedNode = duplicatedNodesById[entry.Value];
				OrchestrationSettingsCloner.Clone(originalNode.OrchestrationSettings, duplicatedNode.OrchestrationSettings, nodeIdMap);
			}

			// 3. Copy the recurring job-level orchestration settings.
			OrchestrationSettingsCloner.Clone(original.OrchestrationSettings, OrchestrationSettings, nodeIdMap);

			// 4. Copy the property settings from the original recurring job (owner) and from each original node onto the
			//    corresponding new node. The property scope copies every incoming setting into an independent
			//    instance, so the duplicate never shares references with the original recurring job.
			foreach (var setting in original.CustomPropertySettings)
			{
				GetOrCreateScope().AddCustomProperty(setting);
			}

			foreach (var setting in original.PropertySettings)
			{
				GetOrCreateScope().AddProperty(setting);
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

			// 5. Copy the links as independent, unsaved relationships owned by the duplicate.
			foreach (var endpoint in original.RelationshipEndpoints)
			{
				AddRelationshipEndpoint(new JobRelationshipEndpoint(endpoint));
			}
		}

		/// <summary>
		/// Gets or sets the name of the recurring job.
		/// </summary>
		public override string Name { get; set; }

		/// <summary>
		/// Gets or sets the description of the recurring job.
		/// </summary>
		public string Description { get; set; }

		/// <summary>
		/// Gets or sets the priority of the recurring job.
		/// </summary>
		public RecurringJobPriority Priority { get; set; } = RecurringJobPriority.Normal;

		/// <summary>
		/// Gets the state of the recurring job.
		/// </summary>
		public RecurringJobState State { get; private set; } = RecurringJobState.Active;

		/// <summary>
		/// Gets the orchestration settings assigned to this recurring job.
		/// Orchestration settings are loaded lazily in a single batch together with the orchestration settings of all nodes.
		/// </summary>
		public OrchestrationSettings OrchestrationSettings
		{
			get => orchestrationSettingsHolder.Value;
			private set => orchestrationSettingsHolder = OrchestrationSettingsHolder<WorkflowOrchestrationSettings>.FromValue((WorkflowOrchestrationSettings)value);
		}

		/// <summary>
		/// Gets the node graph containing all nodes and connections that define the recurring job structure.
		/// </summary>
		public NodeGraph<RecurringJobNode> NodeGraph { get; private set; }

		/// <summary>
		/// Gets or sets the notes or additional information.
		/// </summary>
		public string Notes { get; set; }

		/// <summary>
		/// Gets the custom property settings associated with this recurring job.
		/// Property settings are loaded lazily in a single batch together with the property settings of all nodes.
		/// Values changed directly on the returned settings are saved as well.
		/// </summary>
		public IReadOnlyCollection<CustomPropertySetting> CustomPropertySettings => GetOrCreateScope().CustomPropertySettings;

		/// <summary>
		/// Gets the property settings associated with this recurring job.
		/// Property settings are loaded lazily in a single batch together with the property settings of all nodes.
		/// Values changed directly on the returned settings are saved as well.
		/// </summary>
		public IReadOnlyCollection<PropertySetting> PropertySettings => GetOrCreateScope().PropertySettings;

		/// <summary>
		/// Gets the objects this recurring job takes part in a relationship with. They are loaded lazily.
		/// Use <see cref="AddRelationshipEndpoint"/>, <see cref="SetRelationshipEndpoints"/> and <see cref="RemoveRelationshipEndpoint"/>
		/// to configure them before creating the recurring job. Details changed directly on the returned endpoints are saved as well.
		/// </summary>
		public IReadOnlyCollection<JobRelationshipEndpoint> RelationshipEndpoints => GetOrCreateRelationshipsScope().RelationshipEndpoints;

		/// <summary>
		/// Gets or sets the start time of the first job generated from this recurring job, in the time zone specified by <see cref="TimeZone"/>.
		/// </summary>
		public DateTimeOffset Start { get; set; }

		/// <summary>
		/// Gets or sets the duration of each generated job, excluding pre-roll and post-roll.
		/// </summary>
		public TimeSpan Duration { get; set; }

		/// <summary>
		/// Gets or sets the pre-roll duration of each generated job.
		/// </summary>
		public TimeSpan PreRollDuration { get; set; }

		/// <summary>
		/// Gets or sets the post-roll duration of each generated job.
		/// </summary>
		public TimeSpan PostRollDuration { get; set; }

		/// <summary>
		/// Gets or sets the time zone used when generating jobs from this recurring job.
		/// </summary>
		public TimeZoneInfo TimeZone { get; set; } = TimeZoneInfo.Utc;

		/// <summary>
		/// Gets or sets the desired state of each job generated from this recurring job.
		/// </summary>
		public DesiredJobState DesiredJobState { get; set; } = DesiredJobState.Draft;

		/// <summary>
		/// Gets the current process state of this recurring job.
		/// </summary>
		public RecurringJobProcessState ProcessState { get; private set; } = RecurringJobProcessState.NA;

		/// <summary>
		/// Gets or sets the recurring pattern that defines when jobs are generated from this recurring job.
		/// </summary>
		public RecurringPattern Pattern { get; private set; } = new RecurringPattern();

		/// <summary>
		/// Gets or sets the ID of the organization associated with the recurring job.
		/// </summary>
		public Guid OrganizationId { get; set; }

		/// <summary>
		/// Gets or sets the ID of the owner of the recurring job.
		/// </summary>
		public Guid OwnerId { get; set; }

		/// <summary>
		/// Gets the collection of contact IDs associated with the recurring job.
		/// </summary>
		public IReadOnlyCollection<Guid> ContactIds => contactIds;

		/// <summary>
		/// Gets the configuration state of the <see cref="OrchestrationSettings"/> of the recurring job itself. The orchestration settings
		/// of the nodes of the recurring job are not taken into account: those are exposed by <see cref="RecurringJobNode.ConfigurationState"/>.
		/// This property is set by the system and cannot be modified directly.
		/// </summary>
		/// <remarks>
		/// This value does not depict the actual state of the recurring job: it is only recalculated and stored when the recurring job is created or updated.
		/// </remarks>
		public ConfigurationState ConfigurationState { get; internal set; }

		/// <summary>
		/// Gets or sets the unique identifier of the associated recurring job type.
		/// </summary>
		public string JobTypeCategoryId { get; set; }

		internal RecurringJobsInstance OriginalInstance => originalInstance;

		internal PropertySettingsScope PropertySettingsScope => propertySettingsScope;

		internal PropertySettingsContext PropertySettingsContext => propertiesContext;

		internal JobRelationshipsScope JobRelationshipsScope => jobRelationshipsScope;

		internal JobRelationshipsContext JobRelationshipsContext => jobRelationshipsContext;

		// Orchestration settings are stored outside the recurring job instance, so they are not covered by the hash-based tracking.
		internal override bool HasChanges => base.HasChanges
			|| (!IsNew && (orchestrationSettingsHolder.HasChanges || NodeGraph.Nodes.Any(x => x.HasOrchestrationSettingChanges)));

		/// <summary>
		/// Reads the orchestration settings of the specified recurring jobs and their nodes that were not read yet, using a
		/// single call for all of them.
		/// </summary>
		/// <param name="recurringJobs">The recurring jobs.</param>
		internal static void LoadOrchestrationSettings(IEnumerable<RecurringJob> recurringJobs)
		{
			if (recurringJobs == null)
			{
				throw new ArgumentNullException(nameof(recurringJobs));
			}

			WorkflowOrchestrationSettingsContext.LoadAll(recurringJobs.Where(x => x != null).Select(x => x.orchestrationSettingsContext));
		}

		/// <summary>
		/// Parses the specified recurring job instances. The orchestration settings are not read: they are read lazily per
		/// recurring job, while the profile parameters they refer to are shared by all parsed recurring jobs.
		/// </summary>
		/// <param name="planApi">The API used to read the referenced data.</param>
		/// <param name="instances">The recurring job instances to parse.</param>
		/// <returns>The parsed recurring jobs.</returns>
		internal static List<RecurringJob> Parse(MediaOpsPlanApi planApi, IEnumerable<RecurringJobsInstance> instances)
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
			return instances.Select(x => new RecurringJob(planApi, x, parameters)).ToList();
		}

		/// <summary>
		/// Creates a new recurring job based on the specified job.
		/// </summary>
		/// <param name="job">The job to copy.</param>
		/// <returns>A new recurring job containing the job configuration.</returns>
		/// <exception cref="ArgumentNullException">
		/// Thrown when <paramref name="job"/> is <see langword="null"/>.
		/// </exception>
		public static RecurringJob FromJob(Job job)
		{
			if (job == null)
			{
				throw new ArgumentNullException(nameof(job));
			}

			var recurringJob = new RecurringJob
			{
				Name = job.Name,
				Description = job.Description,
				Notes = job.Notes,
				Start = job.Start,
				Duration = job.End - job.Start,
				PreRollDuration = job.PreRollDuration,
				PostRollDuration = job.PostRollDuration,
				Priority = EnumExtensions.MapEnum<JobPriority, RecurringJobPriority>(job.Priority),
				OrganizationId = job.OrganizationId,
				OwnerId = job.OwnerId,
				JobTypeCategoryId = job.JobTypeCategoryId,
			};

			foreach (var contactId in job.ContactIds)
			{
				recurringJob.AddContact(contactId);
			}

			// Clone the graph first to establish the job-node-to-recurring-node ID mapping.
			var nodeIdMap = NodeGraphCloner.Clone(
				job.NodeGraph,
				recurringJob.NodeGraph,
				CreateRecurringJobNode);

			var jobNodesById = job.NodeGraph.Nodes.ToDictionary(node => node.Id);
			var recurringNodesById = recurringJob.NodeGraph.Nodes.ToDictionary(node => node.Id);

			// Clone node-level orchestration settings.
			foreach (var entry in nodeIdMap)
			{
				var jobNode = jobNodesById[entry.Key];
				var recurringNode = recurringNodesById[entry.Value];

				OrchestrationSettingsCloner.Clone(
					jobNode.OrchestrationSettings,
					recurringNode.OrchestrationSettings,
					nodeIdMap);
			}

			// Clone job-level orchestration settings.
			OrchestrationSettingsCloner.Clone(
				job.OrchestrationSettings,
				recurringJob.OrchestrationSettings,
				nodeIdMap);

			// Clone job-level property settings.
			foreach (var setting in job.CustomPropertySettings)
			{
				recurringJob.GetOrCreateScope().AddCustomProperty(setting);
			}

			foreach (var setting in job.PropertySettings)
			{
				recurringJob.GetOrCreateScope().AddProperty(setting);
			}

			// Clone node-level property settings.
			foreach (var entry in nodeIdMap)
			{
				var jobNode = jobNodesById[entry.Key];
				var recurringNode = recurringNodesById[entry.Value];

				foreach (var setting in jobNode.CustomPropertySettings)
				{
					recurringNode.AddCustomProperty(setting);
				}

				foreach (var setting in jobNode.PropertySettings)
				{
					recurringNode.AddProperty(setting);
				}
			}

			foreach (var endpoint in job.RelationshipEndpoints)
			{
				recurringJob.AddRelationshipEndpoint(new JobRelationshipEndpoint(endpoint));
			}

			return recurringJob;
		}

		private static RecurringJobNode CreateRecurringJobNode(JobNode jobNode)
		{
			return jobNode switch
			{
				JobResourceNode resourceNode => new RecurringJobResourceNode(
					resourceNode.ResourcePoolId,
					resourceNode.ResourceId)
				{
					Alias = resourceNode.Alias,
					IconImage = resourceNode.IconImage,
				},
				JobResourcePoolNode resourcePoolNode => new RecurringJobResourcePoolNode(
					resourcePoolNode.ResourcePoolId)
				{
					Alias = resourcePoolNode.Alias,
					IconImage = resourcePoolNode.IconImage,
				},
				_ => null,
			};
		}

		/// <summary>
		/// Produces the <see cref="RecurringJobNode"/> that should replace the given source <see cref="RecurringJobNode"/>
		/// inside the duplicated graph. The generic cloning and reference retargeting is performed by
		/// <see cref="NodeGraphCloner"/> and <see cref="OrchestrationSettingsCloner"/>.
		/// </summary>
		private static RecurringJobNode CreateDuplicatedNode(RecurringJobNode source)
		{
			return source switch
			{
				RecurringJobResourceNode resourceNode => new RecurringJobResourceNode(
					resourceNode.ResourcePoolId,
					resourceNode.ResourceId)
				{
					Alias = resourceNode.Alias,
					IconImage = resourceNode.IconImage,
				},
				RecurringJobResourcePoolNode resourcePoolNode => new RecurringJobResourcePoolNode(
					resourcePoolNode.ResourcePoolId)
				{
					Alias = resourcePoolNode.Alias,
					IconImage = resourcePoolNode.IconImage,
				},
				_ => null,
			};
		}

		/// <summary>
		/// Creates a duplicate of this recurring job with a newly generated identifier. The duplicate is a brand new,
		/// unsaved recurring job instance without any ties to the original: all properties, orchestration settings,
		/// nodes, connections, links and property settings are deep copied.
		/// </summary>
		/// <returns>A new <see cref="RecurringJob"/> instance that is a deep copy of the current recurring job.</returns>
		public RecurringJob Duplicate()
		{
			return new RecurringJob(this, Guid.NewGuid());
		}

		/// <summary>
		/// Creates a duplicate of this recurring job with the specified identifier. The duplicate is a brand new,
		/// unsaved recurring job instance without any ties to the original: all properties, orchestration settings,
		/// nodes, connections, links and property settings are deep copied.
		/// </summary>
		/// <param name="id">The unique identifier of the duplicated recurring job.</param>
		/// <returns>A new <see cref="RecurringJob"/> instance that is a deep copy of the current recurring job.</returns>
		/// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is <see cref="Guid.Empty"/>.</exception>
		public RecurringJob Duplicate(Guid id)
		{
			return new RecurringJob(this, id);
		}

		/// <summary>
		/// Adds a custom property setting to this recurring job.
		/// </summary>
		/// <param name="setting">The custom property setting to add.</param>
		/// <returns>The current <see cref="RecurringJob"/> instance.</returns>
		public RecurringJob AddCustomProperty(CustomPropertySetting setting)
		{
			GetOrCreateScope().AddCustomProperty(setting);
			return this;
		}

		/// <summary>
		/// Replaces the entire collection of custom property settings associated with this recurring job with the specified settings.
		/// </summary>
		/// <param name="settings">The custom property settings that should replace the current collection.</param>
		/// <returns>The current <see cref="RecurringJob"/> instance.</returns>
		public RecurringJob SetCustomProperties(IEnumerable<CustomPropertySetting> settings)
		{
			GetOrCreateScope().SetCustomProperties(settings);
			return this;
		}

		/// <summary>
		/// Removes the specified custom property setting from this recurring job.
		/// </summary>
		/// <param name="setting">The custom property setting to remove.</param>
		/// <returns>The current <see cref="RecurringJob"/> instance.</returns>
		public RecurringJob RemoveCustomProperty(CustomPropertySetting setting)
		{
			GetOrCreateScope().RemoveCustomProperty(setting);
			return this;
		}

		/// <summary>
		/// Adds a property setting to this recurring job.
		/// </summary>
		/// <param name="setting">The property setting to add.</param>
		/// <returns>The current <see cref="RecurringJob"/> instance.</returns>
		public RecurringJob AddProperty(PropertySetting setting)
		{
			GetOrCreateScope().AddProperty(setting);
			return this;
		}

		/// <summary>
		/// Replaces the entire collection of property settings associated with this recurring job with the specified settings.
		/// </summary>
		/// <param name="settings">The property settings that should replace the current collection.</param>
		/// <returns>The current <see cref="RecurringJob"/> instance.</returns>
		public RecurringJob SetProperties(IEnumerable<PropertySetting> settings)
		{
			GetOrCreateScope().SetProperties(settings);
			return this;
		}

		/// <summary>
		/// Removes the specified property setting from this recurring job.
		/// </summary>
		/// <param name="setting">The property setting to remove.</param>
		/// <returns>The current <see cref="RecurringJob"/> instance.</returns>
		public RecurringJob RemoveProperty(PropertySetting setting)
		{
			GetOrCreateScope().RemoveProperty(setting);
			return this;
		}

		/// <summary>
		/// Adds a contact to the recurring job.
		/// </summary>
		/// <param name="contactId">The unique identifier of the contact to add.</param>
		/// <returns>The current <see cref="RecurringJob"/> instance.</returns>
		/// <exception cref="ArgumentException">Thrown when <paramref name="contactId"/> is <see cref="Guid.Empty"/>.</exception>
		public RecurringJob AddContact(Guid contactId)
		{
			if (contactId == Guid.Empty)
			{
				throw new ArgumentException(nameof(contactId));
			}

			contactIds.Add(contactId);
			return this;
		}

		/// <summary>
		/// Removes a contact from the recurring job.
		/// </summary>
		/// <param name="contactId">The unique identifier of the contact to remove.</param>
		/// <returns>The current <see cref="RecurringJob"/> instance.</returns>
		/// <exception cref="ArgumentException">Thrown when <paramref name="contactId"/> is <see cref="Guid.Empty"/>.</exception>
		public RecurringJob RemoveContact(Guid contactId)
		{
			if (contactId == Guid.Empty)
			{
				throw new ArgumentException(nameof(contactId));
			}

			contactIds.Remove(contactId);
			return this;
		}

		/// <summary>
		/// Relates an object to this recurring job. When it already relates to that object, its name and URL are updated instead.
		/// </summary>
		/// <param name="endpoint">The object to relate to this recurring job.</param>
		/// <returns>The current <see cref="RecurringJob"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="endpoint"/> is <see langword="null"/>.</exception>
		public RecurringJob AddRelationshipEndpoint(JobRelationshipEndpoint endpoint)
		{
			GetOrCreateRelationshipsScope().AddRelationshipEndpoint(endpoint);
			return this;
		}

		/// <summary>
		/// Replaces every object this recurring job relates to with the specified ones.
		/// </summary>
		/// <param name="endpoints">The objects that should replace the current collection.</param>
		/// <returns>The current <see cref="RecurringJob"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="endpoints"/> is <see langword="null"/>.</exception>
		public RecurringJob SetRelationshipEndpoints(IEnumerable<JobRelationshipEndpoint> endpoints)
		{
			GetOrCreateRelationshipsScope().SetRelationshipEndpoints(endpoints);
			return this;
		}

		/// <summary>
		/// Removes the relationship between this recurring job and the object described by the specified endpoint.
		/// </summary>
		/// <param name="endpoint">The object to stop relating to this recurring job.</param>
		/// <returns>The current <see cref="RecurringJob"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="endpoint"/> is <see langword="null"/>.</exception>
		public RecurringJob RemoveRelationshipEndpoint(JobRelationshipEndpoint endpoint)
		{
			GetOrCreateRelationshipsScope().RemoveRelationshipEndpoint(endpoint);
			return this;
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
				hash = (hash * 23) + orchestrationSettingsHolder.GetOwnerHashCode();
				hash = (hash * 23) + (NodeGraph != null ? NodeGraph.GetHashCode() : 0);
				hash = (hash * 23) + Duration.GetHashCode();
				hash = (hash * 23) + PreRollDuration.GetHashCode();
				hash = (hash * 23) + PostRollDuration.GetHashCode();
				hash = (hash * 23) + (TimeZone != null ? TimeZone.GetHashCode() : 0);
				hash = (hash * 23) + DesiredJobState.GetHashCode();
				hash = (hash * 23) + ProcessState.GetHashCode();
				hash = (hash * 23) + State.GetHashCode();
				hash = (hash * 23) + (Pattern != null ? Pattern.GetHashCode() : 0);
				hash = (hash * 23) + OrganizationId.GetHashCode();
				hash = (hash * 23) + OwnerId.GetHashCode();
				hash = (hash * 23) + (JobTypeCategoryId != null ? JobTypeCategoryId.GetHashCode() : 0);
				hash = (hash * 23) + (Notes != null ? Notes.GetHashCode() : 0);

				foreach (var contactId in contactIds.OrderBy(x => x).ToArray())
				{
					hash = (hash * 23) + contactId.GetHashCode();
				}

				return hash;
			}
		}

		/// <summary>
		/// Determines whether the specified object is equal to the current recurring job instance.
		/// </summary>
		/// <param name="obj">The object to compare with the current recurring job instance.</param>
		/// <returns>true if the specified object is a recurring job and has the same values for all properties as the current
		/// instance; otherwise, false.</returns>
		public override bool Equals(object obj)
		{
			if (obj is not RecurringJob other)
			{
				return false;
			}

			return Id == other.Id
				&& Name == other.Name
				&& Description == other.Description
				&& Priority == other.Priority
				&& Duration == other.Duration
				&& PreRollDuration == other.PreRollDuration
				&& PostRollDuration == other.PostRollDuration
				&& Equals(OrchestrationSettings, other.OrchestrationSettings)
				&& Equals(NodeGraph, other.NodeGraph)
				&& Equals(TimeZone, other.TimeZone)
				&& DesiredJobState == other.DesiredJobState
				&& ProcessState == other.ProcessState
				&& State == other.State
				&& Equals(Pattern, other.Pattern)
				&& OrganizationId == other.OrganizationId
				&& OwnerId == other.OwnerId
				&& JobTypeCategoryId == other.JobTypeCategoryId
				&& Notes == other.Notes
				&& contactIds.SetEquals(other.contactIds);
		}

		private PropertySettingsScope GetOrCreateScope()
			=> propertySettingsScope ??= EnsureContext().CreateOwnerScope();

		private JobRelationshipsScope GetOrCreateRelationshipsScope()
			=> jobRelationshipsScope ??= EnsureRelationshipsContext().CreateOwnerScope();

		internal JobRelationshipsContext EnsureRelationshipsContext()
		{
			// New, unsaved recurring job: a null planApi is fine because the lazy load can only return empty results.
			return jobRelationshipsContext ??= new JobRelationshipsContext(null, Id, () => Name);
		}

		internal PropertySettingsContext EnsureContext()
		{
			if (propertiesContext == null)
			{
				// New, unsaved recurring job: no backend data to load. A null planApi is fine because the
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

		private void ParseInstance(MediaOpsPlanApi planApi, RecurringJobsInstance instance)
		{
			this.originalInstance = instance ?? throw new ArgumentNullException(nameof(instance));

			Name = instance.JobInfo.JobName;
			Description = instance.JobInfo.JobDescription;
			Notes = instance.JobInfo.JobNotes;
			Start = instance.JobInfo.JobStart.Value;
			Duration = instance.RecurringInfo.Duration ?? TimeSpan.Zero;
			State = EnumExtensions.MapEnum<SlcWorkflowIds.Behaviors.Recurringjob_Behavior.StatusesEnum, RecurringJobState>(instance.Status);

			// Reusing JobSource field to store the job type category ID to be backwards compatible with existing implementations.
			JobTypeCategoryId = instance.JobInfo.JobSource;

			PreRollDuration = instance.JobInfo.JobStart.HasValue && instance.JobInfo.Preroll.HasValue
				? instance.JobInfo.JobStart.Value - instance.JobInfo.Preroll.Value
				: TimeSpan.Zero;

			PostRollDuration = instance.JobInfo.JobEnd.HasValue && instance.JobInfo.Postroll.HasValue
				? instance.JobInfo.Postroll.Value - instance.JobInfo.JobEnd.Value
				: TimeSpan.Zero;

			var timeZoneString = Convert.ToString(instance.RecurringInfo.TimeZone);
			TimeZone = string.IsNullOrEmpty(timeZoneString)
				? TimeZoneInfo.Utc
				: TimeZoneInfo.FromSerializedString(timeZoneString);

			var patternJson = instance.RecurringInfo.RecurringPattern;
			Pattern = string.IsNullOrEmpty(patternJson)
				? new RecurringPattern()
				: RecurringPattern.Deserialize(patternJson);

			ProcessState = (instance.RecurringInfo.ProcessStatus ?? SlcWorkflowIds.Enums.Processstatus.NA).MapEnum<SlcWorkflowIds.Enums.Processstatus, RecurringJobProcessState>();
			DesiredJobState = (instance.RecurringInfo.DesiredJobStatus ?? SlcWorkflowIds.Enums.Desiredjobstatus.Draft).MapEnum<SlcWorkflowIds.Enums.Desiredjobstatus, DesiredJobState>();

			ConfigurationState = instance.JobExecution.JobConfigurationStatus.HasValue
				? EnumExtensions.MapEnum<SlcWorkflowIds.Enums.Jobconfigurationstatus, ConfigurationState>(instance.JobExecution.JobConfigurationStatus.Value)
				: ConfigurationState.Unknown;

			orchestrationSettingsHolder = orchestrationSettingsContext.CreateHolder(instance.JobExecution.JobConfiguration);

			ParseNodesAndConnections(planApi, instance.Nodes, instance.Connections, instance.NodeRelationships, instance.NodeGroups);
		}

		private void ParseNodesAndConnections(MediaOpsPlanApi planApi, ICollection<StorageWorkflow.NodesSection> nodes, ICollection<StorageWorkflow.ConnectionsSection> connections, ICollection<StorageWorkflow.NodeRelationshipsSection> relationships, ICollection<StorageWorkflow.NodeGroupsSection> nodeGroups)
		{
			if (nodes == null || nodes.Count == 0)
			{
				NodeGraph = new NodeGraph<RecurringJobNode>();
				ConfigureNodeGraphSwapHooks();
				ParseGroups(planApi, new Dictionary<string, RecurringJobNode>(), nodeGroups);
				return;
			}

			var parsedNodesById = ParseNodes(planApi, nodes);
			var parsedConnections = ParseConnections(planApi, parsedNodesById, connections);
			var parsedLinks = ParseLinks(planApi, parsedNodesById, relationships);

			NodeGraph = new NodeGraph<RecurringJobNode>(parsedNodesById.Values, parsedConnections, parsedLinks);
			ConfigureNodeGraphSwapHooks();

			ParseGroups(planApi, parsedNodesById, nodeGroups);
		}

		private void ParseGroups(MediaOpsPlanApi planApi, IReadOnlyDictionary<string, RecurringJobNode> parsedNodesById, ICollection<StorageWorkflow.NodeGroupsSection> nodeGroups)
		{
			NodeGraph.AddGroups(
				nodeGroups,
				nodeId => parsedNodesById.TryGetValue(nodeId, out var node) ? node : null,
				message => planApi.Logger.Warning(this, message));
		}

		private Dictionary<string, RecurringJobNode> ParseNodes(MediaOpsPlanApi planApi, ICollection<StorageWorkflow.NodesSection> nodes)
		{
			var parsedNodesById = new Dictionary<string, RecurringJobNode>();
			foreach (var nodeSection in nodes)
			{
				var node = CreateNode(planApi, nodeSection);
				if (node == null)
				{
					continue;
				}

				parsedNodesById.Add(node.Id, node);
			}

			return parsedNodesById;
		}

		private RecurringJobNode CreateNode(MediaOpsPlanApi planApi, StorageWorkflow.NodesSection nodeSection)
		{
			switch (nodeSection.NodeType.Value)
			{
				case StorageWorkflow.SlcWorkflowIds.Enums.Nodetype.Resource:
					return new RecurringJobResourceNode(planApi, nodeSection);
				case StorageWorkflow.SlcWorkflowIds.Enums.Nodetype.ResourcePool:
					return new RecurringJobResourcePoolNode(planApi, nodeSection);
				default:
					planApi.Logger.Warning(this, $"Node with ID {nodeSection.NodeID} has unsupported node type {nodeSection.NodeType.Value}. This node will be ignored.");
					return null;
			}
		}

		private List<NodeConnection<RecurringJobNode>> ParseConnections(MediaOpsPlanApi planApi, IReadOnlyDictionary<string, RecurringJobNode> parsedNodesById, ICollection<StorageWorkflow.ConnectionsSection> connections)
		{
			var parsedConnections = new List<NodeConnection<RecurringJobNode>>();
			if (connections == null)
			{
				return parsedConnections;
			}

			foreach (var connectionSection in connections)
			{
				try
				{
					parsedConnections.Add(new NodeConnection<RecurringJobNode>(connectionSection, id => parsedNodesById.TryGetValue(id, out var n) ? n : null));
				}
				catch (InvalidOperationException ex)
				{
					planApi.Logger.Warning(this, $"Connection with ID {connectionSection.ConnectionID} has invalid source or destination node. This connection will be ignored. Exception details: {ex}");
				}
			}

			return parsedConnections;
		}

		private List<KeyValuePair<RecurringJobNode, RecurringJobNode>> ParseLinks(MediaOpsPlanApi planApi, IReadOnlyDictionary<string, RecurringJobNode> parsedNodesById, ICollection<StorageWorkflow.NodeRelationshipsSection> relationships)
		{
			var parsedLinks = new List<KeyValuePair<RecurringJobNode, RecurringJobNode>>();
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

				parsedLinks.Add(new KeyValuePair<RecurringJobNode, RecurringJobNode>(child, parent));
			}

			return parsedLinks;
		}

		/// <summary>
		/// Configures the swap behavior of <see cref="NodeGraph"/> for the recurring job context: retargets the
		/// job-level orchestration settings after a swap so any node-scoped <see cref="DataReference"/> instances
		/// continue to point at the correct node after the swap.
		/// </summary>
		private void ConfigureNodeGraphSwapHooks()
		{
			NodeGraph.SetExternalReferenceRetargeter(nodeIdMap => OrchestrationSettingsCloner.RetargetReferences(OrchestrationSettings, nodeIdMap));
		}

		internal RecurringJobsInstance GetInstanceWithChanges()
		{
			if (updatedInstance == null)
			{
				updatedInstance = IsNew ? new RecurringJobsInstance(Id) : originalInstance.Clone();
			}

			updatedInstance.JobInfo.JobName = Name;
			updatedInstance.JobInfo.JobDescription = Description;
			updatedInstance.JobInfo.JobNotes = Notes;

			updatedInstance.JobInfo.JobStart = Start.UtcDateTime;
			updatedInstance.JobInfo.JobEnd = Start.Add(Duration).UtcDateTime;
			updatedInstance.JobInfo.JobDuration = Duration;
			updatedInstance.JobInfo.Preroll = Start.Subtract(PreRollDuration).UtcDateTime;
			updatedInstance.JobInfo.Postroll = Start.Add(Duration).Add(PostRollDuration).UtcDateTime;

			updatedInstance.RecurringInfo.Duration = Duration;
			updatedInstance.RecurringInfo.ProcessStatus = ProcessState.MapEnum<RecurringJobProcessState, SlcWorkflowIds.Enums.Processstatus>();
			updatedInstance.RecurringInfo.DesiredJobStatus = DesiredJobState.MapEnum<DesiredJobState, SlcWorkflowIds.Enums.Desiredjobstatus>();
			updatedInstance.RecurringInfo.TimeZone = TimeZone.ToSerializedString();
			updatedInstance.RecurringInfo.RecurringPattern = Pattern.Serialize();

			// Reusing JobSource field to store CategoryId to be backwards compatible with existing implementations.
			updatedInstance.JobInfo.JobSource = JobTypeCategoryId;

			updatedInstance.JobExecution.JobConfiguration = orchestrationSettingsHolder.ReferenceId;

			updatedInstance.JobExecution.JobConfigurationStatus = EnumExtensions.TryMapEnum<ConfigurationState, SlcWorkflowIds.Enums.Jobconfigurationstatus>(ConfigurationState, out var storedConfigurationState)
				? storedConfigurationState
				: (SlcWorkflowIds.Enums.Jobconfigurationstatus?)null;

			updatedInstance.JobInfo.JobPriority = Priority.MapEnum<RecurringJobPriority, SlcWorkflowIds.Enums.Jobpriority>();

			updatedInstance.CostingAndBilling.Organization = OrganizationId != Guid.Empty ? OrganizationId : null;
			updatedInstance.CostingAndBilling.JobOwner = OwnerId != Guid.Empty ? OwnerId : null;

			updatedInstance.CostingAndBilling.AdditionalContacts.Clear();
			foreach (var contactId in ContactIds)
			{
				updatedInstance.CostingAndBilling.AdditionalContacts.Add(contactId);
			}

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
				updatedInstance.NodeGroups.Add(group.ToSection());
			}

			return updatedInstance;
		}
	}
}
