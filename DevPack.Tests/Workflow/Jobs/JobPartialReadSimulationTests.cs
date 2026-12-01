namespace RT_MediaOps.Plan.Workflow.Jobs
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

	/// <summary>
	/// Verifies that partial job reads return the same values as a full read for the fields that are stored outside the
	/// job DOM instance or that need the full job DOM instance, and that these are read once per batch.
	/// </summary>
	[TestClass]
	public sealed class JobPartialReadSimulationTests
	{
		[TestMethod]
		public void CreatePartialJobs_OrchestrationAndPropertyFields_MatchFullReadAndAreReadOncePerBatch()
		{
			var setup = new Setup();
			var jobs = new[] { setup.CreateJob(), setup.CreateJob() };
			var domPartialObjects = jobs.Select(x => CreateDomPartialObject(x.Id, (SlcWorkflowIds.Sections.JobExecution.JobConfiguration, setup.GetConfigurationId(x)))).ToList();

			setup.Counter.Reset();
			_ = setup.ReadApi.Properties.Read(new[] { setup.StringProperty.Id, setup.BooleanProperty.Id }).ToList();
			var singlePropertyRead = setup.Counter.PropertyReads;

			setup.Counter.Reset();
			var partialJobs = CreatePartialJobs(
				setup,
				domPartialObjects,
				JobExposers.Capabilities.CapabilityId,
				JobExposers.Capabilities.Discretes,
				JobExposers.Capacities.CapacityId,
				JobExposers.Configurations.ConfigurationId,
				JobExposers.Properties.PropertyId);

			Assert.AreEqual(1, setup.Counter.ConfigurationReads, "The orchestration settings were not read in a single batch.");
			Assert.AreEqual(1, setup.Counter.ProfileParameterReads, "The profile parameters were not read in a single batch.");
			Assert.AreEqual(1, setup.Counter.PropertyValuesReads, "The property settings were not read in a single batch.");
			Assert.AreEqual(singlePropertyRead, setup.Counter.PropertyReads, "The property definitions were not read in a single batch.");

			for (int i = 0; i < jobs.Length; i++)
			{
				var fullJob = setup.Api.Jobs.Read(jobs[i].Id);
				var partialJob = partialJobs[i];

				CollectionAssert.AreEqual(fullJob.OrchestrationSettings.Capabilities.Select(x => x.Id).ToList(), partialJob.GetValues(JobExposers.Capabilities.CapabilityId).ToList());
				CollectionAssert.AreEqual(fullJob.OrchestrationSettings.Capabilities.Select(x => x.Value).ToList(), partialJob.GetValues(JobExposers.Capabilities.Discretes).ToList());
				CollectionAssert.AreEqual(fullJob.OrchestrationSettings.Capacities.Select(x => x.Id).ToList(), partialJob.GetValues(JobExposers.Capacities.CapacityId).ToList());
				CollectionAssert.AreEqual(fullJob.OrchestrationSettings.Configurations.Select(x => x.Id).ToList(), partialJob.GetValues(JobExposers.Configurations.ConfigurationId).ToList());
				CollectionAssert.AreEqual(fullJob.PropertySettings.Select(x => x.Id).ToList(), partialJob.GetValues(JobExposers.Properties.PropertyId).ToList());
			}

			// The settings were added in a different order than a full read groups them in.
			CollectionAssert.AreEqual(new[] { setup.NumberCapacity.Id, setup.RangeCapacity.Id }, partialJobs[0].GetValues(JobExposers.Capacities.CapacityId).ToList());
			CollectionAssert.AreEqual(new[] { setup.StringProperty.Id, setup.BooleanProperty.Id }, partialJobs[0].GetValues(JobExposers.Properties.PropertyId).ToList());
		}

		[TestMethod]
		public void CreatePartialJobs_OrchestrationFieldsOfDifferentTypes_ReadTheOrchestrationSettingsOnce()
		{
			var setup = new Setup();
			var job = setup.CreateJob();
			var domPartialObject = CreateDomPartialObject(job.Id, (SlcWorkflowIds.Sections.JobExecution.JobConfiguration, setup.GetConfigurationId(job)));

			setup.Counter.Reset();
			var partialJob = CreatePartialJobs(
				setup,
				new[] { domPartialObject },
				JobExposers.Capabilities.Discretes,
				JobExposers.Configurations.ConfigurationId).Single();

			Assert.AreEqual(1, setup.Counter.ConfigurationReads);
			Assert.AreEqual(1, setup.Counter.ProfileParameterReads);
			CollectionAssert.AreEqual(new[] { "USA" }, partialJob.GetValues(JobExposers.Capabilities.Discretes).ToList());
		}

		[TestMethod]
		public void CreatePartialJobs_SectionsThatCantBeCombined_ReadTheFullInstancesInOneBatch()
		{
			var setup = new Setup();
			var jobs = new[] { setup.CreateJob(), setup.CreateJob() };

			// Each job has two nodes, but only one configuration state was returned, so the states can't be matched to the nodes by position.
			var domPartialObjects = jobs.Select(x => CreateDomPartialObject(
				x.Id,
				(SlcWorkflowIds.Sections.Nodes.NodeType, new List<int> { (int)SlcWorkflowIds.Enums.Nodetype.Resource, (int)SlcWorkflowIds.Enums.Nodetype.Resource }),
				(SlcWorkflowIds.Sections.Nodes.NodeConfigurationStatus, new List<int> { (int)SlcWorkflowIds.Enums.Nodeconfigurationstatus.AllValuesProvided })));

			setup.Counter.Reset();
			var partialJobs = CreatePartialJobs(setup, domPartialObjects, JobExposers.Nodes.ConfigurationState);

			Assert.AreEqual(1, setup.Counter.JobReads, "The full job DOM instances were not read in a single batch.");
			for (int i = 0; i < jobs.Length; i++)
			{
				var fullJob = setup.Api.Jobs.Read(jobs[i].Id);
				var expected = fullJob.NodeGraph.Nodes.Select(x => x.ConfigurationState).ToList();

				Assert.AreEqual(2, expected.Count);
				CollectionAssert.AreEqual(expected, partialJobs[i].GetValues(JobExposers.Nodes.ConfigurationState).ToList());
			}
		}

		private static List<Skyline.DataMiner.SDM.PartialObject<Job>> CreatePartialJobs(Setup setup, IEnumerable<DomPartialObject> domPartialObjects, params FieldExposer[] fields)
		{
			return JobPartialFieldMapper.Instance.CreatePartialObjects(setup.ReadApi, domPartialObjects.ToList(), new FieldExposer[] { JobExposers.Id }.Concat(fields).ToList()).ToList();
		}

		// The DOM stores a selected field value as a list under the name of its field exposer, to support multiple sections.
		private static DomPartialObject CreateDomPartialObject(Guid id, params (FieldDescriptorID Descriptor, object Value)[] values)
		{
			var partialValues = values.ToDictionary(
				x => $"FieldValues.{x.Descriptor.Id}",
				x => x.Value switch
				{
					Guid guid => (IPartialObjectValue)new PartialObjectValue<List<Guid>> { Value = new List<Guid> { guid } },
					List<int> ints => new PartialObjectValue<List<int>> { Value = ints },
					_ => throw new ArgumentException($"Unsupported value type '{x.Value?.GetType()}'."),
				});

			return new DomPartialObject(new DomInstanceId(id), partialValues);
		}

		private sealed class Setup
		{
			internal Setup()
			{
				var dms = MediaOpsPlanSimulation.Create();
				Api = dms.CreateConnection().GetMediaOpsPlanApi();

				Counter = new CountingConnection(dms.CreateConnection());
				ReadApi = (MediaOpsPlanApi)Counter.GetMediaOpsPlanApi();

				var capability = new Capability { Name = $"{Prefix}_Country" };
				capability.SetDiscretes(new[] { "USA", "Belgium" });
				Capability = Api.Capabilities.Create(capability);

				NumberCapacity = (NumberCapacity)Api.Capacities.Create(new NumberCapacity { Name = $"{Prefix}_NumberCapacity" });
				RangeCapacity = (RangeCapacity)Api.Capacities.Create(new RangeCapacity { Name = $"{Prefix}_RangeCapacity" });
				TextConfiguration = (TextConfiguration)Api.Configurations.Create(new TextConfiguration { Name = $"{Prefix}_Text" });
				NumberConfiguration = (NumberConfiguration)Api.Configurations.Create(new NumberConfiguration { Name = $"{Prefix}_Number" });

				StringProperty = (StringProperty)Api.SchedulingProperties.Create(new StringProperty { Name = $"{Prefix}_String", SectionName = "General" });
				BooleanProperty = (BooleanProperty)Api.SchedulingProperties.Create(new BooleanProperty { Name = $"{Prefix}_Boolean", SectionName = "General" });

				Pool = Api.ResourcePools.Complete(Api.ResourcePools.Create(new ResourcePool { Name = $"{Prefix}_Pool" }));
				var resource = new UnmanagedResource { Name = $"{Prefix}_Resource", Concurrency = 100 };
				resource.AssignToPool(Pool);
				Resource = Api.Resources.Complete(Api.Resources.Create(resource));
			}

			internal Guid Prefix { get; } = Guid.NewGuid();

			internal IMediaOpsPlanApi Api { get; }

			internal MediaOpsPlanApi ReadApi { get; }

			internal CountingConnection Counter { get; }

			internal Capability Capability { get; }

			internal NumberCapacity NumberCapacity { get; }

			internal RangeCapacity RangeCapacity { get; }

			internal TextConfiguration TextConfiguration { get; }

			internal NumberConfiguration NumberConfiguration { get; }

			internal StringProperty StringProperty { get; }

			internal BooleanProperty BooleanProperty { get; }

			internal ResourcePool Pool { get; }

			internal Resource Resource { get; }

			internal Job CreateJob()
			{
				var currentTime = DateTime.UtcNow.RoundToNextSecond();
				var job = new Job
				{
					Name = $"{Prefix}_Job_{Guid.NewGuid()}",
					Start = currentTime.AddHours(1),
					End = currentTime.AddHours(2),
					PreRollStart = currentTime.AddHours(1),
					PostRollEnd = currentTime.AddHours(2),
				};

				// Added in a different order than a full read groups them in.
				job.OrchestrationSettings
					.AddConfiguration(new NumberConfigurationSetting(NumberConfiguration) { Value = 1 })
					.AddCapacity(new RangeCapacitySetting(RangeCapacity))
					.AddCapability(new CapabilitySetting(Capability) { Value = "USA" })
					.AddConfiguration(new TextConfigurationSetting(TextConfiguration) { Value = "Text" })
					.AddCapacity(new NumberCapacitySetting(NumberCapacity) { Value = 1 });

				job.AddProperty(new BooleanPropertySetting(BooleanProperty) { Value = true });
				job.AddProperty(new StringPropertySetting(StringProperty) { Value = "Job" });

				for (int i = 0; i < 2; i++)
				{
					var node = new JobResourceNode(Pool, Resource);
					node.AddProperty(new StringPropertySetting(StringProperty) { Value = "Node" });
					job.NodeGraph.Add(node);
				}

				return Api.Jobs.Create(job);
			}

			internal Guid GetConfigurationId(Job job)
			{
				return ((MediaOpsPlanApi)Api).DomHelpers.SlcWorkflowHelper.GetJobs(new[] { job.Id }).Single().JobExecution.JobConfiguration.Value;
			}
		}
	}
}
