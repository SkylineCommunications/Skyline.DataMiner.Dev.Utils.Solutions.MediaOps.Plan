namespace RT_MediaOps.Plan.Workflow
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using RT_MediaOps.Plan.Extensions;
	using RT_MediaOps.Plan.Simulation;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Simulation;

	using ResourcePool = Skyline.DataMiner.Solutions.MediaOps.Plan.API.ResourcePool;
	using Resource = Skyline.DataMiner.Solutions.MediaOps.Plan.API.Resource;

	/// <summary>
	/// Verifies that orchestration settings are only stored once they are configured, and that a stored configuration is
	/// removed again once its owner no longer references it.
	/// </summary>
	[TestClass]
	public sealed class ConfiguredOrchestrationSettingsSimulationTests
	{
		public enum Owner
		{
			Workflow,

			Job,

			RecurringJob,

			ResourcePool,
		}

		[TestMethod]
		public void NewSettings_AreNotConfigured_UntilValuesAreAddedOrSet()
		{
			var mutations = new (string Name, Action<OrchestrationSettings> Apply)[]
			{
				("AddCapability", x => x.AddCapability(new CapabilitySetting(Guid.NewGuid()))),
				("AddCapacity", x => x.AddCapacity(new NumberCapacitySetting(Guid.NewGuid()))),
				("AddConfiguration", x => x.AddConfiguration(new TextConfigurationSetting(Guid.NewGuid()))),
				("AddOrchestrationEvent", x => x.AddOrchestrationEvent(new OrchestrationEvent { EventType = OrchestrationEventType.PrerollStart })),
				("SetCapabilities", x => x.SetCapabilities([])),
				("SetCapacities", x => x.SetCapacities([])),
				("SetConfigurations", x => x.SetConfigurations([])),
				("SetOrchestrationEvents", x => x.SetOrchestrationEvents([])),
			};

			var factories = new (string Name, Func<OrchestrationSettings> Create)[]
			{
				("workflow", () => new WorkflowOrchestrationSettings()),
				("resource pool", () => new ResourcePool().OrchestrationSettings),
			};

			foreach (var factory in factories)
			{
				foreach (var mutation in mutations)
				{
					var settings = factory.Create();
					Assert.IsFalse(settings.IsConfigured, $"New {factory.Name} settings are configured.");

					mutation.Apply(settings);

					Assert.IsTrue(settings.IsConfigured, $"{mutation.Name} did not configure the {factory.Name} settings.");
				}
			}
		}

		[TestMethod]
		public void NotConfiguredSettings_StayNotConfigured_WhenNothingIsAdded()
		{
			var settings = new WorkflowOrchestrationSettings();

			_ = settings.Capabilities.Count + settings.Capacities.Count + settings.Configurations.Count + settings.OrchestrationEvents.Count;
			settings.RemoveCapability(new CapabilitySetting(Guid.NewGuid()));
			settings.RemoveCapacity(new NumberCapacitySetting(Guid.NewGuid()));
			settings.RemoveConfiguration(new TextConfigurationSetting(Guid.NewGuid()));
			settings.RemoveOrchestrationEvent(new OrchestrationEvent { EventType = OrchestrationEventType.PrerollStart });
			Assert.ThrowsException<ArgumentNullException>(() => settings.AddCapability(null!));

			Assert.IsFalse(settings.IsConfigured);
		}

		[TestMethod]
		public void ConfiguredSettings_StayConfigured_WhenTheirLastValueIsRemoved()
		{
			var settings = new WorkflowOrchestrationSettings();
			var capability = new CapabilitySetting(Guid.NewGuid());
			settings.AddCapability(capability);

			settings.RemoveCapability(settings.Capabilities.Single());

			Assert.AreEqual(0, settings.Capabilities.Count);
			Assert.IsTrue(settings.IsConfigured, "Removing the last value made the settings not configured.");
			Assert.AreNotEqual(new WorkflowOrchestrationSettings(), settings, "Configured settings without values equal settings that are not configured.");
		}

		[TestMethod]
		public void SetIsConfiguredToFalse_RemovesAllValues()
		{
			var settings = new WorkflowOrchestrationSettings();
			settings.AddCapability(new CapabilitySetting(Guid.NewGuid()));
			settings.AddCapacity(new NumberCapacitySetting(Guid.NewGuid()));
			settings.AddConfiguration(new TextConfigurationSetting(Guid.NewGuid()));
			settings.AddOrchestrationEvent(new OrchestrationEvent { EventType = OrchestrationEventType.PrerollStart });

			settings.IsConfigured = false;

			Assert.IsFalse(settings.IsConfigured);
			Assert.AreEqual(0, settings.Capabilities.Count + settings.Capacities.Count + settings.Configurations.Count + settings.OrchestrationEvents.Count);
			Assert.AreEqual(new WorkflowOrchestrationSettings(), settings);
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		[DataRow(Owner.RecurringJob)]
		[DataRow(Owner.ResourcePool)]
		public void Create_SettingsNotConfigured_StoresNoConfiguration(Owner owner)
		{
			var setup = new Setup();

			var created = setup.Create(setup.New(owner));

			Assert.AreEqual(0, setup.GetStoredConfigurationIds(owner).Count, "A configuration was stored for settings that are not configured.");

			var read = setup.Read(created);
			Assert.IsTrue(Setup.SettingsOf(read).All(x => !x.IsConfigured), "Settings that were not stored are read as configured.");
			Assert.IsFalse(Setup.HasChanges(read), "Reading settings that are not configured marked the owner as changed.");
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		[DataRow(Owner.RecurringJob)]
		[DataRow(Owner.ResourcePool)]
		public void Create_SettingsConfiguredWithoutValues_StoresAnEmptyConfiguration(Owner owner)
		{
			var setup = new Setup();
			var toCreate = setup.New(owner);
			foreach (var settings in Setup.SettingsOf(toCreate))
			{
				settings.IsConfigured = true;
			}

			var created = setup.Create(toCreate);

			var read = setup.Read(created);
			var readSettings = Setup.SettingsOf(read);
			CollectionAssert.AreEquivalent(readSettings.Select(x => x.Id).ToList(), setup.GetStoredConfigurationIds(owner).ToList());
			Assert.IsTrue(readSettings.All(x => x.IsConfigured), "An empty configuration is read as not configured.");
			Assert.IsTrue(readSettings.All(x => x.Configurations.Count == 0));
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		[DataRow(Owner.ResourcePool)]
		public void Update_SettingsNoLongerConfigured_RemovesTheStoredConfiguration(Owner owner)
		{
			var setup = new Setup();
			var created = setup.Create(setup.NewWithValues(owner, "Stored"));
			Assert.AreEqual(Setup.SettingsOf(created).Count, setup.GetStoredConfigurationIds(owner).Count);

			var read = setup.Read(created);
			foreach (var settings in Setup.SettingsOf(read))
			{
				settings.IsConfigured = false;
			}

			Assert.IsTrue(Setup.HasChanges(read), "Removing the settings is not tracked on the owner.");
			var updated = setup.Update(read);

			Assert.AreEqual(0, setup.GetStoredConfigurationIds(owner).Count, "The stored configuration was not removed.");
			Assert.IsTrue(Setup.SettingsOf(updated).All(x => !x.IsConfigured));
			Assert.IsTrue(Setup.SettingsOf(setup.Read(created)).All(x => !x.IsConfigured), "The owner still references a configuration.");
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		[DataRow(Owner.ResourcePool)]
		public void Update_OnlyWhetherTheSettingsAreConfiguredChanges_StoresAndRemovesAnEmptyConfiguration(Owner owner)
		{
			var setup = new Setup();
			var created = setup.Create(setup.New(owner));

			var read = setup.Read(created);
			foreach (var settings in Setup.SettingsOf(read))
			{
				settings.IsConfigured = true;
			}

			Assert.IsTrue(Setup.HasChanges(read), "Configuring settings without values is not tracked on the owner.");
			setup.Update(read);

			var configured = Setup.SettingsOf(setup.Read(created));
			Assert.IsTrue(configured.All(x => x.IsConfigured), "The empty configuration was not stored.");
			CollectionAssert.AreEquivalent(configured.Select(x => x.Id).ToList(), setup.GetStoredConfigurationIds(owner).ToList());

			var reread = setup.Read(created);
			foreach (var settings in Setup.SettingsOf(reread))
			{
				settings.IsConfigured = false;
			}

			Assert.IsTrue(Setup.HasChanges(reread), "Removing an empty configuration is not tracked on the owner.");
			setup.Update(reread);

			Assert.AreEqual(0, setup.GetStoredConfigurationIds(owner).Count, "The empty configuration was not removed.");
			Assert.IsTrue(Setup.SettingsOf(setup.Read(created)).All(x => !x.IsConfigured), "The owner still references the empty configuration.");
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		[DataRow(Owner.ResourcePool)]
		public void Update_OneOfTheOwnersIsNotSaved_KeepsTheConfigurationThatOwnerStillReferences(Owner owner)
		{
			var setup = new Setup();
			var notSaved = setup.Create(setup.NewWithValues(owner, "Stored"));
			var saved = setup.Create(setup.NewWithValues(owner, "Stored"));
			var notSavedSettingsIds = Setup.SettingsOf(notSaved).Select(x => x.Id).ToList();

			var toUpdate = new[] { setup.ReadWithCounter(notSaved), setup.ReadWithCounter(saved) };
			foreach (var settings in toUpdate.SelectMany(Setup.SettingsOf))
			{
				settings.IsConfigured = false;
			}

			setup.Counter.RejectDomInstanceWrite = x => x.ID.Id == notSaved.Id;
			try
			{
				Assert.ThrowsException<MediaOpsBulkException<Guid>>(() => setup.UpdateWithCounter(toUpdate));
			}
			finally
			{
				setup.Counter.RejectDomInstanceWrite = null;
			}

			Assert.AreEqual(1, setup.Counter.RejectedDomInstanceWrites, "The owner write was not rejected.");
			CollectionAssert.AreEquivalent(notSavedSettingsIds, setup.GetStoredConfigurationIds(owner).ToList(), "Only the configuration of the saved owner was expected to be removed.");
			Assert.IsTrue(
				Setup.SettingsOf(setup.Read(notSaved)).All(x => x.IsConfigured && ((TextConfigurationSetting)x.Configurations.Single()).Value == "Stored"),
				"The owner that was not saved lost its configuration.");
			Assert.IsTrue(Setup.SettingsOf(setup.Read(saved)).All(x => !x.IsConfigured), "The saved owner still references a configuration.");
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		[DataRow(Owner.ResourcePool)]
		public void Update_SettingsNoLongerConfiguredAfterSomeoneElseChangedThem_RejectsTheUpdate(Owner owner)
		{
			var setup = new Setup();
			var created = setup.Create(setup.NewWithValues(owner, "Stored"));
			var storedIds = setup.GetStoredConfigurationIds(owner).ToList();

			var first = setup.Read(created);
			var second = setup.Read(created);
			var secondSettings = Setup.SettingsOf(second);

			foreach (var settings in Setup.SettingsOf(first))
			{
				settings.SetConfigurations([new TextConfigurationSetting(setup.TextConfiguration) { Value = "Changed" }]);
			}

			setup.Update(first);

			foreach (var settings in secondSettings)
			{
				settings.IsConfigured = false;
			}

			var exception = Assert.ThrowsException<MediaOpsException>(() => setup.Update(second));

			Assert.IsTrue(exception.TraceData.ErrorData.OfType<OrchestrationSettingsValueAlreadyChangedError>().Any(), "The settings that were changed after they were read are not reported.");
			CollectionAssert.AreEquivalent(storedIds, setup.GetStoredConfigurationIds(owner).ToList(), "The changed configuration was removed.");
			Assert.IsTrue(
				Setup.SettingsOf(setup.Read(created)).All(x => x.IsConfigured && ((TextConfigurationSetting)x.Configurations.Single()).Value == "Changed"),
				"The change that was saved first was lost.");
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		public void Update_NodeRemovedAfterSomeoneElseChangedItsSettings_RejectsTheUpdate(Owner owner)
		{
			var setup = new Setup();
			var created = setup.Create(setup.NewWithValues(owner, "Stored"));
			var storedIds = setup.GetStoredConfigurationIds(owner).ToList();

			var first = setup.Read(created);
			var second = setup.Read(created);
			_ = Setup.SettingsOf(second);

			Setup.SettingsOf(first)[1].SetConfigurations([new TextConfigurationSetting(setup.TextConfiguration) { Value = "Changed" }]);
			setup.Update(first);

			Setup.RemoveNode(second);

			var exception = Assert.ThrowsException<MediaOpsException>(() => setup.Update(second));

			Assert.IsTrue(exception.TraceData.ErrorData.OfType<OrchestrationSettingsValueAlreadyChangedError>().Any(), "The settings that were changed after they were read are not reported.");
			CollectionAssert.AreEquivalent(storedIds, setup.GetStoredConfigurationIds(owner).ToList(), "The changed configuration of the node was removed.");
			Assert.AreEqual("Changed", ((TextConfigurationSetting)Setup.SettingsOf(setup.Read(created))[1].Configurations.Single()).Value, "The change that was saved first was lost.");
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		[DataRow(Owner.ResourcePool)]
		public void Update_OwnerThatGetsSettingsIsNotSaved_LeavesNoConfigurationBehind(Owner owner)
		{
			var setup = new Setup();
			var created = setup.Create(setup.New(owner));

			var read = setup.ReadWithCounter(created);
			foreach (var settings in Setup.SettingsOf(read))
			{
				settings.AddConfiguration(new TextConfigurationSetting(setup.TextConfiguration) { Value = "New" });
			}

			setup.Counter.RejectDomInstanceWrite = x => x.ID.Id == created.Id;
			try
			{
				Assert.ThrowsException<MediaOpsBulkException<Guid>>(() => setup.UpdateWithCounter([read]));
			}
			finally
			{
				setup.Counter.RejectDomInstanceWrite = null;
			}

			Assert.AreEqual(1, setup.Counter.RejectedDomInstanceWrites, "The owner write was not rejected.");
			Assert.AreEqual(0, setup.GetStoredConfigurationIds(owner).Count, "The configuration created for the owner that was not saved was left behind.");
			Assert.IsTrue(Setup.SettingsOf(setup.Read(created)).All(x => !x.IsConfigured), "The owner that was not saved references a configuration.");
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		[DataRow(Owner.ResourcePool)]
		public void Create_OwnerIsNotSaved_LeavesNoConfigurationBehind(Owner owner)
		{
			var setup = new Setup();
			var toCreate = setup.NewWithValues(owner, "New");

			setup.Counter.RejectDomInstanceWrite = x => x.ID.Id == toCreate.Id;
			try
			{
				Assert.ThrowsException<MediaOpsBulkException<Guid>>(() => setup.CreateWithCounter([toCreate]));
			}
			finally
			{
				setup.Counter.RejectDomInstanceWrite = null;
			}

			Assert.AreEqual(1, setup.Counter.RejectedDomInstanceWrites, "The owner write was not rejected.");
			Assert.AreEqual(0, setup.GetStoredConfigurationIds(owner).Count, "The configurations created for the owner that was not saved were left behind.");
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		[DataRow(Owner.ResourcePool)]
		public void Read_ReferencedConfigurationNoLongerExists_ReadsAnEmptyConfiguration(Owner owner)
		{
			var setup = new Setup();
			var created = setup.Create(setup.NewWithValues(owner, "Stored"));

			setup.DeleteStoredConfigurations(owner);

			var read = setup.Read(created);
			var settings = Setup.SettingsOf(read);
			Assert.IsTrue(settings.All(x => x.IsConfigured), "Settings whose stored configuration is gone are read as not configured, so the owner would follow its resource pool.");
			Assert.IsTrue(settings.All(x => x.Configurations.Count == 0));
			Assert.IsFalse(Setup.HasChanges(read), "Reading settings whose stored configuration is gone marked the owner as changed.");
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		[DataRow(Owner.ResourcePool)]
		public void Update_SettingsRemovedAndConfiguredAgainOnTheSavedOwner_StoresANewConfiguration(Owner owner)
		{
			var setup = new Setup();
			var read = setup.Read(setup.Create(setup.NewWithValues(owner, "Stored")));
			foreach (var settings in Setup.SettingsOf(read))
			{
				settings.IsConfigured = false;
			}

			var withoutSettings = setup.Update(read);
			foreach (var settings in Setup.SettingsOf(withoutSettings))
			{
				settings.AddConfiguration(new TextConfigurationSetting(setup.TextConfiguration) { Value = "Again" });
			}

			Assert.IsTrue(Setup.HasChanges(withoutSettings), "Configuring settings on a stored owner is not tracked on the owner.");
			setup.Update(withoutSettings);

			var stored = Setup.SettingsOf(setup.Read(withoutSettings));
			CollectionAssert.AreEquivalent(stored.Select(x => x.Id).ToList(), setup.GetStoredConfigurationIds(owner).ToList());
			Assert.IsTrue(stored.All(x => ((TextConfigurationSetting)x.Configurations.Single()).Value == "Again"));
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		[DataRow(Owner.ResourcePool)]
		public void Update_SettingsClearedAndConfiguredAgainBeforeSaving_UpdatesTheStoredConfiguration(Owner owner)
		{
			var setup = new Setup();
			var created = setup.Create(setup.NewWithValues(owner, "Stored"));
			var storedIds = setup.GetStoredConfigurationIds(owner).ToList();

			var read = setup.Read(created);
			foreach (var settings in Setup.SettingsOf(read))
			{
				settings.IsConfigured = false;
				settings.AddConfiguration(new TextConfigurationSetting(setup.TextConfiguration) { Value = "Replaced" });
			}

			setup.Update(read);

			CollectionAssert.AreEquivalent(storedIds, setup.GetStoredConfigurationIds(owner).ToList(), "The stored configuration was replaced instead of updated.");
			Assert.IsTrue(Setup.SettingsOf(setup.Read(created)).All(x => ((TextConfigurationSetting)x.Configurations.Single()).Value == "Replaced"));
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		public void Update_NodeRemoved_RemovesItsStoredConfiguration(Owner owner)
		{
			var setup = new Setup();
			var read = setup.Read(setup.Create(setup.NewWithValues(owner, "Stored")));
			var ownerSettingsId = Setup.SettingsOf(read)[0].Id;

			Setup.RemoveNode(read);
			setup.Update(read);

			CollectionAssert.AreEquivalent(new[] { ownerSettingsId }, setup.GetStoredConfigurationIds(owner).ToList(), "The configuration of the removed node was not removed.");
		}

		[DataTestMethod]
		[DataRow(Owner.Workflow)]
		[DataRow(Owner.Job)]
		public void Update_NodeSwappedKeepingItsSettings_ReplacesTheStoredConfigurationOfTheSwappedOutNode(Owner owner)
		{
			var setup = new Setup();
			var read = setup.Read(setup.Create(setup.NewWithValues(owner, "Stored")));
			var ownerSettingsId = Setup.SettingsOf(read)[0].Id;
			var swappedOutSettingsId = Setup.SettingsOf(read)[1].Id;

			setup.SwapNodeKeepingItsSettings(read);
			var updated = setup.Update(read);

			var nodeSettings = Setup.SettingsOf(updated)[1];
			Assert.AreNotEqual(swappedOutSettingsId, nodeSettings.Id);
			Assert.AreEqual("Stored", ((TextConfigurationSetting)nodeSettings.Configurations.Single()).Value);
			CollectionAssert.AreEquivalent(new[] { ownerSettingsId, nodeSettings.Id }, setup.GetStoredConfigurationIds(owner).ToList(), "The configuration of the swapped out node was not removed.");
		}

		[TestMethod]
		public void UpdateRunningJob_NodeRemoved_KeepsItsStoredConfigurationUntilTheJobIsDeleted()
		{
			var setup = new Setup();
			var runningJob = setup.CreateRunningJobWithConfiguredNodes(nodeCount: 2);
			var removedNode = runningJob.NodeGraph.Nodes.Last();
			var removedNodeSettingsId = removedNode.OrchestrationSettings.Id;

			runningJob.NodeGraph.Remove(removedNode);
			setup.Api.Jobs.Update(runningJob);

			var read = setup.Api.Jobs.Read(runningJob.Id);
			var historyNode = read.NodeGraph.Nodes.Single(x => x.Id == removedNode.Id);
			Assert.AreEqual(removedNodeSettingsId, historyNode.OrchestrationSettings.Id);
			Assert.AreEqual(10m, ((NumberCapacitySetting)historyNode.OrchestrationSettings.Capacities.Single()).Value, "The node that is kept as history lost its settings.");
			CollectionAssert.Contains(setup.GetStoredConfigurationIds(Owner.Job).ToList(), removedNodeSettingsId);

			setup.Api.Jobs.Delete(read, new JobDeleteOptions { ForceDelete = true });

			Assert.AreEqual(0, setup.GetStoredConfigurationIds(Owner.Job).Count, "Deleting the job left configurations of its nodes behind.");
		}

		[TestMethod]
		public void Update_RemovingTheStoredConfigurationFails_StillSavesTheOwner()
		{
			var setup = new Setup();
			var created = (Workflow)setup.Create(setup.NewWithValues(Owner.Workflow, "Stored"));
			var storedIds = setup.GetStoredConfigurationIds(Owner.Workflow).ToList();

			var read = setup.ReadApi.Workflows.Read(created.Id);
			foreach (var settings in Setup.SettingsOf(read))
			{
				settings.IsConfigured = false;
			}

			setup.Counter.FailNextMessageWhen = message => message.GetType().Name.IndexOf("Delete", StringComparison.OrdinalIgnoreCase) >= 0;
			setup.ReadApi.Workflows.Update(read);

			Assert.IsTrue(setup.Counter.FailureTriggered, "The removal of the stored configuration was not attempted.");
			Assert.IsTrue(Setup.SettingsOf(setup.Api.Workflows.Read(created.Id)).All(x => !x.IsConfigured), "The workflow was not saved without its settings.");
			CollectionAssert.AreEquivalent(storedIds, setup.GetStoredConfigurationIds(Owner.Workflow).ToList(), "The configurations that could not be removed are expected to be left behind.");
		}

		[TestMethod]
		public void UpdateTentativeJob_SettingsNotConfigured_DoesNotSynchronizeTheReservation()
		{
			var setup = new Setup();

			// Unchanged orchestration settings do not change what is booked, so the reservation is not synchronized.
			// Settings that are not configured hold nothing, so they must be handled like unchanged stored settings.
			var withStoredSettings = CountReservationMessagesOfDescriptionUpdate(setup, setup.NewWithValues(Owner.Job, "Stored"));
			var withoutSettings = CountReservationMessagesOfDescriptionUpdate(setup, setup.New(Owner.Job));

			Assert.AreEqual(withStoredSettings, withoutSettings, "Settings that are not configured were treated as changed orchestration settings.");
		}

		private static int CountReservationMessagesOfDescriptionUpdate(Setup setup, ApiObject jobToCreate)
		{
			var job = setup.Api.Jobs.SaveAsTentative((Job)setup.Create(jobToCreate));

			var read = setup.ReadApi.Jobs.Read(job.Id);
			read.Description = "Changed";

			var reservationMessages = 0;
			setup.Counter.FailNextMessageWhen = message =>
			{
				if (message.GetType().ToString().IndexOf(nameof(ReservationInstance), StringComparison.OrdinalIgnoreCase) >= 0)
				{
					reservationMessages++;
				}

				return false;
			};

			setup.ReadApi.Jobs.Update(read);
			setup.Counter.FailNextMessageWhen = null;

			Assert.AreEqual("Changed", setup.Api.Jobs.Read(job.Id).Description);

			return reservationMessages;
		}

		[TestMethod]
		public void CopyOrchestrationSettingsFrom_KeepsWhetherTheSettingsAreConfigured()
		{
			var notConfigured = new WorkflowResourcePoolNode(Guid.NewGuid());
			var empty = new WorkflowResourcePoolNode(Guid.NewGuid());
			empty.OrchestrationSettings.IsConfigured = true;
			var populated = new WorkflowResourcePoolNode(Guid.NewGuid());
			populated.OrchestrationSettings.AddCapability(new CapabilitySetting(Guid.NewGuid()));

			var target = new WorkflowResourcePoolNode(Guid.NewGuid());

			target.CopyOrchestrationSettingsFrom(populated);
			Assert.IsTrue(target.OrchestrationSettings.IsConfigured);
			Assert.AreEqual(1, target.OrchestrationSettings.Capabilities.Count);

			target.CopyOrchestrationSettingsFrom(empty);
			Assert.IsTrue(target.OrchestrationSettings.IsConfigured, "Copying an empty configuration made the target not configured.");
			Assert.AreEqual(0, target.OrchestrationSettings.Capabilities.Count);

			target.CopyOrchestrationSettingsFrom(populated);
			target.CopyOrchestrationSettingsFrom(notConfigured);
			Assert.IsFalse(target.OrchestrationSettings.IsConfigured, "Copying settings that are not configured left the target configured.");
			Assert.AreEqual(0, target.OrchestrationSettings.Capabilities.Count);
		}

		[TestMethod]
		public void Duplicate_KeepsWhetherTheSettingsAreConfigured()
		{
			var workflow = new Workflow { Name = "Workflow" };
			AddNodesInEveryState(workflow.NodeGraph, () => new WorkflowResourcePoolNode(Guid.NewGuid()));

			var job = new Job { Name = "Job", Start = DateTimeOffset.UtcNow, End = DateTimeOffset.UtcNow.AddHours(1) };
			AddNodesInEveryState(job.NodeGraph, () => new JobResourcePoolNode(Guid.NewGuid()));

			var recurringJob = new RecurringJob { Name = "RecurringJob" };
			AddNodesInEveryState(recurringJob.NodeGraph, () => new RecurringJobResourcePoolNode(Guid.NewGuid()));

			AssertNodesInEveryState(workflow.Duplicate().NodeGraph.Nodes, workflow.OrchestrationSettings, workflow.Duplicate().OrchestrationSettings);
			AssertNodesInEveryState(job.Duplicate().NodeGraph.Nodes, job.OrchestrationSettings, job.Duplicate().OrchestrationSettings);
			AssertNodesInEveryState(recurringJob.Duplicate().NodeGraph.Nodes, recurringJob.OrchestrationSettings, recurringJob.Duplicate().OrchestrationSettings);
		}

		[TestMethod]
		public void ConvertBetweenJobAndRecurringJob_KeepsWhetherTheSettingsAreConfigured()
		{
			var job = new Job { Name = "Job", Start = DateTimeOffset.UtcNow.AddHours(1), End = DateTimeOffset.UtcNow.AddHours(2) };
			AddNodesInEveryState(job.NodeGraph, () => new JobResourcePoolNode(Guid.NewGuid()));

			var recurringJob = RecurringJob.FromJob(job);
			AssertNodesInEveryState(recurringJob.NodeGraph.Nodes, job.OrchestrationSettings, recurringJob.OrchestrationSettings);

			var generatedJob = Job.FromRecurringJob(recurringJob, DateTimeOffset.UtcNow.AddDays(1));
			AssertNodesInEveryState(generatedJob.NodeGraph.Nodes, recurringJob.OrchestrationSettings, generatedJob.OrchestrationSettings);
		}

		[TestMethod]
		public void FromWorkflow_KeepsWhetherTheSettingsAreConfigured()
		{
			var setup = new Setup();
			var workflow = new Workflow { Name = $"{setup.Prefix}_Workflow" };
			AddNodesInEveryState(
				workflow.NodeGraph,
				() => new WorkflowResourcePoolNode(setup.Pool),
				x => x.AddConfiguration(new TextConfigurationSetting(setup.TextConfiguration) { Value = "Stored" }));
			workflow = setup.Api.Workflows.Complete(setup.Api.Workflows.Create(workflow));

			var job = Job.FromWorkflow(setup.Api, workflow.Id);

			AssertNodesInEveryState(job.NodeGraph.Nodes, workflow.OrchestrationSettings, job.OrchestrationSettings);
		}

		// Adds three nodes, in this order: without settings, with an empty configuration and with a configured value.
		private static void AddNodesInEveryState<TNode>(NodeGraph<TNode> graph, Func<TNode> createNode, Action<OrchestrationSettings>? addValue = null)
			where TNode : NodeBase
		{
			var notConfigured = createNode();

			var empty = createNode();
			empty.OrchestrationSettings.IsConfigured = true;

			var populated = createNode();
			(addValue ?? (x => x.AddConfiguration(new TextConfigurationSetting(Guid.NewGuid()))))(populated.OrchestrationSettings);

			graph.Add(notConfigured).Add(empty).Add(populated);
		}

		private static void AssertNodesInEveryState(IEnumerable<NodeBase> copiedNodes, OrchestrationSettings sourceOwnerSettings, OrchestrationSettings copiedOwnerSettings)
		{
			var nodes = copiedNodes.ToList();
			Assert.AreEqual(3, nodes.Count);

			Assert.IsFalse(nodes[0].OrchestrationSettings.IsConfigured, "A node without settings was copied as configured.");

			Assert.IsTrue(nodes[1].OrchestrationSettings.IsConfigured, "A node with an empty configuration was copied as not configured.");
			Assert.AreEqual(0, nodes[1].OrchestrationSettings.Configurations.Count);

			Assert.IsTrue(nodes[2].OrchestrationSettings.IsConfigured);
			Assert.AreEqual(1, nodes[2].OrchestrationSettings.Configurations.Count);

			Assert.AreEqual(sourceOwnerSettings.IsConfigured, copiedOwnerSettings.IsConfigured, "The settings of the owner did not keep whether they are configured.");
		}

		private sealed class Setup
		{
			private readonly ResourceManagerHelper resourceManagerHelper;

			internal Setup()
			{
				var dms = MediaOpsPlanSimulation.Create();
				var connection = dms.CreateConnection();
				Api = connection.GetMediaOpsPlanApi();
				resourceManagerHelper = new ResourceManagerHelper(connection.HandleSingleResponseMessage);

				Counter = new CountingConnection(dms.CreateConnection());
				ReadApi = Counter.GetMediaOpsPlanApi();

				Capacity = (NumberCapacity)Api.Capacities.Create(new NumberCapacity { Name = $"{Prefix}_Capacity" });
				TextConfiguration = (TextConfiguration)Api.Configurations.Create(new TextConfiguration { Name = $"{Prefix}_Text" });
				Pool = Api.ResourcePools.Complete(Api.ResourcePools.Create(new ResourcePool { Name = $"{Prefix}_Pool" }));

				var resource = new UnmanagedResource { Name = $"{Prefix}_Resource", Concurrency = 100 };
				resource.AddCapacity(new NumberCapacitySetting(Capacity) { Value = 1000 });
				resource.AssignToPool(Pool);
				Resource = Api.Resources.Complete(Api.Resources.Create(resource));
			}

			internal Guid Prefix { get; } = Guid.NewGuid();

			internal IMediaOpsPlanApi Api { get; }

			internal IMediaOpsPlanApi ReadApi { get; }

			internal CountingConnection Counter { get; }

			internal NumberCapacity Capacity { get; }

			internal TextConfiguration TextConfiguration { get; }

			internal ResourcePool Pool { get; }

			internal Resource Resource { get; }

			internal static IReadOnlyList<OrchestrationSettings> SettingsOf(ApiObject owner)
			{
				switch (owner)
				{
					case Workflow workflow:
						return [workflow.OrchestrationSettings, .. workflow.NodeGraph.Nodes.Select(x => x.OrchestrationSettings)];

					case Job job:
						return [job.OrchestrationSettings, .. job.NodeGraph.Nodes.Select(x => x.OrchestrationSettings)];

					case RecurringJob recurringJob:
						return [recurringJob.OrchestrationSettings, .. recurringJob.NodeGraph.Nodes.Select(x => x.OrchestrationSettings)];

					case ResourcePool pool:
						return [pool.OrchestrationSettings];

					default:
						throw new NotSupportedException();
				}
			}

			internal static bool HasChanges(ApiObject owner)
			{
				return owner.HasChanges;
			}

			internal static void RemoveNode(ApiObject owner)
			{
				switch (owner)
				{
					case Workflow workflow:
						workflow.NodeGraph.Remove(workflow.NodeGraph.Nodes.Single());
						break;

					case Job job:
						job.NodeGraph.Remove(job.NodeGraph.Nodes.Single());
						break;

					default:
						throw new NotSupportedException();
				}
			}

			internal void SwapNodeKeepingItsSettings(ApiObject owner)
			{
				switch (owner)
				{
					case Workflow workflow:
						var workflowNode = workflow.NodeGraph.Nodes.Single();
						var newWorkflowNode = new WorkflowResourcePoolNode(Pool);
						newWorkflowNode.CopyOrchestrationSettingsFrom(workflowNode);
						workflow.NodeGraph.Swap(workflowNode, newWorkflowNode);
						break;

					case Job job:
						var jobNode = job.NodeGraph.Nodes.Single();
						var newJobNode = new JobResourcePoolNode(Pool);
						newJobNode.CopyOrchestrationSettingsFrom(jobNode);
						job.NodeGraph.Swap(jobNode, newJobNode);
						break;

					default:
						throw new NotSupportedException();
				}
			}

			internal ApiObject New(Owner owner)
			{
				var currentTime = DateTime.UtcNow.RoundToNextSecond();

				switch (owner)
				{
					case Owner.Workflow:
						var workflow = new Workflow { Name = $"{Prefix}_Workflow_{Guid.NewGuid()}" };
						workflow.NodeGraph.Add(new WorkflowResourcePoolNode(Pool));
						return workflow;

					case Owner.Job:
						var job = new Job
						{
							Name = $"{Prefix}_Job_{Guid.NewGuid()}",
							Start = currentTime.AddHours(1),
							End = currentTime.AddHours(2),
							PreRollStart = currentTime.AddHours(1),
							PostRollEnd = currentTime.AddHours(2),
						};
						job.NodeGraph.Add(new JobResourcePoolNode(Pool));
						return job;

					case Owner.RecurringJob:
						var recurringJob = new RecurringJob
						{
							Name = $"{Prefix}_RecurringJob_{Guid.NewGuid()}",
							Start = currentTime.AddHours(1),
							Duration = TimeSpan.FromHours(1),
						};
						recurringJob.Pattern.RepeatType = RepeatType.Daily;
						recurringJob.Pattern.RepeatEvery = 1;
						recurringJob.Pattern.EndDate = currentTime.AddDays(10);
						recurringJob.NodeGraph.Add(new RecurringJobResourcePoolNode(Pool));
						return recurringJob;

					case Owner.ResourcePool:
						return new ResourcePool { Name = $"{Prefix}_Pool_{Guid.NewGuid()}" };

					default:
						throw new NotSupportedException();
				}
			}

			internal ApiObject NewWithValues(Owner owner, string value)
			{
				var created = New(owner);
				foreach (var settings in SettingsOf(created))
				{
					settings.AddConfiguration(new TextConfigurationSetting(TextConfiguration) { Value = value });
				}

				return created;
			}

			internal ApiObject Create(ApiObject owner)
			{
				switch (owner)
				{
					case Workflow workflow: return Api.Workflows.Create(workflow);
					case Job job: return Api.Jobs.Create(job);
					case RecurringJob recurringJob: return Api.RecurringJobs.Create(recurringJob);
					case ResourcePool pool: return Api.ResourcePools.Create(pool);
					default: throw new NotSupportedException();
				}
			}

			internal ApiObject Read(ApiObject owner)
			{
				switch (owner)
				{
					case Workflow workflow: return Api.Workflows.Read(workflow.Id);
					case Job job: return Api.Jobs.Read(job.Id);
					case RecurringJob recurringJob: return Api.RecurringJobs.Read(recurringJob.Id);
					case ResourcePool pool: return Api.ResourcePools.Read(pool.Id);
					default: throw new NotSupportedException();
				}
			}

			internal ApiObject Update(ApiObject owner)
			{
				switch (owner)
				{
					case Workflow workflow: return Api.Workflows.Update(workflow);
					case Job job: return Api.Jobs.Update(job);
					case ResourcePool pool: return Api.ResourcePools.Update(pool);
					default: throw new NotSupportedException();
				}
			}

			internal ApiObject ReadWithCounter(ApiObject owner)
			{
				switch (owner)
				{
					case Workflow workflow: return ReadApi.Workflows.Read(workflow.Id);
					case Job job: return ReadApi.Jobs.Read(job.Id);
					case ResourcePool pool: return ReadApi.ResourcePools.Read(pool.Id);
					default: throw new NotSupportedException();
				}
			}

			internal void UpdateWithCounter(IReadOnlyCollection<ApiObject> owners)
			{
				switch (owners.First())
				{
					case Workflow _: ReadApi.Workflows.Update(owners.Cast<Workflow>()); break;
					case Job _: ReadApi.Jobs.Update(owners.Cast<Job>()); break;
					case ResourcePool _: ReadApi.ResourcePools.Update(owners.Cast<ResourcePool>()); break;
					default: throw new NotSupportedException();
				}
			}

			internal void CreateWithCounter(IReadOnlyCollection<ApiObject> owners)
			{
				switch (owners.First())
				{
					case Workflow _: ReadApi.Workflows.Create(owners.Cast<Workflow>()); break;
					case Job _: ReadApi.Jobs.Create(owners.Cast<Job>()); break;
					case ResourcePool _: ReadApi.ResourcePools.Create(owners.Cast<ResourcePool>()); break;
					default: throw new NotSupportedException();
				}
			}

			// Deletes the stored configurations directly, leaving the references of their owners behind.
			internal void DeleteStoredConfigurations(Owner owner)
			{
				var planApi = (MediaOpsPlanApi)Api;
				var ids = GetStoredConfigurationIds(owner);

				if (owner == Owner.ResourcePool)
				{
					foreach (var configuration in planApi.DomHelpers.SlcResourceStudioHelper.GetConfigurations(ids).ToList())
					{
						planApi.DomHelpers.SlcResourceStudioHelper.DomHelper.DomInstances.Delete(configuration.ToInstance());
					}
				}
				else
				{
					foreach (var configuration in planApi.DomHelpers.SlcWorkflowHelper.GetConfigurations(ids).ToList())
					{
						planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.Delete(configuration.ToInstance());
					}
				}

				Assert.AreEqual(0, GetStoredConfigurationIds(owner).Count);
			}

			// The simulation starts empty, so every stored configuration belongs to the objects created by the test.
			internal ICollection<Guid> GetStoredConfigurationIds(Owner owner)
			{
				var planApi = (MediaOpsPlanApi)Api;

				if (owner == Owner.ResourcePool)
				{
					return planApi.DomHelpers.SlcResourceStudioHelper
						.GetConfigurations(DomInstanceExposers.DomDefinitionId.Equal(SlcResource_StudioIds.Definitions.Configuration.Id))
						.Select(x => x.ID.Id)
						.ToList();
				}

				return planApi.DomHelpers.SlcWorkflowHelper
					.GetConfigurations(DomInstanceExposers.DomDefinitionId.Equal(SlcWorkflowIds.Definitions.Configuration.Id))
					.Select(x => x.ID.Id)
					.ToList();
			}

			// The simulation has no SRM engine, so the reservation is marked as ongoing to bring the job to Running.
			internal Job CreateRunningJobWithConfiguredNodes(int nodeCount)
			{
				var currentTime = DateTime.UtcNow.RoundToNextSecond();
				var job = new Job
				{
					Name = $"{Prefix}_Job_{Guid.NewGuid()}",
					Start = currentTime.AddMinutes(-10),
					End = currentTime.AddMinutes(20),
					PreRollStart = currentTime.AddMinutes(-10),
					PostRollEnd = currentTime.AddMinutes(20),
				};

				for (int i = 0; i < nodeCount; i++)
				{
					var node = new JobResourceNode(Pool, Resource);
					node.OrchestrationSettings.AddCapacity(new NumberCapacitySetting(Capacity) { Value = 10 });
					job.NodeGraph.Add(node);
				}

				var confirmedJob = Api.Jobs.Confirm(Api.Jobs.SaveAsTentative(Api.Jobs.Create(job)));

				var reservation = resourceManagerHelper.GetReservationInstances(
					ReservationInstanceExposers.Properties.StringField("Job ID").Equal(Convert.ToString(confirmedJob.Id))).Single();
				reservation.Status = ReservationStatus.Ongoing;
				resourceManagerHelper.AddOrUpdateReservationInstances(reservation);

				return Api.Jobs.TransitionToRunning(confirmedJob);
			}
		}
	}
}
