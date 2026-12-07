namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Sections;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Extensions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow;

	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using Errors = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.Errors;
	using JobInfo = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.JobInfo;
	using Nodes = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.Nodes;

	/// <summary>
	/// Maps the <see cref="JobExposers"/> that can be selected in a partial read to the data they are read from, and
	/// converts that data the same way <see cref="Job"/> does when it parses a full DOM instance. Fields of sections
	/// that occur multiple times, of the orchestration settings and of the property settings return a list of values.
	/// </summary>
	internal sealed class JobPartialFieldMapper : DomPartialFieldMapper<Job, JobPartialReadContext>
	{
		private static readonly Dictionary<string, PartialField> FieldsByName = new Dictionary<string, PartialField>
		{
			[JobExposers.Id.fieldName] = PartialField.Scalar(x => x.Id),
			[JobExposers.Name.fieldName] = PartialField.ForString(JobInfo.JobName),
			[JobExposers.Key.fieldName] = PartialField.ForString(JobInfo.JobID),
			[JobExposers.Description.fieldName] = PartialField.ForString(JobInfo.JobDescription),
			[JobExposers.Notes.fieldName] = PartialField.ForString(JobInfo.JobNotes),
			[JobExposers.JobTypeCategoryId.fieldName] = PartialField.ForString(JobInfo.JobSource),
			[JobExposers.Start.fieldName] = PartialField.Single(x => ReadDate(x, JobInfo.JobStart) ?? default, JobInfo.JobStart),
			[JobExposers.End.fieldName] = PartialField.Single(x => ReadDate(x, JobInfo.JobEnd) ?? default, JobInfo.JobEnd),
			[JobExposers.PreRollStart.fieldName] = PartialField.Single(x => ReadDate(x, JobInfo.Preroll) ?? ReadDate(x, JobInfo.JobStart) ?? default, JobInfo.Preroll, JobInfo.JobStart),
			[JobExposers.PostRollEnd.fieldName] = PartialField.Single(x => ReadDate(x, JobInfo.Postroll) ?? ReadDate(x, JobInfo.JobEnd) ?? default, JobInfo.Postroll, JobInfo.JobEnd),
			[JobExposers.Duration.fieldName] = PartialField.Single(ReadDuration, JobInfo.JobStart, JobInfo.JobEnd),
			[JobExposers.RecurringJobId.fieldName] = PartialField.Single(ReadRecurringJobId, JobInfo.JobSeriesID),
			[JobExposers.ActionRequired.fieldName] = PartialField.Single(x => x.TryGetValue<bool>(JobInfo.ActionNeeded, out var value) && value, JobInfo.ActionNeeded),
			[JobExposers.Priority.fieldName] = PartialField.Single(ReadPriority, JobInfo.JobPriority),
			[JobExposers.State.fieldName] = PartialField.Scalar(x => ReadState(x.PartialObject)).WithSelectsStatus(),
			[JobExposers.ConfigurationState.fieldName] = PartialField.Single(ReadConfigurationState, SlcWorkflowIds.Sections.JobExecution.JobConfigurationStatus),
			[JobExposers.OrganizationId.fieldName] = PartialField.Single(x => ReadGuid(x, SlcWorkflowIds.Sections.CostingAndBilling.Organization), SlcWorkflowIds.Sections.CostingAndBilling.Organization),
			[JobExposers.OwnerId.fieldName] = PartialField.Single(x => ReadGuid(x, SlcWorkflowIds.Sections.CostingAndBilling.JobOwner), SlcWorkflowIds.Sections.CostingAndBilling.JobOwner),

			[JobExposers.HasError.fieldName] = PartialField.Scalar(x => x.GetErrors(includeMessages: false).Count > 0, Errors.ErrorCode),
			[JobExposers.Errors.Code.fieldName] = PartialField.Collection(x => x.GetErrors(includeMessages: false).Select(e => e.Key), Errors.ErrorCode),
			[JobExposers.Errors.Message.fieldName] = PartialField.Collection(x => x.GetErrors(includeMessages: true).Select(e => e.Value).Where(m => m != null), Errors.ErrorCode, Errors.ErrorMessage)
				.WithCanCombineSections(x => x.CanCombineErrorMessages()),
			[JobExposers.Resources.fieldName] = PartialField.Collection(x => x.GetResourceIds(), Nodes.NodeType, Nodes.NodeReferenceID)
				.WithCanCombineSections(x => x.CanCombineNodeReferences()),
			[JobExposers.ResourcePools.fieldName] = PartialField.Collection(x => x.GetResourcePoolIds(), Nodes.NodeType, Nodes.NodeReferenceID, Nodes.NodeParentReferenceID)
				.WithCanCombineSections(x => x.CanCombineNodeParentReferences()),
			[JobExposers.Nodes.ConfigurationState.fieldName] = PartialField.Collection(x => x.GetNodeConfigurationStates(), Nodes.NodeType, Nodes.NodeConfigurationStatus)
				.WithCanCombineSections(x => x.CanCombineNodeConfigurationStates()),

			[JobExposers.Capabilities.CapabilityId.fieldName] = Orchestration(x => x.CapabilityIds),
			[JobExposers.Capabilities.Discretes.fieldName] = Orchestration(x => x.CapabilityDiscretes),
			[JobExposers.Capacities.CapacityId.fieldName] = Orchestration(x => x.CapacityIds),
			[JobExposers.Configurations.ConfigurationId.fieldName] = Orchestration(x => x.ConfigurationIds),

			[JobExposers.Properties.PropertyId.fieldName] = Properties(x => x.PropertyIds),
		};

		private JobPartialFieldMapper()
			: base("job")
		{
		}

		public static JobPartialFieldMapper Instance { get; } = new JobPartialFieldMapper();

		protected override IReadOnlyDictionary<string, PartialField> Fields => FieldsByName;

		protected override JobPartialReadContext CreateContext(DomPartialObject domPartialObject)
		{
			return new JobPartialReadContext(domPartialObject);
		}

		protected override IReadOnlyCollection<JobPartialReadContext> LoadFullInstances(MediaOpsPlanApi planApi, IReadOnlyList<JobPartialReadContext> contexts)
		{
			var instancesById = planApi.DomHelpers.SlcWorkflowHelper.GetJobs(contexts.Select(x => x.Id).ToList())
				.ToDictionary(x => x.ID.Id);

			var loaded = new List<JobPartialReadContext>(contexts.Count);
			foreach (var context in contexts)
			{
				if (instancesById.TryGetValue(context.Id, out var instance))
				{
					context.FullInstance = instance;
					loaded.Add(context);
				}
			}

			return loaded;
		}

		private static PartialField Orchestration<TField>(Func<JobPartialReadContext.OrchestrationValues, IEnumerable<TField>> read)
		{
			return PartialField.Collection(x => read(x.Orchestration), SlcWorkflowIds.Sections.JobExecution.JobConfiguration)
				.WithLoad(LoadOrchestration);
		}

		private static PartialField Properties<TField>(Func<JobPartialReadContext, IEnumerable<TField>> read)
		{
			return PartialField.Collection(read)
				.WithLoad(LoadProperties);
		}

		// Shared non-generic loaders, so fields of different value types share one delegate and are loaded only once.
		private static void LoadOrchestration(Func<MediaOpsPlanApi> getApi, IReadOnlyList<JobPartialReadContext> contexts)
		{
			JobPartialReadContext.LoadOrchestration(getApi(), contexts);
		}

		private static void LoadProperties(Func<MediaOpsPlanApi> getApi, IReadOnlyList<JobPartialReadContext> contexts)
		{
			JobPartialReadContext.LoadProperties(getApi(), contexts);
		}

		private static TimeSpan ReadDuration(DomPartialObject partialObject)
		{
			var start = ReadDate(partialObject, JobInfo.JobStart);
			var end = ReadDate(partialObject, JobInfo.JobEnd);

			return start.HasValue && end.HasValue ? end.Value - start.Value : default;
		}

		private static DateTimeOffset? ReadDate(DomPartialObject partialObject, FieldDescriptorID descriptor)
		{
			return partialObject.TryGetValue<DateTime>(descriptor, out var value) ? (DateTimeOffset?)value : null;
		}

		private static Guid ReadRecurringJobId(DomPartialObject partialObject)
		{
			return Guid.TryParse(ReadString(partialObject, JobInfo.JobSeriesID), out var recurringJobId) ? recurringJobId : Guid.Empty;
		}

		private static JobPriority ReadPriority(DomPartialObject partialObject)
		{
			return partialObject.TryGetValue<int>(JobInfo.JobPriority, out var value)
				? EnumExtensions.MapEnum<SlcWorkflowIds.Enums.Jobpriority, JobPriority>((SlcWorkflowIds.Enums.Jobpriority)value)
				: JobPriority.Normal;
		}

		private static JobState ReadState(DomPartialObject partialObject)
		{
			if (!partialObject.TryGetValue(DomInstanceExposers.StatusId, out var statusId) || String.IsNullOrEmpty(statusId))
			{
				return default;
			}

			return EnumExtensions.MapEnum<SlcWorkflowIds.Behaviors.Job_Behavior.StatusesEnum, JobState>(SlcWorkflowIds.Behaviors.Job_Behavior.Statuses.ToEnum(statusId));
		}

		private static ConfigurationState ReadConfigurationState(DomPartialObject partialObject)
		{
			return partialObject.TryGetValue<int>(SlcWorkflowIds.Sections.JobExecution.JobConfigurationStatus, out var value)
				? EnumExtensions.MapEnum<SlcWorkflowIds.Enums.Jobconfigurationstatus, ConfigurationState>((SlcWorkflowIds.Enums.Jobconfigurationstatus)value)
				: ConfigurationState.Unknown;
		}
	}
}
