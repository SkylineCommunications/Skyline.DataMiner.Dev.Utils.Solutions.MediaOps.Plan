namespace RT_MediaOps.Plan.Workflow.RecurringJobs
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using RT_MediaOps.Plan.Extensions;
	using RT_MediaOps.Plan.Simulation;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Apps.ManagerStore.Select;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.Sections;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using Nodes = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow.SlcWorkflowIds.Sections.Nodes;

	/// <summary>
	/// Verifies that partial recurring job reads fall back to the full recurring job DOM instances when the node values
	/// returned by DOM can't be combined per node, and that these return the same values as a full read.
	/// </summary>
	[TestClass]
	public sealed class RecurringJobPartialReadSimulationTests
	{
		[TestMethod]
		public void CreatePartialRecurringJobs_SectionsThatCantBeCombined_ReadTheFullInstancesInOneBatch()
		{
			var setup = new Setup();

			// The resource node misses its resource, so DOM returns fewer references than node types.
			var missingResource = setup.CreateRecurringJob(
				new RecurringJobResourceNode(setup.Pool, setup.Resource),
				new RecurringJobResourcePoolNode(setup.OtherPool));
			setup.UpdateNodes(missingResource.Id, nodes => nodes[0].NodeReferenceID = null);

			// One of the resource nodes misses its resource pool, so DOM returns fewer parent references than resource nodes.
			var missingPool = setup.CreateRecurringJob(
				new RecurringJobResourceNode(setup.Pool, setup.Resource),
				new RecurringJobResourceNode(setup.Pool, setup.Resource),
				new RecurringJobResourcePoolNode(setup.OtherPool));
			setup.UpdateNodes(missingPool.Id, nodes => nodes[1].NodeParentReferenceID = null);

			var complete = setup.CreateRecurringJob(
				new RecurringJobResourcePoolNode(setup.OtherPool),
				new RecurringJobResourceNode(setup.Pool, setup.Resource));

			var recurringJobs = new[] { missingResource, missingPool, complete };
			var domPartialObjects = recurringJobs.Select(x => setup.CreateDomPartialObject(x.Id)).ToList();

			setup.Counter.Reset();
			var partialRecurringJobs = RecurringJobPartialFieldMapper.Instance.CreatePartialObjects(
				setup.ReadApi,
				domPartialObjects,
				new FieldExposer[] { RecurringJobExposers.Id, RecurringJobExposers.Resources, RecurringJobExposers.ResourcePools }).ToList();

			var reads = setup.Counter.RecurringJobReadFilters;
			Assert.AreEqual(1, reads.Count, "The full recurring job DOM instances were not read in a single batch.");
			StringAssert.Contains(reads[0], missingResource.Id.ToString());
			StringAssert.Contains(reads[0], missingPool.Id.ToString());
			Assert.IsFalse(reads[0].Contains(complete.Id.ToString()), "A recurring job whose node values could be combined was read in full.");

			for (int i = 0; i < recurringJobs.Length; i++)
			{
				var fullRecurringJob = setup.Api.RecurringJobs.Read(recurringJobs[i].Id);
				var partialRecurringJob = partialRecurringJobs[i];

				Assert.AreEqual(fullRecurringJob.Id, partialRecurringJob.GetValue(RecurringJobExposers.Id));
				CollectionAssert.AreEqual(fullRecurringJob.NodeGraph.Nodes.OfType<IResourceNode>().Select(x => x.ResourceId).ToList(), partialRecurringJob.GetValues(RecurringJobExposers.Resources).ToList());
				CollectionAssert.AreEqual(fullRecurringJob.NodeGraph.Nodes.Select(NodeReferences.GetResourcePoolId).Where(x => x != Guid.Empty).ToList(), partialRecurringJob.GetValues(RecurringJobExposers.ResourcePools).ToList());
			}

			CollectionAssert.AreEqual(new[] { Guid.Empty }, partialRecurringJobs[0].GetValues(RecurringJobExposers.Resources).ToList());
			CollectionAssert.AreEqual(new[] { setup.Pool.Id, setup.OtherPool.Id }, partialRecurringJobs[0].GetValues(RecurringJobExposers.ResourcePools).ToList());
			CollectionAssert.AreEqual(new[] { setup.Resource.Id, setup.Resource.Id }, partialRecurringJobs[1].GetValues(RecurringJobExposers.Resources).ToList());
			CollectionAssert.AreEqual(new[] { setup.Pool.Id, setup.OtherPool.Id }, partialRecurringJobs[1].GetValues(RecurringJobExposers.ResourcePools).ToList());
		}

		private sealed class Setup
		{
			internal Setup()
			{
				var dms = MediaOpsPlanSimulation.Create();
				var connection = dms.CreateConnection();
				Api = connection.GetMediaOpsPlanApi();
				DomHelper = new DomHelper(connection.HandleMessages, SlcWorkflowIds.ModuleId);

				Counter = new CountingConnection(dms.CreateConnection());
				ReadApi = (MediaOpsPlanApi)Counter.GetMediaOpsPlanApi();

				Pool = Api.ResourcePools.Complete(Api.ResourcePools.Create(new ResourcePool { Name = $"{Prefix}_Pool" }));
				OtherPool = Api.ResourcePools.Complete(Api.ResourcePools.Create(new ResourcePool { Name = $"{Prefix}_OtherPool" }));

				var resource = new UnmanagedResource { Name = $"{Prefix}_Resource", Concurrency = 100 };
				resource.AssignToPool(Pool);
				Resource = Api.Resources.Complete(Api.Resources.Create(resource));
			}

			internal Guid Prefix { get; } = Guid.NewGuid();

			internal IMediaOpsPlanApi Api { get; }

			internal MediaOpsPlanApi ReadApi { get; }

			internal CountingConnection Counter { get; }

			internal ResourcePool Pool { get; }

			internal ResourcePool OtherPool { get; }

			internal Resource Resource { get; }

			private DomHelper DomHelper { get; }

			internal RecurringJob CreateRecurringJob(params RecurringJobNode[] nodes)
			{
				var start = DateTime.UtcNow.RoundToNextSecond().AddHours(1);
				var recurringJob = new RecurringJob
				{
					Name = $"{Prefix}_RecurringJob_{Guid.NewGuid()}",
					Start = start,
					Duration = TimeSpan.FromHours(1),
				};
				recurringJob.Pattern.RepeatType = RepeatType.Daily;
				recurringJob.Pattern.RepeatEvery = 1;
				recurringJob.Pattern.EndDate = start.AddDays(10);

				foreach (var node in nodes)
				{
					recurringJob.NodeGraph.Add(node);
				}

				return Api.RecurringJobs.Create(recurringJob);
			}

			internal void UpdateNodes(Guid recurringJobId, Action<List<NodesSection>> update)
			{
				var instance = ReadInstance(recurringJobId);
				update(GetNodes(instance));
				DomHelper.DomInstances.Update(instance);
			}

			// Like DOM, returns the values of the selected node fields as one list per field, without the values that aren't filled in.
			internal DomPartialObject CreateDomPartialObject(Guid recurringJobId)
			{
				var nodes = GetNodes(ReadInstance(recurringJobId));

				var values = new Dictionary<string, IPartialObjectValue>
				{
					[FieldName(Nodes.NodeType)] = new PartialObjectValue<List<int>> { Value = nodes.Where(x => x.NodeType.HasValue).Select(x => (int)x.NodeType!.Value).ToList() },
					[FieldName(Nodes.NodeReferenceID)] = new PartialObjectValue<List<string>> { Value = nodes.Select(x => x.NodeReferenceID).Where(x => x != null).ToList() },
					[FieldName(Nodes.NodeParentReferenceID)] = new PartialObjectValue<List<string>> { Value = nodes.Select(x => x.NodeParentReferenceID).Where(x => x != null).ToList() },
				};

				return new DomPartialObject(new DomInstanceId(recurringJobId), values);
			}

			private static string FieldName(FieldDescriptorID descriptor)
			{
				return $"FieldValues.{descriptor.Id}";
			}

			private static List<NodesSection> GetNodes(DomInstance instance)
			{
				return instance.Sections
					.Where(x => Nodes.Id.Equals(x.SectionDefinitionID))
					.Select(x => new NodesSection(x))
					.ToList();
			}

			private DomInstance ReadInstance(Guid recurringJobId)
			{
				return DomHelper.DomInstances.Read(DomInstanceExposers.Id.Equal(recurringJobId)).Single();
			}
		}
	}
}
