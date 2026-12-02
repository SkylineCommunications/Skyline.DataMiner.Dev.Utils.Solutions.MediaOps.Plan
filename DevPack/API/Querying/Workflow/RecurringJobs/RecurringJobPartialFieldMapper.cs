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
	using JobInfo = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.JobInfo;
	using Nodes = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.Nodes;
	using RecurringInfo = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.RecurringInfo;

	/// <summary>
	/// Maps the <see cref="RecurringJobExposers"/> that can be selected in a partial read to the data they are read from,
	/// and converts that data the same way <see cref="RecurringJob"/> does when it parses a full DOM instance. Fields of
	/// sections that occur multiple times (the nodes) return a list of values.
	/// </summary>
	internal sealed class RecurringJobPartialFieldMapper : DomPartialFieldMapper<RecurringJob, RecurringJobPartialReadContext>
	{
		private static readonly Dictionary<string, PartialField> FieldsByName = new Dictionary<string, PartialField>
		{
			[RecurringJobExposers.Id.fieldName] = PartialField.Scalar(x => x.Id),
			[RecurringJobExposers.Name.fieldName] = PartialField.ForString(JobInfo.JobName),
			[RecurringJobExposers.Description.fieldName] = PartialField.ForString(JobInfo.JobDescription),
			[RecurringJobExposers.Notes.fieldName] = PartialField.ForString(JobInfo.JobNotes),
			[RecurringJobExposers.JobTypeCategoryId.fieldName] = PartialField.ForString(JobInfo.JobSource),
			[RecurringJobExposers.Start.fieldName] = PartialField.Single(x => ReadDate(x, JobInfo.JobStart) ?? default, JobInfo.JobStart),
			[RecurringJobExposers.Duration.fieldName] = PartialField.Single(x => x.TryGetValue<TimeSpan>(RecurringInfo.Duration, out var value) ? value : TimeSpan.Zero, RecurringInfo.Duration),
			[RecurringJobExposers.DesiredJobState.fieldName] = PartialField.Single(ReadDesiredJobState, RecurringInfo.DesiredJobStatus),

			// RecurringJob doesn't parse these values from its DOM instance, so a full read always returns their defaults.
			[RecurringJobExposers.Priority.fieldName] = PartialField.Scalar(_ => RecurringJobPriority.Normal),
			[RecurringJobExposers.OrganizationId.fieldName] = PartialField.Scalar(_ => Guid.Empty),
			[RecurringJobExposers.OwnerId.fieldName] = PartialField.Scalar(_ => Guid.Empty),

			[RecurringJobExposers.Pattern.EndDate.fieldName] = PartialField.Single(ReadPatternEndDate, RecurringInfo.RecurringPattern),

			[RecurringJobExposers.Resources.fieldName] = PartialField.Collection(x => x.GetResourceIds(), Nodes.NodeType, Nodes.NodeReferenceID)
				.WithCanCombineSections(x => x.CanCombineNodeReferences()),
			[RecurringJobExposers.ResourcePools.fieldName] = PartialField.Collection(x => x.GetResourcePoolIds(), Nodes.NodeType, Nodes.NodeReferenceID, Nodes.NodeParentReferenceID)
				.WithCanCombineSections(x => x.CanCombineNodeParentReferences()),
		};

		private RecurringJobPartialFieldMapper()
			: base("recurring job")
		{
		}

		public static RecurringJobPartialFieldMapper Instance { get; } = new RecurringJobPartialFieldMapper();

		protected override IReadOnlyDictionary<string, PartialField> Fields => FieldsByName;

		protected override RecurringJobPartialReadContext CreateContext(DomPartialObject domPartialObject)
		{
			return new RecurringJobPartialReadContext(domPartialObject);
		}

		protected override IReadOnlyCollection<RecurringJobPartialReadContext> LoadFullInstances(MediaOpsPlanApi planApi, IReadOnlyList<RecurringJobPartialReadContext> contexts)
		{
			var instancesById = planApi.DomHelpers.SlcWorkflowHelper.GetRecurringJobs(contexts.Select(x => x.Id).ToList())
				.ToDictionary(x => x.ID.Id);

			var loaded = new List<RecurringJobPartialReadContext>(contexts.Count);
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

		private static DateTimeOffset? ReadDate(DomPartialObject partialObject, FieldDescriptorID descriptor)
		{
			return partialObject.TryGetValue<DateTime>(descriptor, out var value) ? (DateTimeOffset?)value : null;
		}

		private static DesiredJobState ReadDesiredJobState(DomPartialObject partialObject)
		{
			var status = partialObject.TryGetValue<int>(RecurringInfo.DesiredJobStatus, out var value)
				? (SlcWorkflowIds.Enums.Desiredjobstatus)value
				: SlcWorkflowIds.Enums.Desiredjobstatus.Draft;

			return status.MapEnum<SlcWorkflowIds.Enums.Desiredjobstatus, DesiredJobState>();
		}

		private static DateTimeOffset ReadPatternEndDate(DomPartialObject partialObject)
		{
			var patternJson = ReadString(partialObject, RecurringInfo.RecurringPattern);
			var pattern = String.IsNullOrEmpty(patternJson) ? new RecurringPattern() : RecurringPattern.Deserialize(patternJson);

			return pattern != null ? pattern.EndDate : default;
		}
	}
}
