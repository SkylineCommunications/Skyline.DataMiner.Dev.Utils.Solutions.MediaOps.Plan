namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Globalization;
	using System.Linq;

	using Skyline.DataMiner.Core.DataMinerSystem.Common;
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Live.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.Core;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Tools;

	using CoreResource = Skyline.DataMiner.Net.Messages.Resource;
	using DmsElementState = Skyline.DataMiner.Core.DataMinerSystem.Common.ElementState;
	using Live = Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.Orchestration;
	using LiveEnums = Skyline.DataMiner.Solutions.MediaOps.Live.API.Enums;
	using LiveVirtualSignalGroup = Skyline.DataMiner.Solutions.MediaOps.Live.API.Objects.ConnectivityManagement.VirtualSignalGroup;

	/// <summary>Validates jobs against their Resource Studio, core DataMiner, and MediaOps Live dependencies.</summary>
	internal sealed class JobValidator
	{
		private const int MaxErrorMessageLength = 300;

		private static readonly string[] StartActionsFailureBlockingErrorCodes =
		[
			GenericJobValidationError.ErrorCode,
			DomResourceNotFoundJobValidationError.ErrorCode,
			CoreResourceNotFoundJobValidationError.ErrorCode,
			DomResourceInvalidJobValidationError.ErrorCode,
			CoreResourceUnavailableJobValidationError.ErrorCode,
			ResourceElementUnavailableJobValidationError.ErrorCode,
		];

		private readonly IMediaOpsLiveApi liveApi;
		private readonly MediaOpsPlanApi planApi;
		private readonly bool recheckRaisedElementErrorsOnly;

		/// <summary>Initializes a new instance of the <see cref="JobValidator"/> class.</summary>
		/// <param name="planApi">The MediaOps Plan API used to retrieve validation data.</param>
		/// <param name="recheckRaisedElementErrorsOnly">
		/// When <see langword="true"/> (the revalidation of a job update), only the elements of the resource nodes that
		/// are flagged on a job that already reports <see cref="ResourceElementUnavailableJobValidationError"/> are read,
		/// as an update only clears that error and never raises it. This keeps element reads out of ordinary saves.
		/// </param>
		public JobValidator(MediaOpsPlanApi planApi, bool recheckRaisedElementErrorsOnly = false)
		{
			this.planApi = planApi ?? throw new ArgumentNullException(nameof(planApi));
			this.liveApi = planApi.LiveApi;
			this.recheckRaisedElementErrorsOnly = recheckRaisedElementErrorsOnly;
		}

		/// <summary>Validates jobs using shared bulk reads for all referenced objects.</summary>
		public IReadOnlyCollection<JobValidationResult> Validate(IEnumerable<Job> jobs)
		{
			if (jobs == null)
			{
				throw new ArgumentNullException(nameof(jobs));
			}

			var jobList = jobs.ToList();
			if (jobList.Any(job => job == null))
			{
				throw new ArgumentException("The jobs collection cannot contain null values.", nameof(jobs));
			}

			// Keyed by reference: job equality covers the lazily read orchestration settings, so hashing a job could read them.
			var results = jobList.ToDictionary(job => job, job => new JobValidationResult(job), ObjectReferenceComparer<Job>.Instance);
			if (jobList.Count == 0)
			{
				return Array.Empty<JobValidationResult>();
			}

			try
			{
				// The orchestration settings of the jobs are validated and read lazily, so they are read up front in a single
				// batch. A failed read is reported as a validation error like any other failure below.
				Job.LoadOrchestrationSettings(jobList);

				var context = BuildContext(jobList);
				foreach (var job in jobList)
				{
					Validate(job, results[job], context);
				}
			}
			catch (Exception exception)
			{
				foreach (var result in results.Values)
				{
					result.SetError(new GenericJobValidationError(exception));
				}
			}

			foreach (var result in results.Values)
			{
				KeepStartActionsFailureWhileUnresolved(result);
			}

			return jobList.Select(job => results[job]).ToList().AsReadOnly();
		}

		// A start actions failure is reported by the Resource Manager, not detected by the validation, so the error that is
		// already on the job is kept as long as one of its resources is still unavailable (or the validation failed). A job
		// that is running, completed or canceled no longer has a pending start, so the error is dropped for those jobs (for
		// example when its removal failed on the transition to running).
		private static void KeepStartActionsFailureWhileUnresolved(JobValidationResult result)
		{
			var existing = result.Job.Errors.FirstOrDefault(error => error.Code == StartActionsFailedJobValidationError.ErrorCode);
			if (existing == null
				|| result.Job.State == JobState.Running
				|| result.Job.State == JobState.Completed
				|| result.Job.State == JobState.Canceled
				|| !StartActionsFailureBlockingErrorCodes.Any(result.HasError))
			{
				return;
			}

			result.SetError(new StartActionsFailedJobValidationError(existing.Message));
		}

		private ValidationContext BuildContext(IReadOnlyCollection<Job> jobs)
		{
			var now = DateTimeOffset.UtcNow;
			var resourceIds = jobs.SelectMany(job => GetActiveResourceNodes(job, now)).Select(node => node.ResourceId).Distinct().ToList();
			var resources = planApi.Resources.Read(resourceIds).ToDictionary(resource => resource.Id);

			var coreResourceIds = resources.Values.Select(resource => resource.CoreResourceId).Where(id => id != Guid.Empty).Distinct().ToList();
			var coreResources = planApi.CoreHelpers.ResourceManagerHelper
				.GetResources(coreResourceIds, id => Skyline.DataMiner.Net.Messages.ResourceExposers.ID.Equal(id))
				.ToDictionary(resource => resource.ID);

			// Read on every validation (not through the API's cache), as element states change at any time.
			var elementIds = jobs
				.SelectMany(job => GetActiveResourceNodes(job, now).Where(node => ChecksElement(job, node)))
				.Select(node => resources.TryGetValue(node.ResourceId, out var resource) ? GetLinkedElementId(resource) : null)
				.Where(id => id.HasValue)
				.Select(id => id.Value)
				.Distinct()
				.ToList();
			var elements = GetElements(elementIds, out var failedElementReads);

			var reservationsByJob = GetReservationsByJob(jobs);

			var liveIsInstalled = liveApi.IsInstalled();
			var virtualSignalGroupIds = resources.Values
				.SelectMany(resource => new[] { resource.VirtualSignalGroupInputId, resource.VirtualSignalGroupOutputId })
				.Where(id => id != Guid.Empty)
				.Distinct()
				.ToList();
			var virtualSignalGroupsById = liveIsInstalled
				? liveApi.VirtualSignalGroups.Read(virtualSignalGroupIds)
				: new Dictionary<Guid, LiveVirtualSignalGroup>();

			var connectedObjects = jobs.SelectMany(job => FlowRuleEvaluator.GetConnectedObjects(job.NodeGraph)).Distinct().ToList();
			var flowRulesByOwner = FlowRuleEvaluationHandler.ReadByOwner(planApi, connectedObjects);

			return new ValidationContext(now, resources, coreResources, elements, failedElementReads, ChecksElement, reservationsByJob, virtualSignalGroupsById, liveIsInstalled, new ReferenceDefinitionCache(planApi), flowRulesByOwner);
		}

		private bool ChecksElement(Job job, JobResourceNode node)
		{
			return !recheckRaisedElementErrorsOnly
				|| (node.HasError && job.Errors.Any(error => error.Code == ResourceElementUnavailableJobValidationError.ErrorCode));
		}

		// One request per element; an element that doesn't exist (anymore) is left out, so it's reported as not found. Any
		// other failure is kept per element, so only the jobs that use that element fail their validation.
		private IReadOnlyDictionary<DmsElementId, IDmsElement> GetElements(IReadOnlyCollection<DmsElementId> elementIds, out IReadOnlyDictionary<DmsElementId, Exception> failedReads)
		{
			var elements = new Dictionary<DmsElementId, IDmsElement>();
			var failures = new Dictionary<DmsElementId, Exception>();
			foreach (var elementId in elementIds)
			{
				try
				{
					elements[elementId] = planApi.CoreHelpers.Dms.GetElement(elementId);
				}
				catch (ElementNotFoundException)
				{
					// Reported as not found.
				}
				catch (Exception exception)
				{
					failures[elementId] = exception;
				}
			}

			failedReads = failures;
			return elements;
		}

		/// <summary>Retrieves the reservation of each job.</summary>
		private IReadOnlyDictionary<Job, ReservationInstance> GetReservationsByJob(IReadOnlyCollection<Job> jobs)
		{
			var reservationsByJobId = JobReservationLookup.GetReservationsByJobId(planApi, jobs.Select(job => job.Id));

			var result = new Dictionary<Job, ReservationInstance>();
			foreach (var job in jobs)
			{
				if (reservationsByJobId.TryGetValue(job.Id, out var reservations))
				{
					result[job] = reservations[0];
				}
			}

			return result;
		}

		private void Validate(Job job, JobValidationResult result, ValidationContext context)
		{
			try
			{
				var resources = ValidateResources(job, result, context);
				context.ReservationsByJob.TryGetValue(job, out var reservation);

				ValidateReservation(reservation, result);
				ValidateVirtualSignalGroups(resources, result, context);
				ValidateFlowRules(job, result, context);
				ValidateReferences(job, reservation, result, context);
			}
			catch (Exception exception)
			{
				result.SetError(new GenericJobValidationError(exception));
			}
		}

		private static IReadOnlyCollection<Resource> ValidateResources(Job job, JobValidationResult result, ValidationContext context)
		{
			var resources = new Dictionary<Guid, Resource>();
			var unavailableElements = new Dictionary<Guid, string>();
			foreach (var node in GetActiveResourceNodes(job, context.Now))
			{
				if (!context.Resources.TryGetValue(node.ResourceId, out var resource))
				{
					result.SetError(new DomResourceNotFoundJobValidationError(node.ResourceId, node.Id));
					continue;
				}

				resources[resource.Id] = resource;
				if (resource.State != ResourceState.Complete)
				{
					result.SetError(new DomResourceInvalidJobValidationError($"Resource '{resource.Name}' is not in complete state"));
				}

				if (context.ChecksElement(job, node))
				{
					var elementId = GetLinkedElementId(resource);
					if (elementId.HasValue && context.FailedElementReads.TryGetValue(elementId.Value, out var readFailure))
					{
						result.SetError(new GenericJobValidationError(readFailure));
					}
					else if (TryGetElementUnavailableReason(resource, context, out var reason))
					{
						unavailableElements[resource.Id] = $"'{resource.Name}' ({reason})";
						result.AddElementUnavailableNodeId(node.Id);
					}
				}

				if (resource.CoreResourceId == Guid.Empty)
				{
					continue;
				}

				if (!context.CoreResources.TryGetValue(resource.CoreResourceId, out var coreResource))
				{
					result.SetError(new CoreResourceNotFoundJobValidationError(resource.CoreResourceId, resource.Name));
				}
				else if (coreResource.Mode != ResourceMode.Available)
				{
					result.SetError(new CoreResourceUnavailableJobValidationError(coreResource.Name, Convert.ToString(coreResource.Mode)));
				}
			}

			if (unavailableElements.Count > 0)
			{
				result.SetError(new ResourceElementUnavailableJobValidationError(ComposeElementUnavailableMessage(unavailableElements.Values)));
			}

			return resources.Values.ToList().AsReadOnly();
		}

		private static DmsElementId? GetLinkedElementId(Resource resource)
		{
			switch (resource)
			{
				case ElementResource elementResource when elementResource.AgentId > 0 && elementResource.ElementId > 0:
					return new DmsElementId(elementResource.AgentId, elementResource.ElementId);

				case VirtualFunctionResource virtualFunctionResource when virtualFunctionResource.AgentId > 0 && virtualFunctionResource.ElementId > 0:
					return new DmsElementId(virtualFunctionResource.AgentId, virtualFunctionResource.ElementId);

				default:
					return null;
			}
		}

		private static bool TryGetElementUnavailableReason(Resource resource, ValidationContext context, out string reason)
		{
			reason = null;

			var elementId = GetLinkedElementId(resource);
			if (!elementId.HasValue)
			{
				return false;
			}

			if (!context.Elements.TryGetValue(elementId.Value, out var element) || element.State == DmsElementState.Deleted)
			{
				reason = $"element {elementId.Value.Value} not found";
				return true;
			}

			switch (element.State)
			{
				case DmsElementState.Paused:
				case DmsElementState.Stopped:
				case DmsElementState.Error:
					reason = $"element '{element.Name}' is {element.State}";
					return true;

				default:
					return false;
			}
		}

		private static string ComposeElementUnavailableMessage(IReadOnlyCollection<string> resources)
		{
			var message = $"Resources linked to an unavailable element: {String.Join(", ", resources)}.";
			return message.Length <= MaxErrorMessageLength ? message : $"{resources.Count} resources are linked to an element that is paused, stopped, in error or no longer exists.";
		}

		private static void ValidateReservation(ReservationInstance reservation, JobValidationResult result)
		{
			if (reservation == null || !reservation.IsQuarantined)
			{
				return;
			}

			result.SetError(new QuarantinedReservationJobValidationError(ComposeQuarantineMessage(reservation, result)));
		}

		private static void ValidateVirtualSignalGroups(IEnumerable<Resource> resources, JobValidationResult result, ValidationContext context)
		{
			if (!context.LiveIsInstalled)
			{
				return;
			}

			foreach (var resource in resources)
			{
				ValidateVirtualSignalGroup(resource, resource.VirtualSignalGroupInputId, LiveEnums.EndpointRole.Destination, "input", result, context);
				ValidateVirtualSignalGroup(resource, resource.VirtualSignalGroupOutputId, LiveEnums.EndpointRole.Source, "output", result, context);
			}
		}

		private static void ValidateVirtualSignalGroup(Resource resource, Guid virtualSignalGroupId, LiveEnums.EndpointRole expectedRole, string direction, JobValidationResult result, ValidationContext context)
		{
			if (virtualSignalGroupId == Guid.Empty)
			{
				return;
			}

			if (!context.VirtualSignalGroups.TryGetValue(virtualSignalGroupId, out var virtualSignalGroup))
			{
				result.SetError(new VirtualSignalGroupNotFoundJobValidationError(direction, virtualSignalGroupId, resource.Name));
				return;
			}

			if (virtualSignalGroup.Role != expectedRole)
			{
				result.SetError(new VirtualSignalGroupInvalidRoleJobValidationError(direction, virtualSignalGroupId, Convert.ToString(virtualSignalGroup.Role), Convert.ToString(expectedRole), resource.Name));
			}
		}

		private void ValidateReferences(Job job, ReservationInstance reservation, JobValidationResult result, ValidationContext context)
		{
			if (job.State == JobState.Draft || job.State == JobState.Tentative)
			{
				return;
			}

			var resolver = new JobReferenceResolver(planApi, job, context.ReferenceDefinitions);
			var resolution = new JobReferenceValidator(resolver, context.ReferenceDefinitions).Resolve(job);
			if (!resolution.IsValid)
			{
				result.SetError(new UnresolvedReferencesJobValidationError(ComposeUnresolvedReferencesMessage(resolution.UnresolvedReferences)));
			}

			ValidateReservationRequirementsStillMatch(job, reservation, resolution, result);
			ValidateLiveEventsStillMatch(job, resolver, context.ReferenceDefinitions, result, context.LiveIsInstalled);
		}

		private static void ValidateReservationRequirementsStillMatch(Job job, ReservationInstance reservation, JobReferenceResolution resolution, JobValidationResult result)
		{
			if (reservation == null)
			{
				return;
			}

			var usagesByNodeId = (reservation.ResourcesInReservationInstance ?? new List<ResourceUsageDefinition>())
				.OfType<ServiceResourceUsageDefinition>()
				.GroupBy(usage => usage.ServiceDefinitionNodeID)
				.ToDictionary(group => group.Key, group => group.Last());
			var mismatches = new List<string>();

			foreach (var node in GetResourceNodes(job))
			{
				if (!node.CoreReservationNodeId.HasValue || !usagesByNodeId.TryGetValue(node.CoreReservationNodeId.Value, out var usage))
				{
					continue;
				}

				foreach (var capability in node.OrchestrationSettings.Capabilities.Where(setting => setting.HasReference))
				{
					if (TryGetResolvedValue(resolution, node.Id, capability, out var resolvedValue))
					{
						var booked = usage.RequiredCapabilities?.FirstOrDefault(required => required.CapabilityProfileID == capability.Id)?.RequiredDiscreet;

						// A capability is booked on the display value, since its options have no separate display name.
						var resolved = resolvedValue.DisplayValue;
						if (booked != null && !String.Equals(booked, resolved, StringComparison.Ordinal))
						{
							mismatches.Add($"Capability '{capability.Id}' of {GetNodeDisplayName(node)} resolves to '{resolved}' but the reservation was booked with '{booked}'");
						}
					}
				}

				foreach (var capacity in node.OrchestrationSettings.Capacities.OfType<NumberCapacitySetting>().Where(setting => setting.HasReference))
				{
					if (TryGetResolvedValue(resolution, node.Id, capacity, out var resolvedValue) && ResolvedValueConverter.TryGetNumber(resolvedValue, out var resolved))
					{
						var booked = usage.RequiredCapacities?.FirstOrDefault(required => required.CapacityProfileID == capacity.Id);
						if (booked != null && booked.DecimalQuantity != resolved)
						{
							mismatches.Add($"Capacity '{capacity.Id}' of {GetNodeDisplayName(node)} resolves to '{FormatValue(resolvedValue.GetRawValue())}' but the reservation was booked with '{booked.DecimalQuantity.ToString(CultureInfo.InvariantCulture)}'");
						}
					}
				}
			}

			if (mismatches.Count > 0)
			{
				result.SetError(new ReservationRequirementsMismatchJobValidationError(ComposeReservationMismatchMessage(mismatches)));
			}
		}

		private void ValidateLiveEventsStillMatch(Job job, JobReferenceResolver resolver, ReferenceDefinitionCache definitions, JobValidationResult result, bool liveIsInstalled)
		{
			if (!liveIsInstalled)
			{
				return;
			}

			var scheduledConfiguration = liveApi.Orchestration.GetOrCreateNewOrchestrationJobConfiguration(job.Id.ToString());
			if (scheduledConfiguration?.OrchestrationEvents == null || scheduledConfiguration.OrchestrationEvents.Count == 0)
			{
				return;
			}

			var mismatches = new List<string>();

			foreach (var orchestrationEvent in GetEventsWithExecutionDetails(job.OrchestrationSettings))
			{
				if (TryGetScheduledEvent(scheduledConfiguration, orchestrationEvent, out var liveEventType, out var scheduledEvent))
				{
					CompareEvent(orchestrationEvent.ExecutionDetails, null, $"the '{liveEventType}' live event", scheduledEvent.GlobalOrchestrationScriptArguments, scheduledEvent.Profile, resolver, definitions, mismatches);
				}
			}

			// Node events are scheduled as node configurations of the live event, with their references resolved for the owning node.
			foreach (var node in job.NodeGraph.Nodes)
			{
				foreach (var orchestrationEvent in GetEventsWithExecutionDetails(node.OrchestrationSettings))
				{
					if (!TryGetScheduledEvent(scheduledConfiguration, orchestrationEvent, out var liveEventType, out var scheduledEvent))
					{
						continue;
					}

					var nodeConfiguration = scheduledEvent.Configuration?.NodeConfigurations?.FirstOrDefault(item => item.NodeId == node.Id);
					if (nodeConfiguration != null)
					{
						CompareEvent(orchestrationEvent.ExecutionDetails, node.Id, $"{GetNodeDisplayName(node)} in the '{liveEventType}' live event", nodeConfiguration.OrchestrationScriptArguments, nodeConfiguration.Profile, resolver, definitions, mismatches);
					}
				}
			}

			if (mismatches.Count > 0)
			{
				result.SetError(new LiveEventsMismatchJobValidationError(ComposeLiveEventMismatchMessage(mismatches)));
			}
		}

		private static IEnumerable<OrchestrationEvent> GetEventsWithExecutionDetails(OrchestrationSettings settings)
		{
			return settings?.OrchestrationEvents?.Where(item => item.ExecutionDetails != null) ?? Enumerable.Empty<OrchestrationEvent>();
		}

		private static bool TryGetScheduledEvent(Live.OrchestrationJobConfiguration scheduledConfiguration, OrchestrationEvent orchestrationEvent, out LiveEnums.EventType liveEventType, out Live.OrchestrationEventConfiguration scheduledEvent)
		{
			scheduledEvent = null;

			if (!TryMapEventType(orchestrationEvent.EventType, out liveEventType))
			{
				return false;
			}

			var eventType = liveEventType;
			scheduledEvent = scheduledConfiguration.OrchestrationEvents.FirstOrDefault(item => item.EventType == eventType);
			return scheduledEvent != null;
		}

		private void CompareEvent(ScriptExecutionDetails executionDetails, string owningNodeId, string target, IEnumerable<Live.OrchestrationScriptArgument> scheduledArguments, Live.OrchestrationProfile scheduledProfile, JobReferenceResolver resolver, ReferenceDefinitionCache definitions, ICollection<string> mismatches)
		{
			CompareArguments(executionDetails.ScriptParameters.Where(item => item.HasReference).Select(item => (item.Name, item.Reference)), LiveEnums.OrchestrationScriptArgumentType.Parameter, target, owningNodeId, scheduledArguments, resolver, mismatches);
			CompareArguments(executionDetails.ScriptElements.Where(item => item.HasReference).Select(item => (item.Name, item.Reference)), LiveEnums.OrchestrationScriptArgumentType.Element, target, owningNodeId, scheduledArguments, resolver, mismatches);
			CompareProfileSettings(executionDetails.Capabilities.Cast<Setting>().Concat(executionDetails.Capacities).Concat(executionDetails.Configurations), target, owningNodeId, scheduledProfile, resolver, definitions, mismatches);
			CompareDynamicInputs(executionDetails, target, owningNodeId, scheduledProfile, resolver, mismatches);
		}

		private static void CompareArguments(IEnumerable<(string Name, DataReference Reference)> references, LiveEnums.OrchestrationScriptArgumentType type, string target, string owningNodeId, IEnumerable<Live.OrchestrationScriptArgument> scheduledArguments, JobReferenceResolver resolver, ICollection<string> mismatches)
		{
			if (scheduledArguments == null)
			{
				return;
			}

			foreach (var reference in references)
			{
				if (!TryResolveReference(resolver, reference.Reference, owningNodeId, out var value))
				{
					continue;
				}

				var scheduled = scheduledArguments.FirstOrDefault(argument => argument.Type == type && String.Equals(argument.Name, reference.Name, StringComparison.Ordinal));
				var expected = FormatValue(value.GetRawValue());
				if (scheduled != null && !String.Equals(scheduled.Value, expected, StringComparison.Ordinal))
				{
					mismatches.Add($"The '{reference.Name}' value of {target} resolves to '{expected}' but was scheduled with '{scheduled.Value}'");
				}
			}
		}

		private static void CompareProfileSettings(IEnumerable<Setting> settings, string target, string owningNodeId, Live.OrchestrationProfile scheduledProfile, JobReferenceResolver resolver, ReferenceDefinitionCache definitions, ICollection<string> mismatches)
		{
			if (scheduledProfile?.Values == null)
			{
				return;
			}

			foreach (var setting in settings.Where(item => item.HasReference))
			{
				// The live event was scheduled with the value as the target parameter takes it, so compare it the same way.
				if (!TryResolveReference(resolver, setting.Reference, owningNodeId, out var value)
					|| !ResolvedValueConverter.TryConvert(value, definitions.GetParameterDefinition(setting.Id), out var converted))
				{
					continue;
				}

				var scheduled = scheduledProfile.Values.FirstOrDefault(item => String.Equals(item.Name, setting.Id.ToString(), StringComparison.Ordinal));
				var expected = FormatValue(converted.GetRawValue());
				var actual = scheduled == null ? null : FormatScheduledProfileValue(scheduled.Value);
				if (scheduled != null && !String.Equals(actual, expected, StringComparison.Ordinal))
				{
					mismatches.Add($"The profile parameter '{setting.Id}' of {target} resolves to '{expected}' but was scheduled with '{actual}'");
				}
			}
		}

		private void CompareDynamicInputs(ScriptExecutionDetails executionDetails, string target, string owningNodeId, Live.OrchestrationProfile scheduledProfile, JobReferenceResolver resolver, ICollection<string> mismatches)
		{
			var referencedInputs = executionDetails.DynamicInputs.Where(item => item.HasReference).ToList();
			if (referencedInputs.Count == 0 || scheduledProfile?.Values == null)
			{
				return;
			}

			// The live event was scheduled with the value as the input field takes it, so compare it the same way.
			var inputs = liveApi.Orchestration.Scripts.GetOrchestrationScriptInputInfo(executionDetails.ScriptName, executionDetails.GetDynamicInputValues())?.InputDefinition;
			if (inputs == null)
			{
				return;
			}

			var scheduledValues = scheduledProfile.GetInputValues();

			foreach (var input in referencedInputs)
			{
				if (!inputs.TryGetField(input.Path, out var field)
					|| !TryResolveReference(resolver, input.Reference, owningNodeId, out var value)
					|| !ResolvedValueConverter.TryConvert(value, field, out var expected))
				{
					continue;
				}

				// A value that resolves now but is missing from the live event is stale as well.
				if (!scheduledValues.TryGetValue(input.Path, out var scheduled))
				{
					mismatches.Add($"The '{input.Path}' input of {target} resolves to '{expected}' but was scheduled without a value");
				}
				else if (scheduled != expected)
				{
					mismatches.Add($"The '{input.Path}' input of {target} resolves to '{expected}' but was scheduled with '{scheduled}'");
				}
			}
		}

		private static bool TryResolveReference(JobReferenceResolver resolver, DataReference reference, string owningNodeId, out ResolvedValue value)
		{
			value = null;
			try
			{
				var resolved = resolver.ResolveValue(reference, owningNodeId);
				if (resolved == null || !resolved.IsResolved)
				{
					return false;
				}

				value = resolved;
				return true;
			}
			catch (CircularReferenceException)
			{
				return false;
			}
		}

		private static bool TryGetResolvedValue(JobReferenceResolution resolution, string nodeId, Setting setting, out ResolvedValue value)
		{
			if (!resolution.ResolvedReferences.TryGetValue(nodeId, setting.Reference, out value) || !value.IsResolved)
			{
				value = null;
				return false;
			}

			return true;
		}

		private static IReadOnlyCollection<JobResourceNode> GetResourceNodes(Job job)
		{
			return job.NodeGraph.Nodes.OfType<JobResourceNode>().ToList().AsReadOnly();
		}

		// An ended node (such as one swapped out of a running job) is no longer booked; an unsaved node has no end yet.
		private static IEnumerable<JobResourceNode> GetActiveResourceNodes(Job job, DateTimeOffset now)
		{
			return GetResourceNodes(job).Where(node => node.End == default || node.End > now);
		}

		private static void ValidateFlowRules(Job job, JobValidationResult result, ValidationContext context)
		{
			FlowRuleCollection GetFlowRules(FlowRuleObject owner) => context.FlowRulesByOwner.TryGetValue(owner, out var flowRules) ? flowRules : null;

			var forbidden = FlowRuleEvaluator.Evaluate(job.NodeGraph, GetFlowRules)
				.Where(x => x.Outcome == FlowRuleOutcome.Forbidden && x.FromNodeId != x.ToNodeId)
				.ToList();

			if (forbidden.Count == 0)
			{
				return;
			}

			var nodesById = job.NodeGraph.Nodes.Where(x => x.Id != null).GroupBy(x => x.Id).ToDictionary(x => x.Key, x => x.First());
			string DisplayName(string nodeId) => nodesById.TryGetValue(nodeId, out var node) ? GetNodeDisplayName(node) : $"node {nodeId}";

			result.SetError(new FlowRuleViolationJobValidationError(ComposeFlowRuleViolationMessage(forbidden, DisplayName)));
		}

		private static string ComposeFlowRuleViolationMessage(IReadOnlyCollection<FlowRuleConnectionEvaluation> forbidden, Func<string, string> displayName)
		{
			var connections = forbidden.Select(x =>
			{
				var connection = $"{displayName(x.FromNodeId)} → {displayName(x.ToNodeId)}";
				return x.Messages.Count > 0 ? $"{connection} ({String.Join(" ", x.Messages.Select(m => m.Trim()))})" : connection;
			});

			var message = $"Connections forbidden by the flow rules: {String.Join("; ", connections)}.";
			return message.Length <= MaxErrorMessageLength ? message : $"{forbidden.Count} connection(s) are forbidden by the flow rules.";
		}

		private static string ComposeQuarantineMessage(ReservationInstance reservation, JobValidationResult result)
		{
			var resourceNames = new List<string>();
			var quarantinedIds = reservation.QuarantinedResources.Select(item => item.QuarantinedResourceUsage.GUID).ToList();
			var nodeIdsByCoreNodeId = result.Job.NodeGraph.Nodes
				.Where(node => node.CoreReservationNodeId.HasValue)
				.GroupBy(node => node.CoreReservationNodeId.Value)
				.ToDictionary(group => group.Key, group => group.First().Id);
			foreach (var quarantined in reservation.QuarantinedResources)
			{
				var resourceName = String.Empty;
				foreach (var trigger in quarantined.QuarantineTriggers ?? [])
				{
					resourceName = trigger.UpdateTrigger?.NewResource?.Name ?? trigger.UpdateTrigger?.OldResource?.Name ?? resourceName;
				}

				var nodeId = String.Empty;
				if (quarantined.QuarantinedResourceUsage is ServiceResourceUsageDefinition usage)
				{
					nodeId = usage.ServiceDefinitionNodeID.ToString(CultureInfo.InvariantCulture);
					if (nodeIdsByCoreNodeId.TryGetValue(usage.ServiceDefinitionNodeID, out var jobNodeId))
					{
						result.AddQuarantinedNodeId(jobNodeId);
					}
				}

				if (quarantinedIds.Count(id => id == quarantined.QuarantinedResourceUsage.GUID) > 1 && !String.IsNullOrEmpty(nodeId))
				{
					resourceName += $" ({nodeId})";
				}

				resourceNames.Add(resourceName);
			}

			var message = $"Reservation contains quarantined resources: {String.Join(", ", resourceNames.Distinct())}. Consider swapping the overbooked resources.";
			return message.Length <= MaxErrorMessageLength ? message : $"Reservation contains {reservation.QuarantinedResources.Count} quarantined resources. Consider swapping the overbooked resources.";
		}

		private static string ComposeUnresolvedReferencesMessage(IReadOnlyCollection<(DataReference Reference, string Reason)> references)
		{
			var message = $"Unresolved references: {String.Join("; ", references.Select(x => $"{x.Reference} {x.Reason}"))}.";
			return message.Length <= MaxErrorMessageLength ? message : $"{references.Count} references cannot be resolved. Please verify the job configuration.";
		}

		private static string ComposeReservationMismatchMessage(IReadOnlyCollection<string> mismatches)
		{
			var message = $"Resolving the references resulted in different capabilities/capacities than the ones on the reservation. The selected resources may be invalid: {String.Join("; ", mismatches)}.";
			return message.Length <= MaxErrorMessageLength ? message : $"Resolving the references resulted in {mismatches.Count} capability/capacity value(s) that do not match the reservation. The selected resources may be invalid.";
		}

		private static string ComposeLiveEventMismatchMessage(IReadOnlyCollection<string> mismatches)
		{
			var message = $"Resolving the references resulted in different values than the ones used by the scheduled live events: {String.Join("; ", mismatches)}.";
			return message.Length <= MaxErrorMessageLength ? message : $"Resolving the references resulted in {mismatches.Count} value(s) that do not match the scheduled live events.";
		}

		private static bool TryMapEventType(OrchestrationEventType eventType, out LiveEnums.EventType liveEventType)
		{
			switch (eventType)
			{
				case OrchestrationEventType.PrerollStart: liveEventType = LiveEnums.EventType.PrerollStart; return true;
				case OrchestrationEventType.PrerollStop: liveEventType = LiveEnums.EventType.PrerollStop; return true;
				case OrchestrationEventType.PostrollStart: liveEventType = LiveEnums.EventType.PostrollStart; return true;
				case OrchestrationEventType.PostrollStop: liveEventType = LiveEnums.EventType.PostrollStop; return true;
				default: liveEventType = LiveEnums.EventType.Other; return false;
			}
		}

		private static string FormatScheduledProfileValue(Skyline.DataMiner.Net.Profiles.ParameterValue value)
		{
			if (value == null)
			{
				return String.Empty;
			}

			switch (value.Type)
			{
				case Skyline.DataMiner.Net.Profiles.ParameterValue.ValueType.Double: return FormatValue(value.DoubleValue);
				case Skyline.DataMiner.Net.Profiles.ParameterValue.ValueType.Range: return FormatValue(value.RangeEnd);
				default: return value.StringValue ?? String.Empty;
			}
		}

		private static string GetNodeDisplayName(JobNode node)
		{
			return String.IsNullOrWhiteSpace(node.Alias) ? $"node {node.Id}" : $"node '{node.Alias.Trim()}'";
		}

		private static string FormatValue(object value)
		{
			return Convert.ToString(value, CultureInfo.InvariantCulture);
		}

		private sealed class ValidationContext
		{
			public ValidationContext(
				DateTimeOffset now,
				IReadOnlyDictionary<Guid, Resource> resources,
				IReadOnlyDictionary<Guid, CoreResource> coreResources,
				IReadOnlyDictionary<DmsElementId, IDmsElement> elements,
				IReadOnlyDictionary<DmsElementId, Exception> failedElementReads,
				Func<Job, JobResourceNode, bool> checksElement,
				IReadOnlyDictionary<Job, ReservationInstance> reservationsByJob,
				IDictionary<Guid, LiveVirtualSignalGroup> virtualSignalGroups,
				bool liveIsInstalled,
				ReferenceDefinitionCache referenceDefinitions,
				IReadOnlyDictionary<FlowRuleObject, FlowRuleCollection> flowRulesByOwner)
			{
				Now = now;
				Resources = resources;
				CoreResources = coreResources;
				Elements = elements;
				FailedElementReads = failedElementReads;
				ChecksElement = checksElement;
				ReservationsByJob = reservationsByJob;
				VirtualSignalGroups = virtualSignalGroups;
				LiveIsInstalled = liveIsInstalled;
				ReferenceDefinitions = referenceDefinitions;
				FlowRulesByOwner = flowRulesByOwner;
			}

			public DateTimeOffset Now { get; }
			public IReadOnlyDictionary<Guid, Resource> Resources { get; }
			public IReadOnlyDictionary<Guid, CoreResource> CoreResources { get; }
			public IReadOnlyDictionary<DmsElementId, IDmsElement> Elements { get; }
			public IReadOnlyDictionary<DmsElementId, Exception> FailedElementReads { get; }
			public Func<Job, JobResourceNode, bool> ChecksElement { get; }
			public IReadOnlyDictionary<Job, ReservationInstance> ReservationsByJob { get; }
			public IDictionary<Guid, LiveVirtualSignalGroup> VirtualSignalGroups { get; }
			public bool LiveIsInstalled { get; }
			public ReferenceDefinitionCache ReferenceDefinitions { get; }
			public IReadOnlyDictionary<FlowRuleObject, FlowRuleCollection> FlowRulesByOwner { get; }
		}
	}
}