namespace RT_MediaOps.Plan.Workflow
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using RT_MediaOps.Plan.Extensions;
	using RT_MediaOps.Plan.RegressionTests;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Verifies against the configured DataMiner Agent that settings that are not configured are not stored, and that a
	/// stored configuration is removed once its owner no longer references it. The DOM definitions are only enforced by
	/// a real agent, so these round trips complement <see cref="ConfiguredOrchestrationSettingsSimulationTests"/>.
	/// </summary>
	[TestClass]
	[TestCategory("IntegrationTest")]
	public sealed class ConfiguredOrchestrationSettingsTests : IDisposable
	{
		private readonly TestObjectCreator objectCreator;
		private readonly string prefix = Guid.NewGuid().ToString();

		public ConfiguredOrchestrationSettingsTests()
		{
			objectCreator = new TestObjectCreator(TestContext);
		}

		public enum Owner
		{
			Workflow,

			Job,

			ResourcePool,
		}

		private static IntegrationTestContext TestContext => TestContextManager.SharedTestContext;

		private static MediaOpsPlanApi PlanApi => (MediaOpsPlanApi)TestContext.Api;

		public void Dispose()
		{
			objectCreator.Dispose();
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		[DataRow(Owner.ResourcePool)]
		public void Update_SettingsNoLongerConfigured_RemovesTheReferenceAndTheStoredConfiguration(Owner owner)
		{
			var configuration = (TextConfiguration)objectCreator.CreateConfiguration(new TextConfiguration { Name = $"{prefix}_Configuration" });

			var created = Create(owner, settings => settings.AddConfiguration(new TextConfigurationSetting(configuration) { Value = "Stored" }));
			var storedIds = SettingsOf(Read(created)).Select(x => x.Id).ToList();
			Assert.AreEqual(storedIds.Count, CountStoredConfigurations(owner, storedIds), "The configuration was not stored.");

			var read = Read(created);
			foreach (var settings in SettingsOf(read))
			{
				settings.IsConfigured = false;
			}

			Update(read);

			Assert.IsTrue(SettingsOf(Read(created)).All(x => !x.IsConfigured), "The owner still references a configuration.");
			Assert.AreEqual(0, CountStoredConfigurations(owner, storedIds), "The stored configuration was not removed.");
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		[DataRow(Owner.ResourcePool)]
		public void Update_EmptyConfigurationAddedAndRemoved_StoresAndRemovesIt(Owner owner)
		{
			var created = Create(owner, _ => { });
			Assert.IsTrue(SettingsOf(Read(created)).All(x => !x.IsConfigured), "Settings that were never configured were stored.");

			var read = Read(created);
			foreach (var settings in SettingsOf(read))
			{
				settings.IsConfigured = true;
			}

			Update(read);

			var configured = SettingsOf(Read(created));
			var storedIds = configured.Select(x => x.Id).ToList();
			Assert.IsTrue(configured.All(x => x.IsConfigured), "The empty configuration was not stored.");
			Assert.AreEqual(storedIds.Count, CountStoredConfigurations(owner, storedIds));

			var reread = Read(created);
			foreach (var settings in SettingsOf(reread))
			{
				settings.IsConfigured = false;
			}

			Update(reread);

			Assert.IsTrue(SettingsOf(Read(created)).All(x => !x.IsConfigured), "The owner still references the empty configuration.");
			Assert.AreEqual(0, CountStoredConfigurations(owner, storedIds), "The empty configuration was not removed.");
		}

		private static IReadOnlyList<OrchestrationSettings> SettingsOf(ApiObject owner)
		{
			switch (owner)
			{
				case Workflow workflow:
					return [workflow.OrchestrationSettings, .. workflow.NodeGraph.Nodes.Select(x => x.OrchestrationSettings)];

				case Job job:
					return [job.OrchestrationSettings, .. job.NodeGraph.Nodes.Select(x => x.OrchestrationSettings)];

				case ResourcePool pool:
					return [pool.OrchestrationSettings];

				default:
					throw new NotSupportedException();
			}
		}

		private static ApiObject Read(ApiObject owner)
		{
			switch (owner)
			{
				case Workflow workflow: return TestContext.Api.Workflows.Read(workflow.Id);
				case Job job: return TestContext.Api.Jobs.Read(job.Id);
				case ResourcePool pool: return TestContext.Api.ResourcePools.Read(pool.Id);
				default: throw new NotSupportedException();
			}
		}

		private static void Update(ApiObject owner)
		{
			switch (owner)
			{
				case Workflow workflow: TestContext.Api.Workflows.Update(workflow); break;
				case Job job: TestContext.Api.Jobs.Update(job); break;
				case ResourcePool pool: TestContext.Api.ResourcePools.Update(pool); break;
				default: throw new NotSupportedException();
			}
		}

		private static int CountStoredConfigurations(Owner owner, ICollection<Guid> ids)
		{
			return owner == Owner.ResourcePool
				? PlanApi.DomHelpers.SlcResourceStudioHelper.GetConfigurations(ids).Count()
				: PlanApi.DomHelpers.SlcWorkflowHelper.GetConfigurations(ids).Count();
		}

		// Creates the owner, with a node for a workflow or job, and configures the settings of the owner and its node.
		private ApiObject Create(Owner owner, Action<OrchestrationSettings> configure)
		{
			var pool = owner == Owner.ResourcePool
				? null
				: TestContext.Api.ResourcePools.Complete(objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_NodePool_{Guid.NewGuid()}" }));

			switch (owner)
			{
				case Owner.Workflow:
					var workflow = new Workflow { Name = $"{prefix}_Workflow" };
					workflow.NodeGraph.Add(new WorkflowResourcePoolNode(pool!));
					SettingsOf(workflow).ToList().ForEach(configure);
					return objectCreator.CreateWorkflow(workflow);

				case Owner.Job:
					var start = new DateTimeOffset(DateTime.UtcNow.RoundToNextSecond()).AddDays(1);
					var job = new Job
					{
						Name = $"{prefix}_Job",
						Start = start,
						End = start.AddHours(1),
						PreRollStart = start,
						PostRollEnd = start.AddHours(1),
					};
					job.NodeGraph.Add(new JobResourcePoolNode(pool!));
					SettingsOf(job).ToList().ForEach(configure);
					return objectCreator.CreateJob(job);

				case Owner.ResourcePool:
					var resourcePool = new ResourcePool { Name = $"{prefix}_Pool" };
					configure(resourcePool.OrchestrationSettings);
					return objectCreator.CreateResourcePool(resourcePool);

				default:
					throw new NotSupportedException();
			}
		}
	}
}
