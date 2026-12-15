namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcWorkflow;
	using Skyline.DataMiner.Utils.DOM.Extensions;

	using DomWorkflow = Storage.DOM.SlcWorkflow.WorkflowsInstance;

	internal class DomWorkflowHandler : DomInstanceApiObjectValidator<DomWorkflow>
	{
		private readonly MediaOpsPlanApi planApi;

		private readonly OrchestrationSettingsReferences settingsReferences = new OrchestrationSettingsReferences();

		private DomWorkflowHandler(MediaOpsPlanApi planApi)
		{
			this.planApi = planApi ?? throw new ArgumentNullException(nameof(planApi));
		}

		internal static bool TryCreateOrUpdate(MediaOpsPlanApi planApi, ICollection<Workflow> apiWorkflows, out DomInstanceBulkOperationResult<DomWorkflow> result)
		{
			var handler = new DomWorkflowHandler(planApi);
			handler.CreateOrUpdate(apiWorkflows);

			result = new DomInstanceBulkOperationResult<DomWorkflow>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryComplete(MediaOpsPlanApi planApi, ICollection<Workflow> apiWorkflows, out DomInstanceBulkOperationResult<DomWorkflow> result)
		{
			var handler = new DomWorkflowHandler(planApi);
			handler.TransitionToCompleted(apiWorkflows);

			result = new DomInstanceBulkOperationResult<DomWorkflow>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryDelete(MediaOpsPlanApi planApi, ICollection<Workflow> apiWorkflows, out DomInstanceBulkOperationResult<DomWorkflow> result)
		{
			var handler = new DomWorkflowHandler(planApi);
			handler.Delete(apiWorkflows);

			result = new DomInstanceBulkOperationResult<DomWorkflow>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		private void CreateOrUpdate(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			// Saving touches the orchestration settings of every workflow and node, so they are read up front in a single batch.
			Workflow.LoadOrchestrationSettings(apiWorkflows);

			var toCreate = apiWorkflows.Where(x => x.IsNew).ToList();

			ValidateIdsNotInUse(toCreate);

			ValidateNames(apiWorkflows);
			ValidatePreRoll(apiWorkflows);
			ValidatePostRoll(apiWorkflows);
			ValidateNodeGraph(apiWorkflows);

			var lockResult = planApi.LockManager.LockAndExecute(apiWorkflows.Where(IsValid).ToList(), CreateOrUpdateLocked);
			ReportError(lockResult);
		}

		private void CreateOrUpdateLocked(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			if (apiWorkflows.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided workflows are valid", nameof(apiWorkflows));
			}

			var toCreate = apiWorkflows.Where(x => x.IsNew).ToList();
			var toUpdate = apiWorkflows.Except(toCreate).ToList();

			var changeResults = GetWorkflowsWithChanges(toUpdate);

			ValidateNoLongerReferencedOrchestrationSettings(toUpdate, changeResults);

			var toUpdateNameValidation = toUpdate.Where(x => changeResults.Any(y => y.Instance.ID.Id == x.Id && y.ChangedFields.Select(z => z.FieldDescriptorId).Contains(SlcWorkflowIds.Sections.WorkflowInfo.WorkflowName.Id)));
			ValidateDomNames(toCreate.Concat(toUpdateNameValidation).ToList());

			CreateOrUpdateOrchestrationSettings(apiWorkflows.Where(IsValid).ToList());
			CreateOrUpdatePropertySettingCollections(apiWorkflows.Where(IsValid).ToList());

			var toCreateDomInstances = toCreate
				.Where(IsValid)
				.Select(x => x.GetInstanceWithChanges())
				.ToList();

			var toUpdateDomInstances = changeResults
				.Where(IsValid)
				.Select(x => new DomWorkflow(x.Instance))
				.ToList();

			CreateOrUpdateDomWorkflows(toCreateDomInstances.Concat(toUpdateDomInstances).ToList());

			RemoveUnreferencedOrchestrationSettings(toUpdateDomInstances);
		}

		// Runs after the workflows are written, so settings are only removed once nothing references them anymore.
		private void RemoveUnreferencedOrchestrationSettings(ICollection<DomWorkflow> savedDomWorkflows)
		{
			var idsToRemove = savedDomWorkflows
				.Where(x => SuccessfulIds.Contains(x.ID.Id))
				.SelectMany(x => settingsReferences.GetNoLongerReferenced(x.ID.Id, OrchestrationSettingsReferences.GetIds(x)))
				.Concat(settingsReferences.GetCreatedForOwnersNotSaved(SuccessfulIds.Contains))
				.ToList();

			DomWorkflowOrchestrationSettingsHandler.RemoveUnreferenced(planApi, idsToRemove);
		}

		// Checked on the merged workflows before anything is written, because the removal that follows the save would
		// otherwise silently discard a change someone else saved to those settings after this caller read them.
		private void ValidateNoLongerReferencedOrchestrationSettings(ICollection<Workflow> apiWorkflows, ICollection<DomChangeResults> changeResults)
		{
			var workflowsById = apiWorkflows.ToDictionary(x => x.Id);

			var changed = settingsReferences.GetNoLongerReferencedAndChangedSinceRead(
				changeResults.Where(IsValid).Select(x => (x.Id, OrchestrationSettingsReferences.GetIds(new DomWorkflow(x.Instance)))),
				(workflowId, settingsId) => workflowsById[workflowId].GetReadOrchestrationSettings(settingsId),
				ids => planApi.DomHelpers.SlcWorkflowHelper.GetConfigurations(ids));

			foreach (var (workflowId, settingsId) in changed)
			{
				ReportError(workflowId, OrchestrationSettingsReferences.CreateChangedSinceReadError(settingsId));
			}
		}

		private void CreateOrUpdateDomWorkflows(ICollection<DomWorkflow> domWorkflows)
		{
			if (domWorkflows == null)
			{
				throw new ArgumentNullException(nameof(domWorkflows));
			}

			if (domWorkflows.Count == 0)
			{
				return;
			}

			planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.TryCreateOrUpdateInBatches(domWorkflows.Select(x => x.ToInstance()), out var domResult);

			foreach (var id in domResult.UnsuccessfulIds)
			{
				ReportError(id.Id);

				if (domResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					var mediaOpsTraceData = new MediaOpsTraceData();
					mediaOpsTraceData.Add(new MediaOpsErrorData() { ErrorMessage = traceData.ToString() });

					PassTraceData(id.Id, mediaOpsTraceData);
				}
			}

			ReportSuccess(domResult.SuccessfulItems.Select(x => new DomWorkflow(x)));
		}

		private void CreateOrUpdateOrchestrationSettings(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			if (apiWorkflows.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided workflows are valid", nameof(apiWorkflows));
			}

			var workflowIdByOrchestrationSettingsId = new Dictionary<Guid, Guid>();
			var orchestrationSettings = new List<OrchestrationSettings>();

			// Settings that are not configured are not stored; the workflow or node is saved without a reference to them.
			foreach (var workflow in apiWorkflows)
			{
				var workflowSettings = new[] { workflow.OrchestrationSettings }
					.Concat(workflow.NodeGraph.Nodes.Select(node => node.OrchestrationSettings))
					.Where(x => x.IsConfigured);

				foreach (var settings in workflowSettings)
				{
					workflowIdByOrchestrationSettingsId[settings.Id] = workflow.Id;
					orchestrationSettings.Add(settings);
				}
			}

			DomWorkflowOrchestrationSettingsHandler.TryCreateOrUpdate(planApi, orchestrationSettings, out var domResult);

			// Settings created here are removed again when their workflow is not saved, so they are not left behind unused.
			foreach (var settings in orchestrationSettings.Where(x => x.IsNew && domResult.SuccessfulIds.Contains(x.Id)))
			{
				settingsReferences.CaptureCreated(workflowIdByOrchestrationSettingsId[settings.Id], settings.Id);
			}

			foreach (var id in domResult.UnsuccessfulIds)
			{
				if (!workflowIdByOrchestrationSettingsId.TryGetValue(id, out var jobId))
				{
					planApi.Logger.Error(this, $"Failed to find workflow ID for orchestration settings ID", [id]);
					continue;
				}

				ReportError(jobId);

				if (domResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(jobId, traceData);
				}
			}
		}

		private void TransitionToCompleted(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			ValidateStateForCompleteAction(apiWorkflows);

			var toTransition = apiWorkflows.Where(IsValid).ToList();
			foreach (var workflow in toTransition)
			{
				try
				{
					var transitionedInstance = planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.DoStatusTransition(workflow.OriginalInstance.ID, SlcWorkflowIds.Behaviors.Workflow_Behavior.Transitions.Draft_To_Complete);
					ReportSuccess(new DomWorkflow(transitionedInstance));
				}
				catch (Exception ex)
				{
					ReportError(workflow.Id, new MediaOpsErrorData() { ErrorMessage = ex.ToString() });
				}
			}
		}

		private void Delete(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			ValidateStateForDeleteAction(apiWorkflows);

			var lockResult = planApi.LockManager.LockAndExecute(apiWorkflows.Where(IsValid).ToList(), DeleteLocked);
			ReportError(lockResult);
		}

		private void DeleteLocked(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			if (apiWorkflows.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided workflows are valid", nameof(apiWorkflows));
			}

			DeleteOrchestrationSettings(apiWorkflows);

			DeletePropertySettingCollections(apiWorkflows);

			var domWorkflowsById = apiWorkflows.ToDictionary(x => x.Id, x => x.OriginalInstance);

			var instancesToDelete = domWorkflowsById.Values.Select(x => x.ToInstance()).ToArray();
			planApi.DomHelpers.SlcWorkflowHelper.DomHelper.DomInstances.TryDeleteInBatches(instancesToDelete, out var domResult);

			foreach (var id in domResult.UnsuccessfulIds)
			{
				ReportError(id.Id);

				if (domResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					var mediaOpsTraceData = new MediaOpsTraceData();
					mediaOpsTraceData.Add(new MediaOpsErrorData() { ErrorMessage = traceData.ToString() });

					PassTraceData(id.Id, mediaOpsTraceData);
				}
			}

			ReportSuccess(instancesToDelete.Where(x => domResult.SuccessfulIds.Contains(x.ID)).Select(x => new DomWorkflow(x)).ToArray());
		}

		private void DeleteOrchestrationSettings(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			if (apiWorkflows.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided workflows are valid", nameof(apiWorkflows));
			}

			// The orchestration settings of the nodes are stored as separate DOM instances and must be removed as well.
			Workflow.LoadOrchestrationSettings(apiWorkflows);

			var orchestrationSettings = apiWorkflows
				.SelectMany(x => new[] { x.OrchestrationSettings }.Concat(x.NodeGraph.Nodes.Select(node => node.OrchestrationSettings)))
				.Where(x => x != null)
				.ToList();

			DomWorkflowOrchestrationSettingsHandler.TryDelete(planApi, orchestrationSettings, out _);
		}

		private void CreateOrUpdatePropertySettingCollections(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			if (apiWorkflows.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided workflows are valid", nameof(apiWorkflows));
			}

			// Make sure every workflow has a property values context so that newly created scopes
			// (owner and nodes) pick up the correct LinkedObjectId when the user added properties
			// prior to saving.
			foreach (var workflow in apiWorkflows)
			{
				workflow.EnsureContext();
			}

			var ownerScopes = new List<KeyValuePair<Guid, PropertySettingsScope>>();
			foreach (var workflow in apiWorkflows)
			{
				ownerScopes.Add(new KeyValuePair<Guid, PropertySettingsScope>(workflow.Id, workflow.PropertySettingsScope));

				foreach (var node in workflow.NodeGraph.Nodes)
				{
					ownerScopes.Add(new KeyValuePair<Guid, PropertySettingsScope>(workflow.Id, node.PropertySettingsScope));
				}
			}

			var (toCreateOrUpdate, toDelete, workflowIdByCollectionId) = ownerScopes.BuildPersistenceActions();

			if (toCreateOrUpdate.Count > 0)
			{
				DomPropertySettingCollectionHandler.TryCreateOrUpdate(planApi, toCreateOrUpdate, out var result);
				ReportPropertySettingCollectionFailures(result, workflowIdByCollectionId);
			}

			if (toDelete.Count > 0)
			{
				DomPropertySettingCollectionHandler.TryDelete(planApi, toDelete, out var result);
				ReportPropertySettingCollectionFailures(result, workflowIdByCollectionId);
			}
		}

		private void DeletePropertySettingCollections(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			if (apiWorkflows.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided workflows are valid", nameof(apiWorkflows));
			}

			var workflowIdByCollectionId = new Dictionary<Guid, Guid>();
			var toDelete = new List<PropertySettingCollection>();
			var workflowsRequiringQuery = new Dictionary<string, Guid>();

			foreach (var workflow in apiWorkflows)
			{
				var cached = workflow.PropertySettingsContext?.TryGetCachedOriginalCollections();
				if (cached != null)
				{
					foreach (var collection in cached)
					{
						workflowIdByCollectionId[collection.Id] = workflow.Id;
						toDelete.Add(collection);
					}
				}
				else
				{
					workflowsRequiringQuery[workflow.Id.ToString()] = workflow.Id;
				}
			}

			if (workflowsRequiringQuery.Count > 0)
			{
				var linkedObjectIdFilter = new ORFilterElement<PropertySettingCollection>(
					workflowsRequiringQuery.Keys.Select(id => PropertySettingCollectionExposers.LinkedObjectId.Equal(id)).ToArray());

				var filter = new ANDFilterElement<PropertySettingCollection>(
					linkedObjectIdFilter,
					PropertySettingCollectionExposers.Scope.Equal(PropertySettingsContext.MediaOpsScope));

				foreach (var collection in planApi.PropertySettingCollections.Read(filter))
				{
					if (collection.LinkedObjectId != null && workflowsRequiringQuery.TryGetValue(collection.LinkedObjectId, out var workflowId))
					{
						workflowIdByCollectionId[collection.Id] = workflowId;
						toDelete.Add(collection);
					}
				}
			}

			if (toDelete.Count == 0)
			{
				return;
			}

			DomPropertySettingCollectionHandler.TryDelete(planApi, toDelete, out var domResult);
			ReportPropertySettingCollectionFailures(domResult, workflowIdByCollectionId);
		}

		private void ReportPropertySettingCollectionFailures(
			DomInstanceBulkOperationResult<Storage.DOM.SlcProperties.PropertyValuesInstance> result,
			Dictionary<Guid, Guid> workflowIdByCollectionId)
		{
			if (result == null || !result.HasFailures)
			{
				return;
			}

			foreach (var id in result.UnsuccessfulIds)
			{
				if (!workflowIdByCollectionId.TryGetValue(id, out var workflowId))
				{
					planApi.Logger.Error(this, $"Failed to find workflow ID for property value collection ID", [id]);
					continue;
				}

				ReportError(workflowId);

				if (result.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(workflowId, traceData);
				}
			}
		}

		private void ValidateIdsNotInUse(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			var workflowsRequiringValidation = apiWorkflows.Where(x => x.IsNew && x.HasUserDefinedId).ToList();
			if (workflowsRequiringValidation.Count == 0)
			{
				return;
			}

			var workflowsWithDuplicateIds = workflowsRequiringValidation
				.GroupBy(pool => pool.Id)
				.Where(g => g.Count() > 1)
				.SelectMany(x => x)
				.ToList();

			foreach (var workflow in workflowsWithDuplicateIds)
			{
				var error = new WorkflowDuplicateIdError
				{
					ErrorMessage = $"Workflow '{workflow.Name}' has a duplicate ID.",
					Id = workflow.Id,
				};

				ReportError(workflow.Id, error);

				workflowsRequiringValidation.Remove(workflow);
			}

			foreach (var foundInstance in planApi.DomHelpers.SlcWorkflowHelper.GetWorkflowInstances(workflowsRequiringValidation.Select(x => x.Id)))
			{
				planApi.Logger.Information(this, $"ID is already in use by a Workflow instance.", [foundInstance.ID.Id]);

				var error = new WorkflowIdInUseError
				{
					ErrorMessage = "ID is already in use.",
					Id = foundInstance.ID.Id,
				};

				ReportError(foundInstance.ID.Id, error);
			}
		}

		private void ValidateStateForCompleteAction(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			foreach (var workflow in apiWorkflows.Where(x => x.State != WorkflowState.Draft))
			{
				var error = new WorkflowInvalidStateError
				{
					ErrorMessage = "Not allowed to complete a workflow that is not in Draft state.",
					Id = workflow.Id,
				};

				ReportError(workflow.Id, error);
			}
		}

		private void ValidateStateForDeleteAction(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			var isNew = apiWorkflows.Where(x => x.IsNew).ToList();
			foreach (var workflow in isNew)
			{
				var error = new WorkflowInvalidStateError
				{
					ErrorMessage = "Not allowed to delete a workflow that has not been created yet.",
					Id = workflow.Id,
				};

				ReportError(workflow.Id, error);
			}
		}

		private void ValidateNames(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			var requiringValidation = apiWorkflows.ToList();

			foreach (var workflow in requiringValidation.Where(x => !InputValidator.IsNonEmptyText(x.Name)).ToArray())
			{
				var error = new WorkflowInvalidNameError
				{
					ErrorMessage = "Name cannot be empty.",
					Id = workflow.Id,
				};

				ReportError(workflow.Id, error);

				requiringValidation.Remove(workflow);
			}

			foreach (var workflow in requiringValidation.Where(x => !InputValidator.HasValidTextLength(x.Name)).ToArray())
			{
				var error = new WorkflowInvalidNameError
				{
					ErrorMessage = $"Name exceeds maximum length of {InputValidator.DefaultMaxTextLength} characters.",
					Id = workflow.Id,
					Name = workflow.Name,
				};

				ReportError(workflow.Id, error);

				requiringValidation.Remove(workflow);
			}

			var withDuplicateNames = requiringValidation
				.GroupBy(x => x.Name)
				.Where(g => g.Count() > 1)
				.SelectMany(g => g)
				.ToList();

			foreach (var workflow in withDuplicateNames)
			{
				var error = new WorkflowDuplicateNameError
				{
					ErrorMessage = $"Workflow '{workflow.Name}' has a duplicate name.",
					Id = workflow.Id,
					Name = workflow.Name,
				};

				ReportError(workflow.Id, error);
			}
		}

		private void ValidateDomNames(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			FilterElement<DomInstance> Filter(string name) =>
				DomInstanceExposers.DomDefinitionId.Equal(SlcWorkflowIds.Definitions.Workflows.Id)
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcWorkflowIds.Sections.WorkflowInfo.WorkflowName).Equal(name));

			var domWorkflowsbyName = planApi.DomHelpers.SlcWorkflowHelper.GetWorkflows(apiWorkflows.Select(x => x.Name), Filter)
				.GroupBy(x => x.Name)
				.ToDictionary(x => x.Key, x => (IReadOnlyCollection<DomWorkflow>)x.ToList());

			foreach (var workflow in apiWorkflows)
			{
				if (!domWorkflowsbyName.TryGetValue(workflow.Name, out var domResources))
				{
					continue;
				}

				var existing = domResources.Where(x => x.ID.Id != workflow.Id).ToList();
				if (existing.Count == 0)
				{
					continue;
				}

				planApi.Logger.Information(this, $"Name '{workflow.Name}' is already in use by DOM workflow(s) with ID(s)", [existing.Select(x => x.ID.Id).ToArray()]);

				var error = new WorkflowNameExistsError
				{
					ErrorMessage = "Name is already in use.",
					Id = workflow.Id,
					Name = workflow.Name,
				};

				ReportError(workflow.Id, error);
			}
		}

		private void ValidatePreRoll(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			var toValidate = apiWorkflows.ToList();

			foreach (var workflow in toValidate.Where(x => x.PreRoll < TimeSpan.Zero).ToArray())
			{
				var error = new WorkflowInvalidPreRollError
				{
					ErrorMessage = "Pre-roll cannot be negative.",
					Id = workflow.Id,
					PreRoll = workflow.PreRoll,
				};

				ReportError(workflow.Id, error);
				toValidate.Remove(workflow);
			}

			foreach (var workflow in toValidate.Where(x => x.PreRoll.Ticks % TimeSpan.TicksPerSecond != 0).ToArray())
			{
				var error = new WorkflowInvalidPreRollError
				{
					ErrorMessage = "Pre-roll must be a multiple of seconds.",
					Id = workflow.Id,
					PreRoll = workflow.PreRoll,
				};

				ReportError(workflow.Id, error);
				toValidate.Remove(workflow);
			}
		}

		private void ValidatePostRoll(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			var toValidate = apiWorkflows.ToList();

			foreach (var workflow in toValidate.Where(x => x.PostRoll < TimeSpan.Zero).ToArray())
			{
				var error = new WorkflowInvalidPostRollError
				{
					ErrorMessage = "Post-roll cannot be negative.",
					Id = workflow.Id,
					PostRoll = workflow.PostRoll,
				};

				ReportError(workflow.Id, error);
				toValidate.Remove(workflow);
			}

			foreach (var workflow in toValidate.Where(x => x.PostRoll.Ticks % TimeSpan.TicksPerSecond != 0).ToArray())
			{
				var error = new WorkflowInvalidPostRollError
				{
					ErrorMessage = "Post-roll must be a multiple of seconds.",
					Id = workflow.Id,
					PostRoll = workflow.PostRoll,
				};

				ReportError(workflow.Id, error);
				toValidate.Remove(workflow);
			}
		}

		private void ValidateNodeGraph(ICollection<Workflow> apiWorkflows)
		{
			if (apiWorkflows == null)
			{
				throw new ArgumentNullException(nameof(apiWorkflows));
			}

			if (apiWorkflows.Count == 0)
			{
				return;
			}

			var resourceIds = new HashSet<Guid>();
			var resourcePoolIds = new HashSet<Guid>();

			foreach (var workflow in apiWorkflows)
			{
				foreach (var node in workflow.NodeGraph.Nodes)
				{
					switch (node)
					{
						case IResourceNode r:
							if (r.ResourceId != Guid.Empty) resourceIds.Add(r.ResourceId);
							if (r.ResourcePoolId != Guid.Empty) resourcePoolIds.Add(r.ResourcePoolId);
							break;
						case IResourcePoolNode p:
							if (p.ResourcePoolId != Guid.Empty) resourcePoolIds.Add(p.ResourcePoolId);
							break;
					}
				}
			}

			var resourcesById = planApi.Resources.Read(resourceIds).ToDictionary(x => x.Id);
			var resourcePoolsById = planApi.ResourcePools.Read(resourcePoolIds).ToDictionary(x => x.Id);

			foreach (var workflow in apiWorkflows)
			{
				PassTraceData(WorkflowNodeGraphValidator.Validate(workflow.Id, workflow.NodeGraph, resourcesById, resourcePoolsById, FlowRuleEvaluator.GetStoredConnections(workflow.OriginalInstance?.Nodes, workflow.OriginalInstance?.Connections)));
			}
		}

		private ICollection<DomChangeResults> GetWorkflowsWithChanges(ICollection<Workflow> apiWorkflows)
		{
			return GetItemsWithChanges<Workflow, DomWorkflow>(
				apiWorkflows,
				w => w.OriginalInstance,
				w => w.GetInstanceWithChanges(),
				ReadStoredWorkflows,
				w => new WorkflowNotFoundError { ErrorMessage = $"Workflow with ID '{w.Id}' no longer exists.", Id = w.Id },
				(w, msg) => new WorkflowValueAlreadyChangedError { ErrorMessage = msg, Id = w.Id })
				.ToList();
		}

		// The change handling merges into the stored instances, so the settings they reference are remembered first.
		private List<DomWorkflow> ReadStoredWorkflows(IEnumerable<Guid> ids)
		{
			var stored = planApi.DomHelpers.SlcWorkflowHelper.GetWorkflows(ids).ToList();
			foreach (var instance in stored)
			{
				settingsReferences.CaptureStored(instance.ID.Id, OrchestrationSettingsReferences.GetIds(instance));
			}

			return stored;
		}
	}
}
