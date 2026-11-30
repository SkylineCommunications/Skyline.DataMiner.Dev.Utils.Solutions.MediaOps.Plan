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
	using Nodes = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.Nodes;
	using WorkflowInfo = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.WorkflowInfo;

	/// <summary>
	/// Maps the <see cref="WorkflowExposers"/> that can be selected in a partial read to the data they are read from, and
	/// converts that data the same way <see cref="Workflow"/> does when it parses a full DOM instance. Fields of the node
	/// sections, which occur multiple times, return a list of values.
	/// </summary>
	internal sealed class WorkflowPartialFieldMapper : DomPartialFieldMapper<Workflow, WorkflowPartialReadContext>
	{
		private static readonly Dictionary<string, PartialField> FieldsByName = new Dictionary<string, PartialField>
		{
			[WorkflowExposers.Id.fieldName] = PartialField.Scalar(x => x.Id),
			[WorkflowExposers.Name.fieldName] = PartialField.ForString(WorkflowInfo.WorkflowName),
			[WorkflowExposers.Description.fieldName] = PartialField.ForString(WorkflowInfo.WorkflowDescription),
			[WorkflowExposers.Notes.fieldName] = PartialField.ForString(WorkflowInfo.WorkflowNotes),
			[WorkflowExposers.JobTypeCategoryId.fieldName] = PartialField.ForString(WorkflowInfo.JobType),
			[WorkflowExposers.Priority.fieldName] = PartialField.Single(ReadPriority, WorkflowInfo.Priority),
			[WorkflowExposers.IsFavorite.fieldName] = PartialField.Single(x => x.TryGetValue<bool>(WorkflowInfo.Favorite, out var value) && value, WorkflowInfo.Favorite),
			[WorkflowExposers.PreRoll.fieldName] = PartialField.Single(x => ReadTimeSpan(x, WorkflowInfo.Preroll), WorkflowInfo.Preroll),
			[WorkflowExposers.PostRoll.fieldName] = PartialField.Single(x => ReadTimeSpan(x, WorkflowInfo.Postroll), WorkflowInfo.Postroll),
			[WorkflowExposers.State.fieldName] = PartialField.Scalar(x => ReadState(x.PartialObject)).WithSelectsStatus(),

			[WorkflowExposers.Resources.fieldName] = PartialField.Collection(x => x.GetResourceIds(), Nodes.NodeType, Nodes.NodeReferenceID)
				.WithCanCombineSections(x => x.CanCombineNodeReferences()),
			[WorkflowExposers.ResourcePools.fieldName] = PartialField.Collection(x => x.GetResourcePoolIds(), Nodes.NodeType, Nodes.NodeReferenceID, Nodes.NodeParentReferenceID)
				.WithCanCombineSections(x => x.CanCombineNodeParentReferences()),
		};

		private WorkflowPartialFieldMapper()
			: base("workflow")
		{
		}

		public static WorkflowPartialFieldMapper Instance { get; } = new WorkflowPartialFieldMapper();

		protected override IReadOnlyDictionary<string, PartialField> Fields => FieldsByName;

		protected override WorkflowPartialReadContext CreateContext(DomPartialObject domPartialObject)
		{
			return new WorkflowPartialReadContext(domPartialObject);
		}

		protected override IReadOnlyCollection<WorkflowPartialReadContext> LoadFullInstances(MediaOpsPlanApi planApi, IReadOnlyList<WorkflowPartialReadContext> contexts)
		{
			var instancesById = planApi.DomHelpers.SlcWorkflowHelper.GetWorkflows(contexts.Select(x => x.Id).ToList())
				.ToDictionary(x => x.ID.Id);

			var loaded = new List<WorkflowPartialReadContext>(contexts.Count);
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

		private static TimeSpan ReadTimeSpan(DomPartialObject partialObject, FieldDescriptorID descriptor)
		{
			return partialObject.TryGetValue<TimeSpan>(descriptor, out var value) ? value : TimeSpan.Zero;
		}

		private static WorkflowPriority ReadPriority(DomPartialObject partialObject)
		{
			return partialObject.TryGetValue<int>(WorkflowInfo.Priority, out var value)
				? EnumExtensions.MapEnum<SlcWorkflowIds.Enums.Priority, WorkflowPriority>((SlcWorkflowIds.Enums.Priority)value)
				: WorkflowPriority.Normal;
		}

		private static WorkflowState ReadState(DomPartialObject partialObject)
		{
			if (!partialObject.TryGetValue(DomInstanceExposers.StatusId, out var statusId) || String.IsNullOrEmpty(statusId))
			{
				return default;
			}

			return EnumExtensions.MapEnum<SlcWorkflowIds.Behaviors.Workflow_Behavior.StatusesEnum, WorkflowState>(SlcWorkflowIds.Behaviors.Workflow_Behavior.Statuses.ToEnum(statusId));
		}
	}
}
