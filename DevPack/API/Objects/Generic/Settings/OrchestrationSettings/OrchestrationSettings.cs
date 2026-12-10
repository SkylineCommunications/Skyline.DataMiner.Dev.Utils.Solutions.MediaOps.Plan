namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net.Helper;

	/// <summary>
	/// Represents the base class for orchestration settings.
	/// </summary>
	public abstract class OrchestrationSettings : ApiObject, IEquatable<OrchestrationSettings>
	{
		private bool isConfigured;

		private protected OrchestrationSettings() : base()
		{
			IsNew = true;
		}

		private protected OrchestrationSettings(Guid orchestrationSettingId) : base(orchestrationSettingId)
		{
			IsNew = false;
			isConfigured = true;
		}

		/// <summary>
		/// Gets or sets a value indicating whether the owning object has orchestration settings of its own.
		/// </summary>
		/// <remarks>
		/// Only configured settings are stored when the owning object is saved. Settings that are not configured are not
		/// stored, and settings that were stored before are removed. When someone else changed those stored settings after
		/// they were read, saving the owning object is rejected instead.
		/// <para>
		/// New settings are not configured. Adding or setting capabilities, capacities, configurations or orchestration
		/// events marks them as configured, also when an empty collection is set. Removing values never changes this, so
		/// configured settings that end up empty are stored as an empty configuration.
		/// </para>
		/// <para>
		/// Setting this property to <see langword="false"/> removes all capabilities, capacities, configurations and
		/// orchestration events from these settings.
		/// </para>
		/// </remarks>
		public bool IsConfigured
		{
			get => isConfigured;

			set
			{
				if (!value)
				{
					ClearSettings();
				}

				isConfigured = value;
			}
		}

		/// <summary>
		/// Gets the collection of capability settings.
		/// </summary>
		public abstract IReadOnlyCollection<CapabilitySetting> Capabilities { get; }

		/// <summary>
		/// Gets the collection of capacity settings.
		/// </summary>
		public abstract IReadOnlyCollection<CapacitySetting> Capacities { get; }

		/// <summary>
		/// Gets the collection of configuration settings.
		/// </summary>
		public abstract IReadOnlyCollection<ConfigurationSetting> Configurations { get; }

		/// <summary>
		/// Gets the collection of orchestration events.
		/// </summary>
		public abstract IReadOnlyCollection<OrchestrationEvent> OrchestrationEvents { get; }

		/// <summary>
		/// Gets the references of all settings, including the ones in the execution details of the orchestration events.
		/// </summary>
		/// <returns>The references; settings without a reference are skipped.</returns>
		public IReadOnlyCollection<DataReference> GetReferences()
		{
			return Capabilities.Select(x => x.Reference)
				.Concat(Capacities.Select(x => x.Reference))
				.Concat(Configurations.Select(x => x.Reference))
				.Concat(OrchestrationEvents.Where(x => x?.ExecutionDetails != null).SelectMany(x => x.ExecutionDetails.GetReferences()))
				.Where(x => x != null)
				.ToList();
		}

		/// <summary>
		/// Adds a new capability.
		/// </summary>
		/// <param name="capabilitySetting">The capability setting to add.</param>
		/// <returns>The current <see cref="OrchestrationSettings"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown if <paramref name="capabilitySetting"/> is <see langword="null"/>.</exception>
		public abstract OrchestrationSettings AddCapability(CapabilitySetting capabilitySetting);

		/// <summary>
		/// Removes the specified capability.
		/// </summary>
		/// <param name="capabilitySetting">The capability to remove. Cannot be null.</param>
		/// <returns>The current <see cref="OrchestrationSettings"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown if <paramref name="capabilitySetting"/> is <see langword="null"/>.</exception>
		public abstract OrchestrationSettings RemoveCapability(CapabilitySetting capabilitySetting);

		/// <summary>
		/// Sets the specified collection of capability settings.
		/// </summary>
		/// <param name="capabilitySettings">The capability settings to set. Cannot be null.</param>
		/// <returns>The current <see cref="OrchestrationSettings"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown if <paramref name="capabilitySettings"/> is <see langword="null"/>.</exception>
		public abstract OrchestrationSettings SetCapabilities(IEnumerable<CapabilitySetting> capabilitySettings);

		/// <summary>
		/// Adds a new capacity.
		/// </summary>
		/// <param name="capacitySetting">The capacity setting to add.</param>
		/// <returns>The current <see cref="OrchestrationSettings"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown if <paramref name="capacitySetting"/> is <see langword="null"/>.</exception>
		public abstract OrchestrationSettings AddCapacity(CapacitySetting capacitySetting);

		/// <summary>
		/// Removes the specified capacity.
		/// </summary>
		/// <param name="capacitySetting">The capacity to remove. Cannot be null.</param>
		/// <returns>The current <see cref="OrchestrationSettings"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown if <paramref name="capacitySetting"/> is <see langword="null"/>.</exception>
		public abstract OrchestrationSettings RemoveCapacity(CapacitySetting capacitySetting);

		/// <summary>
		/// Sets the specified collection of capacity settings.
		/// </summary>
		/// <param name="capacitySettings">The capacity settings to set. Cannot be null.</param>
		/// <returns>The current <see cref="OrchestrationSettings"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown if <paramref name="capacitySettings"/> is <see langword="null"/>.</exception>
		public abstract OrchestrationSettings SetCapacities(IEnumerable<CapacitySetting> capacitySettings);

		/// <summary>
		/// Adds a new configuration.
		/// </summary>
		/// <param name="configurationSetting">The configuration setting to add.</param>
		/// <returns>The current <see cref="OrchestrationSettings"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown if <paramref name="configurationSetting"/> is <see langword="null"/>.</exception>
		public abstract OrchestrationSettings AddConfiguration(ConfigurationSetting configurationSetting);

		/// <summary>
		/// Removes the specified configuration.
		/// </summary>
		/// <param name="configurationSetting">The configuration to remove. Cannot be null.</param>
		/// <returns>The current <see cref="OrchestrationSettings"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown if <paramref name="configurationSetting"/> is <see langword="null"/>.</exception>
		public abstract OrchestrationSettings RemoveConfiguration(ConfigurationSetting configurationSetting);

		/// <summary>
		/// Sets the specified collection of configuration settings.
		/// </summary>
		/// <param name="configurationSettings">The configuration settings to set. Cannot be null.</param>
		/// <returns>The current <see cref="OrchestrationSettings"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown if <paramref name="configurationSettings"/> is <see langword="null"/>.</exception>
		public abstract OrchestrationSettings SetConfigurations(IEnumerable<ConfigurationSetting> configurationSettings);

		/// <summary>
		/// Adds a new orchestration event.
		/// </summary>
		/// <param name="orchestrationEvent">The orchestration event to add.</param>
		/// <returns>The current <see cref="OrchestrationSettings"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown if <paramref name="orchestrationEvent"/> is <see langword="null"/>.</exception>
		public abstract OrchestrationSettings AddOrchestrationEvent(OrchestrationEvent orchestrationEvent);

		/// <summary>
		/// Removes the specified orchestration event.
		/// </summary>
		/// <param name="orchestrationEvent">The orchestration event to remove. Cannot be null.</param>
		/// <returns>The current <see cref="OrchestrationSettings"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown if <paramref name="orchestrationEvent"/> is <see langword="null"/>.</exception>
		public abstract OrchestrationSettings RemoveOrchestrationEvent(OrchestrationEvent orchestrationEvent);

		/// <summary>
		/// Sets the specified collection of orchestration events.
		/// </summary>
		/// <param name="orchestrationEvents">The orchestration events to set. Cannot be null.</param>
		/// <returns>The current <see cref="OrchestrationSettings"/> instance.</returns>
		/// <exception cref="ArgumentNullException">Thrown if <paramref name="orchestrationEvents"/> is <see langword="null"/>.</exception>
		public abstract OrchestrationSettings SetOrchestrationEvents(IEnumerable<OrchestrationEvent> orchestrationEvents);

		/// <summary>
		/// Copies the configured state and all values of the specified settings into these settings.
		/// </summary>
		/// <param name="source">The settings to copy from.</param>
		internal void CopyFrom(OrchestrationSettings source)
		{
			if (source == null)
			{
				throw new ArgumentNullException(nameof(source));
			}

			if (!source.IsConfigured)
			{
				IsConfigured = false;
				return;
			}

			SetCapabilities(source.Capabilities.Select(x => x.Clone()));
			SetCapacities(source.Capacities.Select(x => x.Clone()));
			SetConfigurations(source.Configurations.Select(x => x.Clone()));
			SetOrchestrationEvents(source.OrchestrationEvents.Select(x => x.Clone()));
		}

		/// <summary>
		/// Marks these settings as configured after values were added or set.
		/// </summary>
		private protected void MarkConfigured()
		{
			isConfigured = true;
		}

		/// <summary>
		/// Removes all capabilities, capacities, configurations and orchestration events.
		/// </summary>
		private protected abstract void ClearSettings();

		/// <summary>
		/// Checks if the provided object is an OrchestrationEvent instance and compares its properties to determine equality.
		/// </summary>
		/// <param name="obj">Object to compare.</param>
		/// <returns>True, if properties match, else false.</returns>
		public override bool Equals(object obj)
		{
			if (obj is not OrchestrationSettings other)
			{
				return false;
			}

			return Equals(other);
		}

		/// <summary>
		/// Determines whether the current instance and the specified <see cref="OrchestrationSettings"/> object have the same property values.
		/// </summary>
		/// <param name="other">The <see cref="OrchestrationSettings"/> object to compare with the current instance.</param>
		/// <returns>true if the properties of both objects are equal; otherwise, false.</returns>
		public bool Equals(OrchestrationSettings other)
		{
			if (other == null)
			{
				return false;
			}

			bool idsMatch;
			if (IsNew && other.IsNew) // Both objects are new, so we should not compare their IDs.
			{
				idsMatch = true;
			}
			else if (!IsNew && !other.IsNew) // Both objects have been persisted, so we can compare their IDs.
			{
				idsMatch = Id == other.Id;
			}
			else // One object is new and the other is not, so they cannot be equal.
			{
				return false;
			}

			return idsMatch &&
				IsConfigured == other.IsConfigured &&
				Capabilities.ScrambledEquals(other.Capabilities) &&
				Capacities.ScrambledEquals(other.Capacities) &&
				Configurations.ScrambledEquals(other.Configurations) &&
				OrchestrationEvents.ScrambledEquals(other.OrchestrationEvents);
		}

		/// <inheritdoc/>
		public override int GetHashCode()
		{
			unchecked
			{
				int hash = 17;

				// Only include Id in the hash when the object is not new. New objects are considered equal regardless of their Id,
				// so including the Id here would violate the Equals/GetHashCode contract.
				if (!IsNew)
				{
					hash = (hash * 23) + Id.GetHashCode();
				}

				// Settings that are not configured and configured settings without values hold the same (empty) collections.
				hash = (hash * 23) + IsConfigured.GetHashCode();

				foreach (var capability in Capabilities.OrderBy(x => x.Id))
				{
					hash = (hash * 23) + capability.GetHashCode();
				}

				foreach (var capacity in Capacities.OrderBy(x => x.Id))
				{
					hash = (hash * 23) + capacity.GetHashCode();
				}

				foreach (var configuration in Configurations.OrderBy(x => x.Id))
				{
					hash = (hash * 23) + configuration.GetHashCode();
				}

				foreach (var orchestrationEvent in OrchestrationEvents.OrderBy(x => x.EventType))
				{
					hash = (hash * 23) + orchestrationEvent.GetHashCode();
				}

				return hash;
			}
		}

		/// <summary>
		/// Determines whether two <see cref="OrchestrationSettings"/> instances are equal.
		/// </summary>
		/// <param name="left">The left instance to compare.</param>
		/// <param name="right">The right instance to compare.</param>
		/// <returns>true if the instances are equal; otherwise, false.</returns>
		public static bool operator ==(OrchestrationSettings left, OrchestrationSettings right)
		{
			if (ReferenceEquals(left, right))
			{
				return true;
			}

			if (left is null || right is null)
			{
				return false;
			}

			return left.Equals(right);
		}

		/// <summary>
		/// Determines whether two <see cref="OrchestrationSettings"/> instances are not equal.
		/// </summary>
		/// <param name="left">The left instance to compare.</param>
		/// <param name="right">The right instance to compare.</param>
		/// <returns>true if the instances are not equal; otherwise, false.</returns>
		public static bool operator !=(OrchestrationSettings left, OrchestrationSettings right)
		{
			return !(left == right);
		}
	}
}
