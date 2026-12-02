namespace RT_MediaOps.Plan.Workflow.Workflows
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using RT_MediaOps.Plan.Simulation;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Apps.ManagerStore.Select;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.Sections;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using Nodes = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.Nodes;
	using Nodetype = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Enums.Nodetype;

	/// <summary>
	/// Verifies that partial workflow reads whose node sections can't be combined read the full workflow DOM instances.
	/// </summary>
	[TestClass]
	public sealed class WorkflowPartialReadSimulationTests
	{
		[TestMethod]
		public void CreatePartialWorkflows_SectionsThatCantBeCombined_ReadTheFullInstancesInOneBatch()
		{
			var setup = new Setup();
			var workflows = new[] { setup.CreateWorkflow(), setup.CreateWorkflow() };

			var domPartialObjects = new[]
			{
				// The pool node has no reference, so the references can't be matched to the nodes by position.
				CreateDomPartialObject(
					workflows[0].Id,
					Fields(Nodes.NodeType, (int)Nodetype.Resource, (int)Nodetype.ResourcePool),
					Fields(Nodes.NodeReferenceID, setup.Resource.Id.ToString()),
					Fields(Nodes.NodeParentReferenceID, setup.Pool.Id.ToString())),

				// The resource node has no parent reference, so the parent references can't be matched to the nodes.
				CreateDomPartialObject(
					workflows[1].Id,
					Fields(Nodes.NodeType, (int)Nodetype.Resource, (int)Nodetype.ResourcePool),
					Fields(Nodes.NodeReferenceID, setup.Resource.Id.ToString(), setup.Pool.Id.ToString())),
			};

			setup.Counter.Reset();
			var partialWorkflows = CreatePartialWorkflows(setup, domPartialObjects);

			Assert.AreEqual(1, setup.Counter.WorkflowReads, "The full workflow DOM instances were not read in a single batch.");
			Assert.AreEqual(workflows.Length, partialWorkflows.Count);

			for (int i = 0; i < workflows.Length; i++)
			{
				var fullWorkflow = setup.Api.Workflows.Read(workflows[i].Id);

				Assert.AreEqual(fullWorkflow.Id, partialWorkflows[i].GetValue(WorkflowExposers.Id));
				CollectionAssert.AreEqual(new[] { setup.Resource.Id }, fullWorkflow.NodeGraph.Nodes.OfType<WorkflowResourceNode>().Select(x => x.ResourceId).ToList());
				CollectionAssert.AreEqual(new[] { setup.Resource.Id }, partialWorkflows[i].GetValues(WorkflowExposers.Resources).ToList());
				CollectionAssert.AreEqual(new[] { setup.Pool.Id, setup.Pool.Id }, fullWorkflow.NodeGraph.Nodes.Select(x => x is WorkflowResourceNode resourceNode ? resourceNode.ResourcePoolId : ((WorkflowResourcePoolNode)x).ResourcePoolId).ToList());
				CollectionAssert.AreEqual(new[] { setup.Pool.Id, setup.Pool.Id }, partialWorkflows[i].GetValues(WorkflowExposers.ResourcePools).ToList());
			}
		}

		[TestMethod]
		public void CreatePartialWorkflows_WorkflowDeletedBeforeTheFullInstanceIsRead_IsOmitted()
		{
			var setup = new Setup();
			var workflows = new[] { setup.CreateWorkflow(), setup.CreateWorkflow() };

			// The references can't be matched to the nodes by position, so both full workflow DOM instances are read.
			var domPartialObjects = workflows.Select(x => CreateDomPartialObject(
				x.Id,
				Fields(Nodes.NodeType, (int)Nodetype.Resource, (int)Nodetype.ResourcePool),
				Fields(Nodes.NodeReferenceID, setup.Pool.Id.ToString()),
				Fields(Nodes.NodeParentReferenceID, setup.Pool.Id.ToString()))).ToList();

			setup.Api.Workflows.Delete(workflows[0].Id);

			var partialWorkflow = CreatePartialWorkflows(setup, domPartialObjects).Single();

			Assert.AreEqual(workflows[1].Id, partialWorkflow.GetValue(WorkflowExposers.Id));
			CollectionAssert.AreEqual(new[] { setup.Resource.Id }, partialWorkflow.GetValues(WorkflowExposers.Resources).ToList());
			CollectionAssert.AreEqual(new[] { setup.Pool.Id, setup.Pool.Id }, partialWorkflow.GetValues(WorkflowExposers.ResourcePools).ToList());
		}

		private static List<Skyline.DataMiner.SDM.PartialObject<Workflow>> CreatePartialWorkflows(Setup setup, IEnumerable<DomPartialObject> domPartialObjects)
		{
			var fields = new FieldExposer[] { WorkflowExposers.Id, WorkflowExposers.Resources, WorkflowExposers.ResourcePools };
			return WorkflowPartialFieldMapper.Instance.CreatePartialObjects(setup.ReadApi, domPartialObjects.ToList(), fields).ToList();
		}

		// The DOM stores a selected field value as a list under the name of its field exposer, to support multiple sections.
		private static (string Key, IPartialObjectValue Value) Fields<T>(FieldDescriptorID descriptor, params T[] values)
		{
			return ($"FieldValues.{descriptor.Id}", new PartialObjectValue<List<T>> { Value = values.ToList() });
		}

		private static DomPartialObject CreateDomPartialObject(Guid id, params (string Key, IPartialObjectValue Value)[] values)
		{
			return new DomPartialObject(new DomInstanceId(id), values.ToDictionary(x => x.Key, x => x.Value));
		}

		private sealed class Setup
		{
			internal Setup()
			{
				var dms = MediaOpsPlanSimulation.Create();
				Api = dms.CreateConnection().GetMediaOpsPlanApi();

				Counter = new CountingConnection(dms.CreateConnection());
				ReadApi = (MediaOpsPlanApi)Counter.GetMediaOpsPlanApi();

				Pool = Api.ResourcePools.Complete(Api.ResourcePools.Create(new ResourcePool { Name = $"{Prefix}_Pool" }));
				var resource = new UnmanagedResource { Name = $"{Prefix}_Resource" };
				resource.AssignToPool(Pool);
				Resource = Api.Resources.Complete(Api.Resources.Create(resource));
			}

			internal Guid Prefix { get; } = Guid.NewGuid();

			internal IMediaOpsPlanApi Api { get; }

			internal MediaOpsPlanApi ReadApi { get; }

			internal CountingConnection Counter { get; }

			internal ResourcePool Pool { get; }

			internal Resource Resource { get; }

			internal Workflow CreateWorkflow()
			{
				var workflow = new Workflow { Name = $"{Prefix}_Workflow_{Guid.NewGuid()}" };
				workflow.NodeGraph
					.Add(new WorkflowResourceNode(Pool, Resource))
					.Add(new WorkflowResourcePoolNode(Pool));

				return Api.Workflows.Create(workflow);
			}
		}
	}
}
