namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Globalization;
	using System.Linq;
	using System.Runtime.CompilerServices;

	using Skyline.DataMiner.Solutions.MediaOps.Live.API;
	using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Inputs;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Extensions;
	using Skyline.DataMiner.Utils.SecureCoding.SecureSerialization.Json.Newtonsoft;

	using ConnectivityLevel = Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.ConnectivityManagement.Level;
	using Live = Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using LiveEnums = Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;

	/// <summary>
	/// Provides functionality to handle the orchestration configuration for a job in MediaOps Live.
	/// </summary>
	internal sealed class LiveJobConfigHandler
	{
		private static readonly TimeSpan EventMinSchTime = TimeSpan.FromSeconds(5);

		// MediaOps Live still executes a missed scheduled event for this long after its time.
		private static readonly TimeSpan MissedEventGracePeriod = TimeSpan.FromMinutes(5);

		private static readonly LiveEnums.EventType[] EventTypesInExecutionOrder =
		{
			LiveEnums.EventType.PrerollStart,
			LiveEnums.EventType.PrerollStop,
			LiveEnums.EventType.PostrollStart,
			LiveEnums.EventType.PostrollStop,
		};

		private readonly MediaOpsPlanApi _planApi;
		private readonly Job _job;
		private readonly JobState _targetState;
		private readonly DateTimeOffset _currentTime;
		private readonly Func<DateTimeOffset> _getCurrentTime;
		private readonly bool _supportsPreservingEvents;
		private readonly JobReferenceResolver _referenceResolver;
		private readonly ReferenceDefinitionCache _referenceDefinitions;
		private readonly Live.OrchestrationJobConfiguration _liveConfiguration;
		private readonly HashSet<Guid> _preservedEventIds = new HashSet<Guid>();
		private readonly HashSet<Guid> _rewrittenEventIds = new HashSet<Guid>();
		private readonly Dictionary<LiveEnums.EventType, ExistingOccurrence> _existingOccurrences = new Dictionary<LiveEnums.EventType, ExistingOccurrence>();
		private readonly Lazy<Dictionary<long, ConnectivityLevel>> _lazyLevelsByNumber;
		private readonly Lazy<Dictionary<Guid, Resource>> _lazyResourcesById;
		private readonly Lazy<Dictionary<Guid, ResourcePool>> _lazyResourcePoolsById;

		private DateTimeOffset _saveTime;

		private LiveJobConfigHandler(MediaOpsPlanApi planApi, Job job, JobState targetState, ReferenceDefinitionCache referenceDefinitions, Func<DateTimeOffset> getCurrentTime, bool supportsPreservingEvents)
		{
			_planApi = planApi ?? throw new ArgumentNullException(nameof(planApi));
			_job = job ?? throw new ArgumentNullException(nameof(job));
			_targetState = targetState;
			_getCurrentTime = getCurrentTime ?? throw new ArgumentNullException(nameof(getCurrentTime));
			_supportsPreservingEvents = supportsPreservingEvents;

			_referenceDefinitions = referenceDefinitions ?? new ReferenceDefinitionCache(planApi);
			_referenceResolver = new JobReferenceResolver(planApi, job, _referenceDefinitions);
			_liveConfiguration = planApi.LiveApi.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(job.Id.ToString());

			// MediaOps Live validates the configuration against its own clock when saving, so the decisions are
			// based on the time right after its configuration was loaded and not on when the operation started.
			_currentTime = getCurrentTime();
			_saveTime = _currentTime;

			_lazyLevelsByNumber = new Lazy<Dictionary<long, ConnectivityLevel>>(BuildLevelsByNumber);
			_lazyResourcesById = new Lazy<Dictionary<Guid, Resource>>(BuildResourcesById);
			_lazyResourcePoolsById = new Lazy<Dictionary<Guid, ResourcePool>>(BuildResourcePoolsById);
		}

		private Dictionary<long, ConnectivityLevel> LevelsByNumber => _lazyLevelsByNumber.Value;

		private Dictionary<Guid, Resource> ResourcesById => _lazyResourcesById.Value;

		private Dictionary<Guid, ResourcePool> ResourcePoolsById => _lazyResourcePoolsById.Value;

		// getCurrentTime is evaluated after the Live configuration was loaded and again right before it is saved, because
		// mapping the events can take long enough to bring an event inside the minimum scheduling time of MediaOps Live.
		// supportsPreservingEvents overrides the detection of the installed MediaOps Live version's support for saving while preserving events.
		internal static void SetLiveJobConfigForJob(MediaOpsPlanApi planApi, Job job, JobState targetState, ReferenceDefinitionCache referenceDefinitions, Func<DateTimeOffset> getCurrentTime, bool? supportsPreservingEvents = null)
		{
			if (planApi == null)
			{
				throw new ArgumentNullException(nameof(planApi));
			}

			if (getCurrentTime == null)
			{
				throw new ArgumentNullException(nameof(getCurrentTime));
			}

			if (!planApi.LiveApi.IsInstalled())
			{
				// MediaOps Live is not installed, so no orchestration events can be created.
				return;
			}

			var handler = new LiveJobConfigHandler(planApi, job, targetState, referenceDefinitions, getCurrentTime, supportsPreservingEvents ?? PreservingSave.IsSupported);
			handler.ScheduleOrTriggerEvents();
		}

		internal static void DeleteLiveJobConfigForJob(MediaOpsPlanApi planApi, Job job)
		{
			if (planApi == null)
			{
				throw new ArgumentNullException(nameof(planApi));
			}

			if (job == null)
			{
				throw new ArgumentNullException(nameof(job));
			}

			if (!planApi.LiveApi.IsInstalled())
			{
				// MediaOps Live is not installed, so there is nothing to delete.
				return;
			}

			var orchestrationJob = planApi.LiveApi.Orchestration.GetOrCreateNewOrchestrationJob(job.Id.ToString());
			if (orchestrationJob.OrchestrationEvents.Count == 0)
			{
				return;
			}

			planApi.LiveApi.Orchestration.DeleteJob(orchestrationJob);
		}

		private static LiveEnums.EventType MapEventType(OrchestrationEventType eventType)
		{
			switch (eventType)
			{
				case OrchestrationEventType.PrerollStart: return LiveEnums.EventType.PrerollStart;
				case OrchestrationEventType.PrerollStop: return LiveEnums.EventType.PrerollStop;
				case OrchestrationEventType.PostrollStart: return LiveEnums.EventType.PostrollStart;
				case OrchestrationEventType.PostrollStop: return LiveEnums.EventType.PostrollStop;
				default: throw new InvalidCastException("Cannot convert orchestration event type to a Live event type: " + eventType);
			}
		}

		private static Skyline.DataMiner.Net.Profiles.ParameterValue ToParameterValue(ResolvedValue resolvedValue)
		{
			var parameterValue = new Skyline.DataMiner.Net.Profiles.ParameterValue();

			switch (resolvedValue)
			{
				case DoubleResolvedValue doubleResolved:
					parameterValue.Type = Skyline.DataMiner.Net.Profiles.ParameterValue.ValueType.Double;
					parameterValue.DoubleValue = doubleResolved.Value;
					break;

				case DecimalResolvedValue decimalResolved:
					parameterValue.Type = Skyline.DataMiner.Net.Profiles.ParameterValue.ValueType.Double;
					parameterValue.DoubleValue = (double)decimalResolved.Value;
					break;

				default:
					parameterValue.Type = Skyline.DataMiner.Net.Profiles.ParameterValue.ValueType.String;
					parameterValue.StringValue = Convert.ToString(resolvedValue.GetRawValue(), CultureInfo.InvariantCulture);
					break;
			}

			return parameterValue;
		}

		private void ScheduleOrTriggerEvents()
		{
			if (_targetState == JobState.Draft)
			{
				// A draft job has no orchestration events.
				return;
			}

			if (_targetState == JobState.Completed)
			{
				// Saving would re-validate end events that MediaOps Live may still be executing and fail on them.
				return;
			}

			var eventsToTrigger = new List<Live.OrchestrationEvent>();
			_liveConfiguration.JobInfo.JobName = _job.Name;
			_liveConfiguration.JobInfo.JobDescription = _job.Description;

			if (_targetState == JobState.Tentative)
			{
				// Orchestration events are only created once the job is confirmed. Remove any events that were created
				// previously (e.g. when returning from confirmed to tentative), but only when there is something to remove.
				if (_liveConfiguration.OrchestrationEvents.Any())
				{
					DeleteLiveJobConfigForJob(_planApi, _job);
				}

				return;
			}
			else if (_targetState == JobState.Confirmed || _targetState == JobState.Running)
			{
				// Schedule events in the future and trigger events in the past that did not trigger yet.
				eventsToTrigger = GetEventsToTriggerAndScheduleEvents();
			}
			else if (_targetState == JobState.Canceled)
			{
				if (!_liveConfiguration.OrchestrationEvents.Any())
				{
					// A job that was canceled before it was ever confirmed (e.g. a tentative job) has no orchestration events.
					return;
				}

				CancelEventsIfNotAlreadyTriggered();
			}
			else
			{
				throw new NotSupportedException("Unexpected job state: " + _targetState);
			}

			if (_preservedEventIds.Count > 0 && _supportsPreservingEvents)
			{
				PreservingSave.Save(_planApi.LiveApi, _liveConfiguration, _preservedEventIds);
			}
			else
			{
				if (!_supportsPreservingEvents)
				{
					EnsureEventsLeftUntouchedAreStable();
				}

				_planApi.LiveApi.Orchestration.SaveOrchestrationJobConfiguration(_liveConfiguration);
			}

			if (eventsToTrigger.Any())
			{
				_planApi.LiveApi.Orchestration.ExecuteEventsNowInBackground(eventsToTrigger);
			}
		}

		private List<Live.OrchestrationEvent> GetEventsToTriggerAndScheduleEvents()
		{
			var eventsToTrigger = new List<Live.OrchestrationEvent>();

			foreach (var liveEvent in _liveConfiguration.OrchestrationEvents)
			{
				_existingOccurrences[liveEvent.EventType] = new ExistingOccurrence(liveEvent.ID, liveEvent.EventState, liveEvent.EventTime, HasExecuted(liveEvent));
			}

			var eventTypes = new List<LiveEnums.EventType>();

			// When the job is not already stopping, keep the start events up to date.
			if (!IsEventInThePast(LiveEnums.EventType.PostrollStart))
			{
				eventTypes.Add(LiveEnums.EventType.PrerollStart);
				eventTypes.Add(LiveEnums.EventType.PrerollStop);
			}

			eventTypes.Add(LiveEnums.EventType.PostrollStart);
			eventTypes.Add(LiveEnums.EventType.PostrollStop);

			var refusedEventTypes = new List<LiveEnums.EventType>();

			foreach (var eventType in EventTypesInExecutionOrder)
			{
				switch (DecideOccurrenceAction(eventType, _currentTime))
				{
					case OccurrenceAction.Preserve:
						_preservedEventIds.Add(_existingOccurrences[eventType].Id);
						break;
					case OccurrenceAction.Refuse when eventTypes.Contains(eventType):
						refusedEventTypes.Add(eventType);
						break;
				}
			}

			ThrowIfRefused(refusedEventTypes);

			var scheduledEventTypes = new List<LiveEnums.EventType>();

			foreach (var eventType in eventTypes)
			{
				if (NeedsImmediateTriggeringAndSetEvent(eventType, out var liveEvent))
				{
					eventsToTrigger.Add(liveEvent);
				}
				else if (liveEvent != null)
				{
					scheduledEventTypes.Add(eventType);
				}
			}

			RecheckScheduledEventsAtSaveTime(scheduledEventTypes, eventsToTrigger);
			EnsureImmediateEventsDoNotOvertakePendingEvents(eventsToTrigger);

			return eventsToTrigger;
		}

		// Decides what to do with the occurrence that MediaOps Live already has for an event type, so that the same rules apply
		// when the decisions are made and when they are rechecked right before saving.
		private OccurrenceAction DecideOccurrenceAction(LiveEnums.EventType eventType, DateTimeOffset now)
		{
			if (!_existingOccurrences.TryGetValue(eventType, out var existing))
			{
				return OccurrenceAction.Rewrite;
			}

			var requestedTime = GetEventTimeForEventType(eventType);
			var isRequestedTimeInThePast = requestedTime < now + EventMinSchTime;

			if (existing.Executed)
			{
				// Executing it again would run the event twice. MediaOps Live may execute a scheduled event a few seconds
				// early, so that can already have happened for an occurrence that is still in the future.
				return existing.Time == requestedTime || isRequestedTimeInThePast ? OccurrenceAction.Preserve : OccurrenceAction.Rewrite;
			}

			if (existing.State != LiveEnums.EventState.Confirmed || !existing.Time.HasValue)
			{
				return OccurrenceAction.Rewrite;
			}

			var existingTime = existing.Time.Value;

			// MediaOps Live does not replace the task of an occurrence that is about to be executed (the changed event
			// would be left in Draft state with the old task and nothing would execute it) and it executes the existing
			// occurrence as it is. That is fine when nothing needs to be executed later than that or when it is overdue,
			// but a later time cannot be honored anymore.
			var isAboutToBeExecuted = existingTime <= now + EventMinSchTime && existingTime > now - MissedEventGracePeriod;
			if (isAboutToBeExecuted)
			{
				return requestedTime <= existingTime || (isRequestedTimeInThePast && existingTime <= now) ? OccurrenceAction.Preserve : OccurrenceAction.Refuse;
			}

			// A long overdue occurrence is left alone when its replacement is due as well, so nothing is replayed.
			return isRequestedTimeInThePast && existingTime <= now ? OccurrenceAction.Preserve : OccurrenceAction.Rewrite;
		}

		private void ThrowIfRefused(IReadOnlyCollection<LiveEnums.EventType> refusedEventTypes)
		{
			if (refusedEventTypes.Count > 0)
			{
				throw new NotSupportedException(
					$"Cannot synchronize the orchestration of job '{_job.Id}': the event(s) {String.Join(", ", refusedEventTypes)} are about to be executed by MediaOps Live "
					+ "and cannot be moved to another time anymore. Nothing was saved. Synchronize the job again once the events have been executed.");
			}
		}

		// Mapping the events can take a while, so an event that was scheduled far enough ahead when the decisions were made can
		// have come inside the minimum scheduling time of MediaOps Live by the time it is saved, which Live rejects.
		private void RecheckScheduledEventsAtSaveTime(IEnumerable<LiveEnums.EventType> scheduledEventTypes, List<Live.OrchestrationEvent> eventsToTrigger)
		{
			_saveTime = _getCurrentTime();

			var unsupportedEvents = new List<string>();
			var refusedEventTypes = new List<LiveEnums.EventType>();

			foreach (var eventType in scheduledEventTypes)
			{
				var liveEvent = _liveConfiguration.OrchestrationEvents.Single(e => e.EventType == eventType);

				switch (DecideOccurrenceAction(eventType, _saveTime))
				{
					case OccurrenceAction.Preserve:
						if (_supportsPreservingEvents)
						{
							_preservedEventIds.Add(liveEvent.ID);
						}
						else
						{
							unsupportedEvents.Add($"{eventType} ({_existingOccurrences[eventType].State}, about to be executed)");
						}

						break;
					case OccurrenceAction.Refuse:
						refusedEventTypes.Add(eventType);
						break;
					default:
						if (liveEvent.EventTime.Value < _saveTime + EventMinSchTime)
						{
							liveEvent.EventState = LiveEnums.EventState.Draft;
							eventsToTrigger.Add(liveEvent);
						}

						break;
				}
			}

			ThrowIfRefused(refusedEventTypes);

			if (unsupportedEvents.Count > 0)
			{
				throw CreateUnsupportedEventsException(unsupportedEvents);
			}
		}

		// An event that is dispatched right away does not wait for the earlier events of the job that are left to the scheduler
		// of MediaOps Live, so e.g. a stop could run before its start. Nothing is saved in that case.
		private void EnsureImmediateEventsDoNotOvertakePendingEvents(IEnumerable<Live.OrchestrationEvent> eventsToTrigger)
		{
			var triggeredEventTypes = new HashSet<LiveEnums.EventType>(eventsToTrigger.Select(e => e.EventType));
			var pendingEventTypes = EventTypesInExecutionOrder
				.Where(t => _existingOccurrences.TryGetValue(t, out var existing)
					&& _preservedEventIds.Contains(existing.Id)
					&& existing.State == LiveEnums.EventState.Confirmed
					&& !existing.Executed)
				.ToList();

			var overtakingEventTypes = EventTypesInExecutionOrder
				.Where(t => triggeredEventTypes.Contains(t) && pendingEventTypes.Any(p => Array.IndexOf(EventTypesInExecutionOrder, p) < Array.IndexOf(EventTypesInExecutionOrder, t)))
				.ToList();

			if (overtakingEventTypes.Count > 0)
			{
				throw new NotSupportedException(
					$"Cannot synchronize the orchestration of job '{_job.Id}': the event(s) {String.Join(", ", overtakingEventTypes)} would be executed right away "
					+ $"while the earlier event(s) {String.Join(", ", pendingEventTypes)} are still waiting for MediaOps Live to execute them. "
					+ "Nothing was saved. Synchronize the job again once the earlier events have been executed.");
			}
		}

		// Older MediaOps Live versions rewrite every event of the job when saving, including those that are left untouched here,
		// and cannot be told to skip any of them. That is only harmless for events that cannot change anymore (or cannot
		// start yet): saving an event that Live is executing would roll its progress back and execute it again, and
		// rewriting an event that is due would be rejected.
		private void EnsureEventsLeftUntouchedAreStable()
		{
			var unstableEvents = _liveConfiguration.OrchestrationEvents
				.Where(e => (_preservedEventIds.Contains(e.ID) || !_rewrittenEventIds.Contains(e.ID)) && !IsStableWhenSavedUnchanged(e))
				.Select(e => $"{e.EventType} ({e.EventState}{(e.EventState == LiveEnums.EventState.Draft ? ", handed off" : String.Empty)})")
				.ToList();

			if (unstableEvents.Count > 0)
			{
				throw CreateUnsupportedEventsException(unstableEvents);
			}
		}

		private bool IsStableWhenSavedUnchanged(Live.OrchestrationEventConfiguration liveEvent)
		{
			switch (liveEvent.EventState)
			{
				case LiveEnums.EventState.Completed:
				case LiveEnums.EventState.Failed:
				case LiveEnums.EventState.Cancelled:
					return true;
				case LiveEnums.EventState.Confirmed:
					return liveEvent.EventTime.HasValue && liveEvent.EventTime.Value >= _saveTime + EventMinSchTime;
				default:
					return false;
			}
		}

		private NotSupportedException CreateUnsupportedEventsException(IEnumerable<string> events)
		{
			return new NotSupportedException(
				$"Cannot synchronize the orchestration of job '{_job.Id}': the event(s) {String.Join(", ", events)} are being or are about to be executed by MediaOps Live. "
				+ "The installed MediaOps Live version rewrites every event when saving, which would roll back their progress, execute them again or be rejected, "
				+ "and it cannot preserve them. Nothing was saved. Update MediaOps Live to a version that supports preserving events.");
		}

		private void CancelEventsIfNotAlreadyTriggered()
		{
			CancelEventIfNotAlreadyTriggered(LiveEnums.EventType.PrerollStart);
			CancelEventIfNotAlreadyTriggered(LiveEnums.EventType.PrerollStop);
			CancelEventIfNotAlreadyTriggered(LiveEnums.EventType.PostrollStart);
			CancelEventIfNotAlreadyTriggered(LiveEnums.EventType.PostrollStop);
		}

		private void CancelEventIfNotAlreadyTriggered(LiveEnums.EventType eventType)
		{
			if (!DidEventAlreadyTrigger(eventType))
			{
				SetEventConfig(eventType, LiveEnums.EventState.Cancelled);
			}
		}

		private bool NeedsImmediateTriggeringAndSetEvent(LiveEnums.EventType eventType, out Live.OrchestrationEvent liveEvent)
		{
			liveEvent = null;

			var existingEvent = _liveConfiguration.OrchestrationEvents.SingleOrDefault(e => e.EventType == eventType);
			if (existingEvent != null && _preservedEventIds.Contains(existingEvent.ID))
			{
				return false;
			}

			if (IsEventInThePast(eventType))
			{
				// The event is in the past and did not trigger yet, so it is put in Draft state to trigger it immediately.
				liveEvent = SetEventConfig(eventType, LiveEnums.EventState.Draft);
				return true;
			}

			liveEvent = SetEventConfig(eventType, LiveEnums.EventState.Confirmed);
			return false;
		}

		private Live.OrchestrationEvent SetEventConfig(LiveEnums.EventType eventType, LiveEnums.EventState eventState)
		{
			var liveEventConfig = _liveConfiguration.OrchestrationEvents.SingleOrDefault(e => e.EventType == eventType);
			if (liveEventConfig == null)
			{
				liveEventConfig = new Live.OrchestrationEventConfiguration
				{
					EventType = eventType,
					Name = $"{_job.Name}_{eventType}",
					EventTime = GetEventTimeForEventType(eventType),
				};

				_liveConfiguration.OrchestrationEvents.Add(liveEventConfig);
			}
			else
			{
				liveEventConfig.Name = $"{_job.Name}_{eventType}";
				liveEventConfig.EventTime = GetEventTimeForEventType(eventType);
			}

			liveEventConfig.EventState = eventState;
			_rewrittenEventIds.Add(liveEventConfig.ID);

			SetLiveEventsForJob(liveEventConfig, eventType);

			return liveEventConfig;
		}

		private void SetLiveEventsForJob(Live.OrchestrationEventConfiguration liveEventConfig, LiveEnums.EventType eventType)
		{
			var jobEventSettings = _job.OrchestrationSettings?.OrchestrationEvents
				.FirstOrDefault(e => MapEventType(e.EventType) == eventType);

			BuildScriptConfiguration(jobEventSettings, null, out var scriptName, out var arguments, out var profile);

			liveEventConfig.GlobalOrchestrationScript = scriptName;
			liveEventConfig.GlobalOrchestrationScriptArguments = arguments;
			liveEventConfig.Profile = profile;

			var activeNodes = _job.NodeGraph.Nodes.Where(IsNodeActive).ToList();

			// Remove node configurations for nodes that no longer exist in the job or have already ended.
			var jobNodeIds = activeNodes.Select(n => n.Id).ToHashSet();
			var nodeConfigs = liveEventConfig.Configuration.NodeConfigurations;

			foreach (var nodeConfig in nodeConfigs.Where(n => !jobNodeIds.Contains(n.NodeId)).ToList())
			{
				nodeConfigs.Remove(nodeConfig);
			}

			foreach (var node in activeNodes)
			{
				SetLiveEventForNodeConfig(liveEventConfig, node, eventType);
			}

			liveEventConfig.Configuration.Connections = BuildConnections().ToList();
		}

		private void SetLiveEventForNodeConfig(Live.OrchestrationEventConfiguration liveEventConfig, JobNode node, LiveEnums.EventType eventType)
		{
			var nodeConfigs = liveEventConfig.Configuration.NodeConfigurations;
			var nodeEventConfig = nodeConfigs.SingleOrDefault(n => n.NodeId == node.Id);
			var nodeLabel = GetNodeLabel(node);

			if (nodeEventConfig == null)
			{
				nodeEventConfig = new Live.NodeConfiguration
				{
					NodeId = node.Id,
					NodeLabel = nodeLabel,
				};

				nodeConfigs.Add(nodeEventConfig);
			}
			else
			{
				nodeEventConfig.NodeLabel = nodeLabel;
			}

			var nodeEventSettings = node.OrchestrationSettings?.OrchestrationEvents
				.FirstOrDefault(e => MapEventType(e.EventType) == eventType);

			BuildScriptConfiguration(nodeEventSettings, node.Id, out var scriptName, out var arguments, out var profile);

			nodeEventConfig.OrchestrationScriptName = scriptName;
			nodeEventConfig.OrchestrationScriptArguments = arguments;
			nodeEventConfig.Profile = profile;
		}

		private void BuildScriptConfiguration(OrchestrationEvent eventSettings, string owningNodeId, out string scriptName, out IList<Live.OrchestrationScriptArgument> arguments, out Live.OrchestrationProfile profile)
		{
			var executionDetails = eventSettings?.ExecutionDetails;

			if (executionDetails == null || String.IsNullOrWhiteSpace(executionDetails.ScriptName))
			{
				scriptName = null;
				arguments = new List<Live.OrchestrationScriptArgument>();
				profile = new Live.OrchestrationProfile();
				return;
			}

			var storage = executionDetails.ToStorage();

			scriptName = executionDetails.ScriptName;
			arguments = GetScriptArgumentsFromExecutionDetails(storage, eventSettings.Metadata, owningNodeId);
			profile = GetScriptProfilesFromExecutionDetails(storage, owningNodeId);
			AddDynamicInputs(profile, storage, owningNodeId);
		}

		private IList<Live.OrchestrationScriptArgument> GetScriptArgumentsFromExecutionDetails(Storage.DOM.ScriptExecutionDetails executionDetails, string metadata, string owningNodeId)
		{
			var arguments = new List<Live.OrchestrationScriptArgument>();

			foreach (var dummy in executionDetails.Dummies)
			{
				arguments.Add(new Live.OrchestrationScriptArgument(LiveEnums.OrchestrationScriptArgumentType.Element, dummy.Key, dummy.Value));
			}

			foreach (var dummyReference in executionDetails.DummyReferences.Where(x => x.Value != null))
			{
				if (TryResolveReference(dummyReference.Value, owningNodeId, out var resolved))
				{
					var stringValue = Convert.ToString(resolved.GetRawValue(), CultureInfo.InvariantCulture);
					arguments.Add(new Live.OrchestrationScriptArgument(LiveEnums.OrchestrationScriptArgumentType.Element, dummyReference.Key, stringValue));
				}
			}

			foreach (var parameter in executionDetails.Parameters)
			{
				arguments.Add(new Live.OrchestrationScriptArgument(LiveEnums.OrchestrationScriptArgumentType.Parameter, parameter.Key, parameter.Value));
			}

			foreach (var parameterReference in executionDetails.ParameterReferences.Where(x => x.Value != null))
			{
				if (TryResolveReference(parameterReference.Value, owningNodeId, out var resolved))
				{
					var stringValue = Convert.ToString(resolved.GetRawValue(), CultureInfo.InvariantCulture);
					arguments.Add(new Live.OrchestrationScriptArgument(LiveEnums.OrchestrationScriptArgumentType.Parameter, parameterReference.Key, stringValue));
				}
			}

			if (!String.IsNullOrWhiteSpace(metadata))
			{
				try
				{
					var deserializedMetadata = SecureNewtonsoftDeserialization.DeserializeObject<Dictionary<string, string>>(metadata);

					foreach (var kvp in deserializedMetadata)
					{
						arguments.Add(new Live.OrchestrationScriptArgument(LiveEnums.OrchestrationScriptArgumentType.Metadata, kvp.Key, kvp.Value));
					}
				}
				catch
				{
					// Ignore malformed metadata; it should not block the orchestration events.
				}
			}

			return arguments;
		}

		private Live.OrchestrationProfile GetScriptProfilesFromExecutionDetails(Storage.DOM.ScriptExecutionDetails executionDetails, string owningNodeId)
		{
			var profile = new Live.OrchestrationProfile();

			foreach (var profileParameterValue in executionDetails.ProfileParameterValues)
			{
				if (profileParameterValue.Reference != null)
				{
					// A referenced value is only usable once the target profile parameter can hold it; a dropdown
					// passes on the raw value of the option its display value matched.
					if (TryResolveReference(profileParameterValue.Reference, owningNodeId, out var resolved))
					{
						var target = _referenceDefinitions.GetParameterDefinition(profileParameterValue.ProfileParameterId);

						if (ResolvedValueConverter.TryConvert(resolved, target, out var converted))
						{
							profile.Values.Add(new Live.OrchestrationProfileValue
							{
								Name = profileParameterValue.ProfileParameterId.ToString(),
								Value = ToParameterValue(converted),
							});
						}
					}

					continue;
				}

				var parameterValue = new Skyline.DataMiner.Net.Profiles.ParameterValue
				{
					Type = Skyline.DataMiner.Net.Profiles.ParameterValue.ValueType.String,
					StringValue = profileParameterValue.StringValue,
				};

				if (profileParameterValue.DoubleMinValue.HasValue && profileParameterValue.DoubleMaxValue.HasValue)
				{
					parameterValue.Type = Skyline.DataMiner.Net.Profiles.ParameterValue.ValueType.Range;
					parameterValue.RangeStart = profileParameterValue.DoubleMinValue.Value;
					parameterValue.RangeEnd = profileParameterValue.DoubleMaxValue.Value;
				}
				else if (profileParameterValue.DoubleMaxValue.HasValue)
				{
					parameterValue.Type = Skyline.DataMiner.Net.Profiles.ParameterValue.ValueType.Double;
					parameterValue.DoubleValue = profileParameterValue.DoubleMaxValue.Value;
				}

				profile.Values.Add(new Live.OrchestrationProfileValue
				{
					Name = profileParameterValue.ProfileParameterId.ToString(),
					Value = parameterValue,
				});
			}

			return profile;
		}

		// Dynamic inputs are passed on by field path.
		private void AddDynamicInputs(Live.OrchestrationProfile profile, Storage.DOM.ScriptExecutionDetails executionDetails, string owningNodeId)
		{
			var values = executionDetails.InputValues ?? new Dictionary<string, OrchestrationInputValue>();

			foreach (var inputValue in values.Where(x => x.Value != null))
			{
				profile.SetInputValue(inputValue.Key, inputValue.Value);
			}

			var references = (executionDetails.InputReferences ?? new Dictionary<string, Storage.DOM.DataReferenceStorage>())
				.Where(x => x.Value != null)
				.ToList();

			if (references.Count == 0)
			{
				return;
			}

			// The field a referenced value feeds decides how it is converted; a dropdown only holds one of its own options.
			var inputs = _planApi.LiveApi.Orchestration.Scripts.GetOrchestrationScriptInputInfo(executionDetails.ScriptName, new OrchestrationInputValues(values))?.InputDefinition
				?? throw new InvalidOperationException($"The inputs of orchestration script '{executionDetails.ScriptName}' could not be evaluated, so its linked inputs cannot be resolved.");

			foreach (var reference in references)
			{
				if (inputs.TryGetField(reference.Key, out var field)
					&& TryResolveReference(reference.Value, owningNodeId, out var resolved)
					&& ResolvedValueConverter.TryConvert(resolved, field, out var converted))
				{
					profile.SetInputValue(reference.Key, converted);
				}
			}
		}

		private IEnumerable<Live.Connection> BuildConnections()
		{
			var resourcesById = ResourcesById;

			foreach (var connection in _job.NodeGraph.Connections.Where(c => IsNodeActive(c.From) && IsNodeActive(c.To)))
			{
				if (!connection.From.IsResourceNode(out var sourceResourceNode) ||
					!resourcesById.TryGetValue(sourceResourceNode.ResourceId, out var sourceResource) ||
					sourceResource.VirtualSignalGroupOutputId == Guid.Empty)
				{
					// A connection should not be created without a valid source virtual signal group.
					continue;
				}

				if (!connection.To.IsResourceNode(out var destinationResourceNode) ||
					!resourcesById.TryGetValue(destinationResourceNode.ResourceId, out var destinationResource) ||
					destinationResource.VirtualSignalGroupInputId == Guid.Empty)
				{
					// A connection should not be created without a valid destination virtual signal group.
					continue;
				}

				var liveConnection = new Live.Connection
				{
					SourceNodeId = connection.From.Id,
					DestinationNodeId = connection.To.Id,
					SourceVsg = sourceResource.VirtualSignalGroupOutputId,
					DestinationVsg = destinationResource.VirtualSignalGroupInputId,
				};

				if (TryBuildLevelMapping(connection.Configuration, out var levelMappings))
				{
					if (levelMappings.Count == 0)
					{
						// A shuffle configuration without any resolvable level mappings would be interpreted by MediaOps Live
						// as a default full connection, which would incorrectly broaden access. Omit the connection instead.
						continue;
					}

					liveConnection.LevelMappings = levelMappings;
				}

				yield return liveConnection;
			}
		}

		private bool IsNodeActive(JobNode node)
		{
			// A node only drops out of the orchestration when it was ended before the job itself ends, for example a
			// node that was ended early or swapped out while the job was running. A node that runs until at least the
			// end of the job stays part of the orchestration even when that end lies in the past, which is the case
			// after a manual stop: the stop moves the job end to the current time and clamps every node onto it, and
			// the end events that are triggered by that stop must still orchestrate those nodes.
			// The comparison cannot be an equality check: a node of a job with a post-roll ends at the post-roll end
			// (see JobNodeTimingResolver), which is strictly after the job end, so an equality check would never hold
			// for such a node and would leave the orchestration of a stopped job empty again.
			return node.End > _currentTime || node.End >= _job.End;
		}

		private bool TryBuildLevelMapping(ConnectionConfiguration configuration, out IList<Live.LevelMapping> levelMappings)
		{
			levelMappings = new List<Live.LevelMapping>();

			// Only a shuffle configuration provides explicit level mappings. Any other configuration uses the default
			// behavior that connects each matching level.
			if (configuration is not ShuffleLevelBasedConnectionConfiguration shuffle)
			{
				return false;
			}

			foreach (var mapping in shuffle.LevelMappings)
			{
				// The dictionary maps a destination level number to a source level number.
				if (!LevelsByNumber.TryGetValue(mapping.Value, out var sourceLevel) ||
					!LevelsByNumber.TryGetValue(mapping.Key, out var destinationLevel))
				{
					continue;
				}

				levelMappings.Add(new Live.LevelMapping(
					new Live.Level(sourceLevel.Name, Convert.ToInt32(sourceLevel.Number)),
					new Live.Level(destinationLevel.Name, Convert.ToInt32(destinationLevel.Number))));
			}

			return true;
		}

		private bool TryResolveReference(Storage.DOM.DataReferenceStorage referenceStorage, string owningNodeId, out ResolvedValue resolvedValue)
		{
			resolvedValue = null;

			try
			{
				resolvedValue = _referenceResolver.ResolveValue(referenceStorage.ToDataReference(), owningNodeId);
			}
			catch (CircularReferenceException)
			{
				return false;
			}

			return resolvedValue != null && resolvedValue.IsResolved;
		}

		private bool DidEventAlreadyTrigger(LiveEnums.EventType eventType)
		{
			var liveEventConfig = _liveConfiguration.OrchestrationEvents.SingleOrDefault(e => e.EventType == eventType);
			return liveEventConfig != null && HasExecuted(liveEventConfig);
		}

		private static bool HasExecuted(Live.OrchestrationEventConfiguration liveEventConfig)
		{
			if (liveEventConfig.EventState == LiveEnums.EventState.Completed
				|| liveEventConfig.EventState == LiveEnums.EventState.Failed
				|| liveEventConfig.EventState == LiveEnums.EventState.Configuring)
			{
				return true;
			}

			// Execution is handed off to a deferred script, so an event that was already handed off is still in Draft
			// state for a while. It only counts as triggered when the hand-off happened at or after the time it is
			// currently scheduled for, so an event that is rescheduled to a later time is triggered again.
			return liveEventConfig.ActualStartTime.HasValue
				&& liveEventConfig.EventTime.HasValue
				&& liveEventConfig.ActualStartTime.Value >= liveEventConfig.EventTime.Value;
		}

		private bool IsEventInThePast(LiveEnums.EventType eventType)
		{
			return GetEventTimeForEventType(eventType) < (_currentTime + EventMinSchTime);
		}

		private DateTimeOffset GetEventTimeForEventType(LiveEnums.EventType eventType)
		{
			switch (eventType)
			{
				case LiveEnums.EventType.PrerollStart: return _job.PreRollStart;
				case LiveEnums.EventType.PrerollStop: return _job.Start;
				case LiveEnums.EventType.PostrollStart: return _job.End;
				case LiveEnums.EventType.PostrollStop: return _job.PostRollEnd;
				default: throw new InvalidOperationException("Unexpected event type: " + eventType);
			}
		}

		private Dictionary<long, ConnectivityLevel> BuildLevelsByNumber()
		{
			return _planApi.LiveApi.Levels.ReadAll().SafeToDictionary(x => x.Number);
		}

		private Dictionary<Guid, Resource> BuildResourcesById()
		{
			var resourceIds = new HashSet<Guid>();

			foreach (var node in _job.NodeGraph.Nodes)
			{
				if (node.IsResourceNode(out var resourceNode))
				{
					resourceIds.Add(resourceNode.ResourceId);
				}
			}

			return _planApi.Resources.Read(resourceIds).SafeToDictionary(x => x.Id);
		}

		private Dictionary<Guid, ResourcePool> BuildResourcePoolsById()
		{
			var resourcePoolIds = new HashSet<Guid>();

			foreach (var node in _job.NodeGraph.Nodes)
			{
				if (node.IsResourcePoolNode(out var resourcePoolNode))
				{
					resourcePoolIds.Add(resourcePoolNode.ResourcePoolId);
				}
			}

			return _planApi.ResourcePools.Read(resourcePoolIds).SafeToDictionary(x => x.Id);
		}

		/// <summary>
		/// Determines a human-readable label for the node, so orchestration output does not have to fall back to the node ID.
		/// </summary>
		private string GetNodeLabel(JobNode node)
		{
			if (!String.IsNullOrWhiteSpace(node.Alias))
			{
				return node.Alias.Trim();
			}

			if (node.IsResourceNode(out var resourceNode)
				&& ResourcesById.TryGetValue(resourceNode.ResourceId, out var resource)
				&& !String.IsNullOrWhiteSpace(resource.Name))
			{
				return resource.Name;
			}

			if (node.IsResourcePoolNode(out var resourcePoolNode)
				&& ResourcePoolsById.TryGetValue(resourcePoolNode.ResourcePoolId, out var resourcePool)
				&& !String.IsNullOrWhiteSpace(resourcePool.Name))
			{
				return resourcePool.Name;
			}

			return null;
		}

		// The preserving save only exists in newer MediaOps Live versions. It is called from a method of its own that is never
		// inlined, so that older versions, which lack it, can still JIT-compile and run every other method of this handler.
		private enum OccurrenceAction
		{
			Rewrite,
			Preserve,
			Refuse,
		}

		private sealed class ExistingOccurrence
		{
			internal ExistingOccurrence(Guid id, LiveEnums.EventState state, DateTimeOffset? time, bool executed)
			{
				Id = id;
				State = state;
				Time = time;
				Executed = executed;
			}

			internal Guid Id { get; }

			internal LiveEnums.EventState State { get; }

			internal DateTimeOffset? Time { get; }

			internal bool Executed { get; }
		}

		private static class PreservingSave
		{
			private const string MethodName = "SaveOrchestrationJobConfigurationPreservingEvents";

			private static readonly Lazy<bool> IsSupportedLazy = new Lazy<bool>(DetectSupport);

			internal static bool IsSupported => IsSupportedLazy.Value;

			[MethodImpl(MethodImplOptions.NoInlining)]
			internal static void Save(IMediaOpsLiveApi liveApi, Live.OrchestrationJobConfiguration configuration, HashSet<Guid> preservedEventIds)
			{
				liveApi.Orchestration.SaveOrchestrationJobConfigurationPreservingEvents(configuration, preservedEventIds);
			}

			private static bool DetectSupport()
			{
				var orchestrationType = typeof(IMediaOpsLiveApi).GetProperty(nameof(IMediaOpsLiveApi.Orchestration))?.PropertyType;
				if (orchestrationType == null)
				{
					return false;
				}

				return orchestrationType.GetMethods()
					.Concat(orchestrationType.GetInterfaces().SelectMany(x => x.GetMethods()))
					.Any(x => x.Name == MethodName);
			}
		}
	}
}
