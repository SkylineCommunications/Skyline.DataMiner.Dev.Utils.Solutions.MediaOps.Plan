namespace RT_MediaOps.Plan.Workflow.Jobs
{
	using System;
	using System.Linq;

	using Microsoft.VisualStudio.TestTools.UnitTesting;

	using RT_MediaOps.Plan.Extensions;
	using RT_MediaOps.Plan.Simulation;

	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	using PlanResource = Skyline.DataMiner.Solutions.MediaOps.Plan.API.Resource;
	using ResourcePool = Skyline.DataMiner.Solutions.MediaOps.Plan.API.ResourcePool;

	/// <summary>
	/// Simulation-backed tests for the job validation of the element that is linked to a resource: a paused, stopped, errored
	/// or deleted element must be reported on the job and flag the resource node, so upcoming jobs show it before they start.
	/// </summary>
	[TestClass]
	public sealed class ResourceElementAvailabilitySimulationTests
	{
		private const string ProtocolName = "Element Availability Protocol";

		[DataTestMethod]
		[DataRow(ElementState.Paused)]
		[DataRow(ElementState.Stopped)]
		[DataRow(ElementState.Error)]
		public void Validate_LinkedElementNotActive_ReportsErrorAndFlagsNode(ElementState state)
		{
			var setup = new TestSetup();
			var element = setup.AddElement("Encoder element");
			var job = setup.CreateJob(setup.CreateElementResource("Encoder", element));

			element.State = state;
			var result = setup.Api.Jobs.Validate([job]).Single();

			var error = result.Errors.Single(x => x.Code == ResourceElementUnavailableJobValidationError.ErrorCode);
			Assert.AreEqual($"Resources linked to an unavailable element: 'Encoder' (element 'Encoder element' is {state}).", error.Message);
			CollectionAssert.AreEqual(new[] { job.NodeGraph.Nodes.Single().Id }, result.ElementUnavailableNodeIds.ToArray());

			Assert.IsTrue(result.SyncToJob());
			Assert.IsTrue(result.Job.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError);
		}

		[TestMethod]
		public void Validate_LinkedElementActive_ReportsNoError()
		{
			var setup = new TestSetup();
			var element = setup.AddElement("Encoder element");
			var job = setup.CreateJob(setup.CreateElementResource("Encoder", element));

			var result = setup.Api.Jobs.Validate([job]).Single();

			Assert.IsFalse(result.HasErrors, String.Join(" | ", result.Errors.Select(x => x.Message)));
			Assert.AreEqual(0, result.ElementUnavailableNodeIds.Count);
		}

		[TestMethod]
		public void Validate_LinkedElementDeleted_ReportsElementNotFound()
		{
			var setup = new TestSetup();
			var element = setup.AddElement("Encoder element");
			var job = setup.CreateJob(setup.CreateElementResource("Encoder", element));

			Assert.IsTrue(setup.Dms.RemoveElement(element.DmaId, element.ElementId));
			var result = setup.Api.Jobs.Validate([job]).Single();

			Assert.AreEqual(
				$"Resources linked to an unavailable element: 'Encoder' (element {element.DmaId}/{element.ElementId} not found).",
				result.Errors.Single(x => x.Code == ResourceElementUnavailableJobValidationError.ErrorCode).Message);
		}

		[TestMethod]
		public void Validate_SeveralUnavailableElements_ListsEveryResourceInOneError()
		{
			var setup = new TestSetup();
			var pausedElement = setup.AddElement("Paused element");
			var stoppedElement = setup.AddElement("Stopped element");
			var activeElement = setup.AddElement("Active element");
			var job = setup.CreateJob(
				setup.CreateElementResource("Encoder", pausedElement),
				setup.CreateElementResource("Decoder", stoppedElement),
				setup.CreateElementResource("Router", activeElement));

			pausedElement.State = ElementState.Paused;
			stoppedElement.State = ElementState.Stopped;
			var result = setup.Api.Jobs.Validate([job]).Single();

			var error = result.Errors.Single(x => x.Code == ResourceElementUnavailableJobValidationError.ErrorCode);
			StringAssert.Contains(error.Message, "'Encoder' (element 'Paused element' is Paused)");
			StringAssert.Contains(error.Message, "'Decoder' (element 'Stopped element' is Stopped)");
			Assert.IsFalse(error.Message.Contains("Router"), error.Message);
			Assert.AreEqual(2, result.ElementUnavailableNodeIds.Count);
		}

		[TestMethod]
		public void Validate_VirtualFunctionOnPausedElement_ReportsError()
		{
			var setup = new TestSetup();
			var element = setup.AddElement("Main element");
			var job = setup.CreateJob(setup.CreateVirtualFunctionResource("Function", element));

			element.State = ElementState.Paused;
			var result = setup.Api.Jobs.Validate([job]).Single();

			Assert.AreEqual(
				"Resources linked to an unavailable element: 'Function' (element 'Main element' is Paused).",
				result.Errors.Single(x => x.Code == ResourceElementUnavailableJobValidationError.ErrorCode).Message);
		}

		[TestMethod]
		public void SyncToJob_ElementActiveAgain_RemovesErrorAndNodeFlag()
		{
			var setup = new TestSetup();
			var element = setup.AddElement("Encoder element");
			var job = setup.CreateJob(setup.CreateElementResource("Encoder", element));

			element.State = ElementState.Stopped;
			job = setup.ValidateAndSync(job);
			Assert.IsTrue(job.Errors.Any(x => x.Code == ResourceElementUnavailableJobValidationError.ErrorCode));
			Assert.IsTrue(job.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError);

			element.State = ElementState.Active;
			job = setup.ValidateAndSync(job);

			Assert.IsFalse(job.Errors.Any(x => x.Code == ResourceElementUnavailableJobValidationError.ErrorCode));
			Assert.IsFalse(job.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError);
		}

		[TestMethod]
		public void Update_ElementUnavailable_OnlyKeepsAFlagThatValidationRaised()
		{
			var setup = new TestSetup();
			var element = setup.AddElement("Encoder element");
			var job = setup.CreateJob(setup.CreateElementResource("Encoder", element));

			element.State = ElementState.Stopped;
			job.Name = "Renamed";
			job = setup.Api.Jobs.Update(job);
			Assert.IsFalse(job.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError, "An update must not raise a new node error.");

			job = setup.ValidateAndSync(job);
			job.Name = "Renamed again";
			job = setup.Api.Jobs.Update(job);
			Assert.IsTrue(job.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError, "An update must keep the node error while the element is still unavailable.");
			Assert.IsTrue(job.Errors.Any(x => x.Code == ResourceElementUnavailableJobValidationError.ErrorCode));

			element.State = ElementState.Active;
			job.Name = "Renamed a third time";
			job = setup.Api.Jobs.Update(job);
			Assert.IsFalse(job.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError, "An update must clear the resolved node error.");
			Assert.IsFalse(job.Errors.Any(x => x.Code == ResourceElementUnavailableJobValidationError.ErrorCode));
		}

		[TestMethod]
		public void Update_JobWithoutElementError_DoesNotReadElements()
		{
			var setup = new TestSetup();
			var element = setup.AddElement("Encoder element");
			var job = setup.CreateJob(setup.CreateElementResource("Encoder", element));
			element.State = ElementState.Stopped;

			var read = setup.CountingApi.Jobs.Read(job.Id);
			read.Name = "Renamed";
			setup.Counter.Reset();
			var updated = setup.CountingApi.Jobs.Update(read);

			Assert.AreEqual(0, setup.Counter.ElementReads, "An ordinary save must not read element states.");
			Assert.IsFalse(updated.NodeGraph.Nodes.OfType<JobResourceNode>().Single().HasError);

			setup.Counter.Reset();
			setup.CountingApi.Jobs.Validate([updated]);
			Assert.AreEqual(1, setup.Counter.ElementReads, "A validation must read the element states.");
		}

		[TestMethod]
		public void Update_JobWithElementError_OnlyRereadsFlaggedNodes()
		{
			var setup = new TestSetup();
			var stoppedElement = setup.AddElement("Stopped element");
			var activeElement = setup.AddElement("Active element");
			var job = setup.CreateJob(
				setup.CreateElementResource("Encoder", stoppedElement),
				setup.CreateElementResource("Decoder", activeElement));
			stoppedElement.State = ElementState.Stopped;
			job = setup.ValidateAndSync(job);

			var read = setup.CountingApi.Jobs.Read(job.Id);
			read.Name = "Renamed";
			setup.Counter.Reset();
			var updated = setup.CountingApi.Jobs.Update(read);

			Assert.AreEqual(1, setup.Counter.ElementReads, "Only the element of the flagged node must be read.");
			Assert.IsTrue(updated.Errors.Any(x => x.Code == ResourceElementUnavailableJobValidationError.ErrorCode));
		}

		[TestMethod]
		public void Validate_UnmanagedResource_IsNotCheckedForAnElement()
		{
			var setup = new TestSetup();
			var resource = setup.CompleteResource(new UnmanagedResource { Name = "Camera operator" });
			var job = setup.CreateJob(resource);

			var result = setup.Api.Jobs.Validate([job]).Single();

			Assert.IsFalse(result.HasError(ResourceElementUnavailableJobValidationError.ErrorCode));
		}

		private sealed class TestSetup
		{
			private readonly ResourcePool pool;
			private readonly Guid functionId = Guid.NewGuid();
			private int nextElementId = 100;

			public TestSetup()
			{
				Dms = MediaOpsPlanSimulation.Create();
				Dms.RegisterProtocol(ProtocolName, "Production");
				Dms.RegisterProtocolFunction(ProtocolName, new FunctionDefinition
				{
					GUID = functionId,
					Name = "Function",
					MaxInstances = 10,
					EntryPoints = Array.Empty<FunctionEntryPointDefinition>(),
				});

				Api = Dms.CreateConnection().GetMediaOpsPlanApi();
				Counter = new CountingConnection(Dms.CreateConnection());
				CountingApi = Counter.GetMediaOpsPlanApi();
				pool = Api.ResourcePools.Complete(Api.ResourcePools.Create(new ResourcePool { Name = "Pool" }));
			}

			public SimulatedDms Dms { get; }

			public IMediaOpsPlanApi Api { get; }

			public CountingConnection Counter { get; }

			public IMediaOpsPlanApi CountingApi { get; }

			public SimulatedElement AddElement(string name)
			{
				return Dms.AddElement(name, dmaId: 1, elementId: ++nextElementId, protocolName: ProtocolName);
			}

			public PlanResource CreateElementResource(string name, SimulatedElement element)
			{
				return CompleteResource(new ElementResource { Name = name, AgentId = element.DmaId, ElementId = element.ElementId });
			}

			public PlanResource CreateVirtualFunctionResource(string name, SimulatedElement element)
			{
				return CompleteResource(new VirtualFunctionResource { Name = name, FunctionId = functionId, AgentId = element.DmaId, ElementId = element.ElementId });
			}

			public PlanResource CompleteResource(PlanResource resource)
			{
				return Api.Resources.Complete(Api.Resources.Create(resource.AssignToPool(pool)));
			}

			public Job CreateJob(params PlanResource[] resources)
			{
				var start = DateTime.UtcNow.AddHours(1).RoundToNextSecond();
				var job = new Job
				{
					Name = "Job",
					PreRollStart = start,
					Start = start,
					End = start.AddHours(1),
					PostRollEnd = start.AddHours(1),
				};

				foreach (var resource in resources)
				{
					job.NodeGraph.Add(new JobResourceNode(pool, resource));
				}

				return Api.Jobs.Create(job);
			}

			public Job ValidateAndSync(Job job)
			{
				var result = Api.Jobs.Validate([job]).Single();
				return result.SyncToJob() ? Api.Jobs.Update(result.Job) : result.Job;
			}
		}
	}
}
