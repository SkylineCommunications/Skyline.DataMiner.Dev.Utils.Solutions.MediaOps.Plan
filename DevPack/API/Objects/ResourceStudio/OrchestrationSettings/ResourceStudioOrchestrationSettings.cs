namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.Core;

	using StorageResourceStudio = Storage.DOM.SlcResource_Studio;

	internal class ResourceStudioOrchestrationSettings : OrchestrationSettings
	{
		private readonly List<ResourceStudioCapabilitySetting> capabilitySettings = [];
		private readonly List<ResourceStudioDiscreteNumberConfigurationSetting> discreteNumberConfigurationSettings = [];
		private readonly List<ResourceStudioDiscreteTextConfigurationSetting> discreteTextConfigurationSettings = [];
		private readonly List<ResourceStudioNumberCapacitySetting> numberCapacitySettings = [];
		private readonly List<ResourceStudioNumberConfigurationSetting> numberConfigurationSettings = [];
		private readonly List<ResourceStudioOrchestrationEvent> orchestrationEvents = [];
		private readonly List<ResourceStudioRangeCapacitySetting> rangeCapacitySettings = [];
		private readonly List<ResourceStudioTextConfigurationSetting> textConfigurationSettings = [];

		private StorageResourceStudio.ConfigurationInstance originalInstance;
		private StorageResourceStudio.ConfigurationInstance updatedInstance;

		internal ResourceStudioOrchestrationSettings() : base()
		{
		}

		internal ResourceStudioOrchestrationSettings(MediaOpsPlanApi planApi, StorageResourceStudio.ConfigurationInstance instance)
			: this(planApi, instance, CreatePrefetchedLookup(planApi, instance))
		{
		}

		internal ResourceStudioOrchestrationSettings(MediaOpsPlanApi planApi, StorageResourceStudio.ConfigurationInstance instance, ProfileParameterLookup parameters) : base(instance.ID.Id)
		{
			ParseInstance(planApi, instance, parameters ?? CreatePrefetchedLookup(planApi, instance));
			InitTracking();
		}

		public override IReadOnlyCollection<CapabilitySetting> Capabilities => capabilitySettings;

		public override IReadOnlyCollection<CapacitySetting> Capacities => numberCapacitySettings.Concat<CapacitySetting>(rangeCapacitySettings).ToList();

		public override IReadOnlyCollection<ConfigurationSetting> Configurations
		{
			get
			{
				return textConfigurationSettings
					.Concat<ConfigurationSetting>(numberConfigurationSettings)
					.Concat(discreteTextConfigurationSettings)
					.Concat(discreteNumberConfigurationSettings)
					.ToList();
			}
		}

		public override IReadOnlyCollection<OrchestrationEvent> OrchestrationEvents => orchestrationEvents;

		internal StorageResourceStudio.ConfigurationInstance OriginalInstance => originalInstance;

		public override OrchestrationSettings AddCapability(CapabilitySetting capabilitySetting)
		{
			if (capabilitySetting == null)
			{
				throw new ArgumentNullException(nameof(capabilitySetting));
			}

			capabilitySettings.Add(new ResourceStudioCapabilitySetting(capabilitySetting));
			MarkConfigured();
			return this;
		}

		public override OrchestrationSettings AddCapacity(CapacitySetting capacitySetting)
		{
			if (capacitySetting == null)
			{
				throw new ArgumentNullException(nameof(capacitySetting));
			}

			if (capacitySetting is NumberCapacitySetting numberCapacity)
			{
				numberCapacitySettings.Add(new ResourceStudioNumberCapacitySetting(numberCapacity));
			}
			else if (capacitySetting is RangeCapacitySetting rangeCapacity)
			{
				rangeCapacitySettings.Add(new ResourceStudioRangeCapacitySetting(rangeCapacity));
			}
			else
			{
				throw new ArgumentException("The capacity setting type is not supported.", nameof(capacitySetting));
			}

			MarkConfigured();
			return this;
		}

		public override OrchestrationSettings AddConfiguration(ConfigurationSetting configurationSetting)
		{
			if (configurationSetting == null)
			{
				throw new ArgumentNullException(nameof(configurationSetting));
			}

			if (configurationSetting is TextConfigurationSetting textConfiguration)
			{
				textConfigurationSettings.Add(new ResourceStudioTextConfigurationSetting(textConfiguration));
			}
			else if (configurationSetting is NumberConfigurationSetting numberConfiguration)
			{
				numberConfigurationSettings.Add(new ResourceStudioNumberConfigurationSetting(numberConfiguration));
			}
			else if (configurationSetting is DiscreteTextConfigurationSetting discreteTextConfiguration)
			{
				discreteTextConfigurationSettings.Add(new ResourceStudioDiscreteTextConfigurationSetting(discreteTextConfiguration));
			}
			else if (configurationSetting is DiscreteNumberConfigurationSetting discreteNumberConfiguration)
			{
				discreteNumberConfigurationSettings.Add(new ResourceStudioDiscreteNumberConfigurationSetting(discreteNumberConfiguration));
			}
			else
			{
				throw new ArgumentException("The configuration setting type is not supported.", nameof(configurationSetting));
			}

			MarkConfigured();
			return this;
		}

		public override OrchestrationSettings AddOrchestrationEvent(OrchestrationEvent orchestrationEvent)
		{
			if (orchestrationEvent == null)
			{
				throw new ArgumentNullException(nameof(orchestrationEvent));
			}

			orchestrationEvents.Add(new ResourceStudioOrchestrationEvent(orchestrationEvent));
			MarkConfigured();
			return this;
		}

		public override OrchestrationSettings RemoveCapability(CapabilitySetting capabilitySetting)
		{
			if (capabilitySetting == null)
			{
				throw new ArgumentNullException(nameof(capabilitySetting));
			}

			capabilitySettings.RemoveAll(x => x.Equals(capabilitySetting));
			return this;
		}

		public override OrchestrationSettings RemoveCapacity(CapacitySetting capacitySetting)
		{
			if (capacitySetting == null)
			{
				throw new ArgumentNullException(nameof(capacitySetting));
			}

			if (capacitySetting is NumberCapacitySetting)
			{
				numberCapacitySettings.RemoveAll(x => x.Equals(capacitySetting));
			}
			else if (capacitySetting is RangeCapacitySetting)
			{
				rangeCapacitySettings.RemoveAll(x => x.Equals(capacitySetting));
			}

			return this;
		}

		public override OrchestrationSettings RemoveConfiguration(ConfigurationSetting configurationSetting)
		{
			if (configurationSetting == null)
			{
				throw new ArgumentNullException(nameof(configurationSetting));
			}

			if (configurationSetting is TextConfigurationSetting)
			{
				textConfigurationSettings.RemoveAll(x => x.Equals(configurationSetting));
			}
			else if (configurationSetting is NumberConfigurationSetting)
			{
				numberConfigurationSettings.RemoveAll(x => x.Equals(configurationSetting));
			}
			else if (configurationSetting is DiscreteTextConfigurationSetting)
			{
				discreteTextConfigurationSettings.RemoveAll(x => x.Equals(configurationSetting));
			}
			else if (configurationSetting is DiscreteNumberConfigurationSetting)
			{
				discreteNumberConfigurationSettings.RemoveAll(x => x.Equals(configurationSetting));
			}

			return this;
		}

		public override OrchestrationSettings RemoveOrchestrationEvent(OrchestrationEvent orchestrationEvent)
		{
			if (orchestrationEvent == null)
			{
				throw new ArgumentNullException(nameof(orchestrationEvent));
			}

			orchestrationEvents.RemoveAll(x => x.Equals(orchestrationEvent));
			return this;
		}

		public override OrchestrationSettings SetCapabilities(IEnumerable<CapabilitySetting> capabilitySettings)
		{
			if (capabilitySettings == null)
			{
				throw new ArgumentNullException(nameof(capabilitySettings));
			}

			var settings = capabilitySettings.ToList();

			this.capabilitySettings.Clear();
			foreach (var capabilitySetting in settings)
			{
				AddCapability(capabilitySetting);
			}

			MarkConfigured();
			return this;
		}

		public override OrchestrationSettings SetCapacities(IEnumerable<CapacitySetting> capacitySettings)
		{
			if (capacitySettings == null)
			{
				throw new ArgumentNullException(nameof(capacitySettings));
			}

			this.numberCapacitySettings.Clear();
			this.rangeCapacitySettings.Clear();

			foreach (var capacitySetting in capacitySettings)
			{
				AddCapacity(capacitySetting);
			}

			MarkConfigured();
			return this;
		}

		public override OrchestrationSettings SetConfigurations(IEnumerable<ConfigurationSetting> configurationSettings)
		{
			if (configurationSettings == null)
			{
				throw new ArgumentNullException(nameof(configurationSettings));
			}

			this.textConfigurationSettings.Clear();
			this.numberConfigurationSettings.Clear();
			this.discreteTextConfigurationSettings.Clear();
			this.discreteNumberConfigurationSettings.Clear();

			foreach (var configurationSetting in configurationSettings)
			{
				AddConfiguration(configurationSetting);
			}

			MarkConfigured();
			return this;
		}

		public override OrchestrationSettings SetOrchestrationEvents(IEnumerable<OrchestrationEvent> orchestrationEvents)
		{
			if (orchestrationEvents == null)
			{
				throw new ArgumentNullException(nameof(orchestrationEvents));
			}

			var events = orchestrationEvents.ToList();

			this.orchestrationEvents.Clear();
			foreach (var orchestrationEvent in events)
			{
				AddOrchestrationEvent(orchestrationEvent);
			}

			MarkConfigured();
			return this;
		}

		private protected override void ClearSettings()
		{
			capabilitySettings.Clear();
			numberCapacitySettings.Clear();
			rangeCapacitySettings.Clear();
			textConfigurationSettings.Clear();
			numberConfigurationSettings.Clear();
			discreteTextConfigurationSettings.Clear();
			discreteNumberConfigurationSettings.Clear();
			orchestrationEvents.Clear();
		}

		internal StorageResourceStudio.ConfigurationInstance GetInstanceWithChanges()
		{
			if (updatedInstance == null)
			{
				updatedInstance = IsNew ? new StorageResourceStudio.ConfigurationInstance(Id) : originalInstance.Clone();
			}

			updatedInstance.ProfileParameterValues.Clear();
			foreach (var capability in capabilitySettings)
			{
				updatedInstance.ProfileParameterValues.Add(capability.GetSectionWithChanges());
			}

			foreach (var capacity in numberCapacitySettings)
			{
				updatedInstance.ProfileParameterValues.Add(capacity.GetSectionWithChanges());
			}

			foreach (var capacity in rangeCapacitySettings)
			{
				updatedInstance.ProfileParameterValues.Add(capacity.GetSectionWithChanges());
			}

			foreach (var configuration in textConfigurationSettings)
			{
				updatedInstance.ProfileParameterValues.Add(configuration.GetSectionWithChanges());
			}

			foreach (var configuration in numberConfigurationSettings)
			{
				updatedInstance.ProfileParameterValues.Add(configuration.GetSectionWithChanges());
			}

			foreach (var configuration in discreteTextConfigurationSettings)
			{
				updatedInstance.ProfileParameterValues.Add(configuration.GetSectionWithChanges());
			}

			foreach (var configuration in discreteNumberConfigurationSettings)
			{
				updatedInstance.ProfileParameterValues.Add(configuration.GetSectionWithChanges());
			}

			updatedInstance.OrchestrationEvents.Clear();
			foreach (var orchestrationEvent in orchestrationEvents)
			{
				updatedInstance.OrchestrationEvents.Add(orchestrationEvent.GetSectionWithChanges());
			}

			return updatedInstance;
		}

		/// <summary>
		/// Returns the IDs of every profile parameter referenced by the specified configuration, including the ones in
		/// the script execution details of its orchestration events.
		/// </summary>
		/// <param name="instance">The configuration instance.</param>
		/// <returns>The referenced profile parameter IDs.</returns>
		internal static IEnumerable<Guid> CollectProfileParameterIds(StorageResourceStudio.ConfigurationInstance instance)
		{
			if (instance == null)
			{
				return [];
			}

			var settingIds = instance.ProfileParameterValues?.Select(x => x.ProfileParameterId) ?? [];
			var eventIds = instance.OrchestrationEvents?
				.Where(x => x?.ScriptExecutionDetails?.ProfileParameterValues != null)
				.SelectMany(x => x.ScriptExecutionDetails.ProfileParameterValues.Select(y => y.ProfileParameterId)) ?? [];

			return settingIds.Concat(eventIds);
		}

		private static ProfileParameterLookup CreatePrefetchedLookup(MediaOpsPlanApi planApi, StorageResourceStudio.ConfigurationInstance instance)
		{
			var lookup = new ProfileParameterLookup(planApi);
			lookup.Prefetch(CollectProfileParameterIds(instance));
			return lookup;
		}

		private void ParseInstance(MediaOpsPlanApi planApi, StorageResourceStudio.ConfigurationInstance instance, ProfileParameterLookup parameters)
		{
			originalInstance = instance ?? throw new ArgumentNullException(nameof(instance));

			ParseParameterValues(planApi, instance.ProfileParameterValues, parameters);
			ParseOrchestrationEvents(planApi, instance.OrchestrationEvents, parameters);
		}

		private void ParseOrchestrationEvents(MediaOpsPlanApi planApi, IList<StorageResourceStudio.OrchestrationEventsSection> orchestrationEvents, ProfileParameterLookup parameters)
		{
			if (orchestrationEvents == null || orchestrationEvents.Count == 0)
			{
				return;
			}

			foreach (var orchestrationEvent in orchestrationEvents)
			{
				this.orchestrationEvents.Add(new ResourceStudioOrchestrationEvent(planApi, orchestrationEvent, parameters));
			}
		}

		private void ParseParameterValues(MediaOpsPlanApi planApi, IList<StorageResourceStudio.ProfileParameterValuesSection> parameterValues, ProfileParameterLookup parameters)
		{
			if (parameterValues == null || parameterValues.Count == 0)
			{
				return;
			}

			var parametersById = parameters.GetParametersById(parameterValues.Select(pv => pv.ProfileParameterId));

			foreach (var section in parameterValues)
			{
				if (!parametersById.TryGetValue(section.ProfileParameterId, out var profileParameter))
				{
					planApi.Logger.Information(this, $"Profile parameter with ID '{section.ProfileParameterId}' not found.");
					continue;
				}

				if (profileParameter.IsCapability())
				{
					capabilitySettings.Add(new ResourceStudioCapabilitySetting(section));
				}
				else if (profileParameter.IsCapacity())
				{
					ParseParameterValues_Capacity(profileParameter, section);
				}
				else if (profileParameter.IsConfiguration())
				{
					ParseParameterValues_Configuration(profileParameter, section);
				}
			}
		}

		private void ParseParameterValues_Capacity(Net.Profiles.Parameter profileParameter, StorageResourceStudio.ProfileParameterValuesSection section)
		{
			if (profileParameter.IsRange())
			{
				rangeCapacitySettings.Add(new ResourceStudioRangeCapacitySetting(section));
			}
			else
			{
				numberCapacitySettings.Add(new ResourceStudioNumberCapacitySetting(section));
			}
		}

		private void ParseParameterValues_Configuration(Net.Profiles.Parameter profileParameter, StorageResourceStudio.ProfileParameterValuesSection section)
		{
			if (profileParameter.IsText())
			{
				textConfigurationSettings.Add(new ResourceStudioTextConfigurationSetting(section));
			}
			else if (profileParameter.IsNumber())
			{
				numberConfigurationSettings.Add(new ResourceStudioNumberConfigurationSetting(section));
			}
			else if (profileParameter.IsTextDiscrete())
			{
				discreteTextConfigurationSettings.Add(new ResourceStudioDiscreteTextConfigurationSetting(new DiscreteTextConfiguration(profileParameter), section));
			}
			else if (profileParameter.IsNumberDiscrete())
			{
				discreteNumberConfigurationSettings.Add(new ResourceStudioDiscreteNumberConfigurationSetting(new DiscreteNumberConfiguration(profileParameter), section));
			}
		}
	}
}
