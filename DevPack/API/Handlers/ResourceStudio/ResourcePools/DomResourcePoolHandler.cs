namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Solutions.Categories.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Extensions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcResource_Studio;
	using Skyline.DataMiner.Utils.DOM.Extensions;

	using DomResourcePool = Storage.DOM.SlcResource_Studio.ResourcepoolInstance;

	internal class DomResourcePoolHandler : DomInstanceApiObjectValidator<DomResourcePool>
	{
		private readonly MediaOpsPlanApi planApi;

		private readonly HashSet<Guid> poolIdsWithCoreChanges = new HashSet<Guid>();

		private readonly OrchestrationSettingsReferences settingsReferences = new OrchestrationSettingsReferences();

		private readonly HashSet<ResourcePool> referencedApiResourcePoolsToUpdate = new HashSet<ResourcePool>();

		// Pools of the operation that may be targeted by the flow rules of other pools of the same operation.
		private readonly List<ResourcePool> flowRuleTargetsInOperation = new List<ResourcePool>();

		private FlowRulesValidationContext flowRulesValidationContext = FlowRulesValidationContext.Empty;

		private DomResourcePoolHandler(MediaOpsPlanApi planApi)
		{
			this.planApi = planApi ?? throw new ArgumentNullException(nameof(planApi));
		}

		internal static bool TryCreateOrUpdate(MediaOpsPlanApi planApi, ICollection<ResourcePool> apiResourcePools, out DomInstanceBulkOperationResult<DomResourcePool> result)
		{
			var handler = new DomResourcePoolHandler(planApi);
			handler.CreateOrUpdate(apiResourcePools);

			result = new DomInstanceBulkOperationResult<DomResourcePool>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryComplete(MediaOpsPlanApi planApi, ICollection<ResourcePool> apiResourcePools, out DomInstanceBulkOperationResult<DomResourcePool> result)
		{
			var handler = new DomResourcePoolHandler(planApi);
			handler.TransitionToCompleted(apiResourcePools);

			result = new DomInstanceBulkOperationResult<DomResourcePool>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryDeprecate(MediaOpsPlanApi planApi, ICollection<ResourcePool> apiResourcePools, out DomInstanceBulkOperationResult<DomResourcePool> result, ResourcePoolDeprecateOptions options = null)
		{
			var handler = new DomResourcePoolHandler(planApi);
			handler.TransitionToDeprecated(apiResourcePools, options ?? new ResourcePoolDeprecateOptions());

			result = new DomInstanceBulkOperationResult<DomResourcePool>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryDelete(MediaOpsPlanApi planApi, ICollection<ResourcePool> apiResourcePools, out DomInstanceBulkOperationResult<DomResourcePool> result, ResourcePoolDeleteOptions options = null)
		{
			var handler = new DomResourcePoolHandler(planApi);
			handler.Delete(apiResourcePools, options ?? new ResourcePoolDeleteOptions());

			result = new DomInstanceBulkOperationResult<DomResourcePool>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		private void CreateOrUpdate(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0)
			{
				return;
			}

			// Saving touches the orchestration settings of every pool, also through the default equality used to split
			// the pools, so they are read up front in a single batch.
			ResourcePool.LoadOrchestrationSettings(apiResourcePools);

			var toCreate = apiResourcePools.Where(x => x.IsNew).ToList();
			var toUpdate = apiResourcePools.Except(toCreate).ToList();

			ValidateIdsNotInUse(toCreate);
			ValidateStateForUpdateAction(toUpdate);

			ValidatePoolLinks(apiResourcePools);
			ValidateCapabilities(apiResourcePools);
			ValidateNames(apiResourcePools);
			ValidateFlowRules(apiResourcePools);

			// Create or update DOM resource pools
			var validResourcePools = apiResourcePools.Where(IsValid).ToList();
			var resourcePoolchangeResults = planApi.LockManager.LockAndExecute(validResourcePools, CreateOrUpdateCoreResourcePools);
			ReportError(resourcePoolchangeResults);

			// Update resource pool capabilities if needed
			var poolsToUpdateWithCapabilities = toUpdate.Where(x =>
			IsValid(x)
			&& x.State != ResourcePoolState.Draft
			&& resourcePoolchangeResults.ActionResults.Any(y => y.Instance.ID.Id == x.Id
					&& (y.AddedSections.Select(z => z.SectionDefinitionId).Contains(SlcResource_StudioIds.Sections.ResourcePoolCapabilities.Id.Id)
						|| y.RemovedSections.Select(z => z.SectionDefinitionId).Contains(SlcResource_StudioIds.Sections.ResourcePoolCapabilities.Id.Id)
						|| y.ChangedFields.Select(z => z.SectionDefinitionId).Contains(SlcResource_StudioIds.Sections.ResourcePoolCapabilities.Id.Id)))).ToList();

			var lockResult = planApi.LockManager.LockAndExecute(poolsToUpdateWithCapabilities, UpdateCoreResources);
			ReportError(lockResult);
		}

		private ICollection<DomChangeResults> CreateOrUpdateCoreResourcePools(ICollection<ResourcePool> resourcePools)
		{
			if (resourcePools == null)
			{
				throw new ArgumentNullException(nameof(resourcePools));
			}

			if (resourcePools.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided resource pools are valid", nameof(resourcePools));
			}

			var resourcePoolsToCreate = resourcePools.Where(x => x.IsNew).ToList();

			var storedPoolsById = ValidateStoredStateForUpdateAction(resourcePools.Except(resourcePoolsToCreate).ToList());
			var resourcePoolsToUpdate = resourcePools.Except(resourcePoolsToCreate).Where(IsValid).ToList();

			// The change handling merges into the stored pools, so the settings they reference are remembered first.
			foreach (var storedPool in storedPoolsById.Values)
			{
				settingsReferences.CaptureStored(storedPool.ID.Id, OrchestrationSettingsReferences.GetIds(storedPool));
			}

			var changeResults = GetPoolsWithChanges(resourcePoolsToUpdate, storedPoolsById);

			ValidateNoLongerReferencedOrchestrationSettings(resourcePoolsToUpdate, changeResults);

			var toUpdateNameValidation = resourcePoolsToUpdate.Where(x => changeResults.Any(y => y.Instance.ID.Id == x.Id && y.ChangedFields.Select(z => z.FieldDescriptorId).Contains(SlcResource_StudioIds.Sections.ResourcePoolInfo.Name.Id))).ToList();
			ValidateDomNames(resourcePoolsToCreate.Concat(toUpdateNameValidation).ToList());

			ValidateCategories(resourcePools.Where(IsValid).ToList());

			CreateOrUpdateOrchestrationSettings(resourcePools.Where(IsValid).ToList());
			CreateOrUpdateFlowRules(resourcePools.Where(IsValid).ToList());

			var toCreateDomInstances = resourcePoolsToCreate
				.Where(IsValid)
				.Select(x => x.GetInstanceWithChanges())
				.ToList();

			var toUpdateDomInstances = changeResults
				.Where(IsValid)
				.Select(x => new DomResourcePool(x.Instance))
				.ToList();

			CreateOrUpdateDomResourcePools(toCreateDomInstances.Concat(toUpdateDomInstances).ToList());

			RemoveUnreferencedOrchestrationSettings(toUpdateDomInstances);

			CreateCategoryItems(toCreateDomInstances.Where(IsValid).ToArray());
			UpdateCategoryItems(resourcePoolsToUpdate.Where(IsValid).ToArray());

			return changeResults;
		}

		private void CreateCategoryItems(ICollection<DomResourcePool> resourcePoolsToCreate)
		{
			var poolsToRegister = resourcePoolsToCreate.Select(x => new
			{
				ResourcePool = x,
				HasCategoryId = Guid.TryParse(x.ResourcePoolInfo.Category, out var categoryId),
				CategoryId = categoryId,
			})
			.Where(x => x.HasCategoryId)
			.ToList();

			if (poolsToRegister.Count == 0)
			{
				return;
			}

			CreateCategoryItems(poolsToRegister.Select(x => Tuple.Create(x.ResourcePool.ID, x.CategoryId)).ToArray());
		}

		private void CreateCategoryItems(ICollection<Tuple<DomInstanceId, Guid>> poolInstanceIdsWithCategory)
		{
			if (poolInstanceIdsWithCategory == null || poolInstanceIdsWithCategory.Count == 0)
			{
				return;
			}

			var filter = new ORFilterElement<Category>(poolInstanceIdsWithCategory.Select(x => CategoryExposers.ID.Equal(x.Item2)).ToArray());
			var categories = planApi.Categories.Categories.Read(filter).ToDictionary((Category cat) => cat.ID);

			List<CategoryItem> categoryItemsToCreate = new List<CategoryItem>();
			foreach (var poolToRegister in poolInstanceIdsWithCategory)
			{
				if (!categories.TryGetValue(poolToRegister.Item2, out Category category))
				{
					planApi.Logger.Information(this, $"Category with ID '{poolToRegister.Item2}' not found for resource pool with instance ID '{poolToRegister.Item1}'. Skipping category item creation for this resource pool.");
					continue;
				}

				categoryItemsToCreate.Add(new CategoryItem
				{
					Category = category,
					ModuleId = poolToRegister.Item1.ModuleId,
					InstanceId = poolToRegister.Item1.Id.ToString(),
				});
			}

			if (categoryItemsToCreate.Count > 0)
			{
				planApi.Categories.CategoryItems.CreateOrUpdate(categoryItemsToCreate);
			}
		}

		private void UpdateCategoryItems(ICollection<ResourcePool> resourcePools)
		{
			var resourcePoolDetails = resourcePools.Select(x => new
			{
				ID = x.OriginalInstance.ID,
				OldCategoryId = Guid.TryParse(x.OriginalInstance.ResourcePoolInfo.Category, out var oldCategoryId) ? oldCategoryId : (Guid?)null,
				NewCategoryId = Guid.TryParse(x.CategoryId, out var newCategoryId) ? newCategoryId : (Guid?)null,
			}).ToArray();

			var categoryItemsToCreate = resourcePoolDetails.Where(x => x.NewCategoryId.HasValue && !x.OldCategoryId.HasValue);
			var categoryItemsToDelete = resourcePoolDetails.Where(x => !x.NewCategoryId.HasValue && x.OldCategoryId.HasValue);
			var categoryItemsToUpdate = resourcePoolDetails.Where(x => x.NewCategoryId.HasValue && x.OldCategoryId.HasValue && x.NewCategoryId != x.OldCategoryId);

			CreateCategoryItems(categoryItemsToCreate.Select(x => Tuple.Create(x.ID, x.NewCategoryId.Value)).ToArray());
			UpdateCategoryItems(categoryItemsToUpdate.Select(x => Tuple.Create(x.ID, x.NewCategoryId.Value)).ToArray());
			DeleteCategoryItems(categoryItemsToDelete.Select(x => x.ID).ToArray());
		}

		private void UpdateCategoryItems(ICollection<Tuple<DomInstanceId, Guid>> poolInstanceIdsWithCategory)
		{
			if (poolInstanceIdsWithCategory == null || poolInstanceIdsWithCategory.Count == 0)
			{
				return;
			}

			var categoryItemFilter = new ORFilterElement<CategoryItem>(poolInstanceIdsWithCategory.Select(x => CategoryItemExposers.ModuleId.Equal(x.Item1.ModuleId).AND(CategoryItemExposers.InstanceId.Equal(x.Item1.Id.ToString()))).ToArray());
			var existingCategoryItems = planApi.Categories.CategoryItems.Read(categoryItemFilter).ToDictionary(x => Tuple.Create(x.ModuleId, Guid.Parse(x.InstanceId)), x => x);

			List<CategoryItem> categoryItemsToCreate = new List<CategoryItem>();
			List<CategoryItem> categoryItemsToUpdate = new List<CategoryItem>();
			List<CategoryItem> categoryItemsToDelete = new List<CategoryItem>();

			var distinctCategoryIds = poolInstanceIdsWithCategory.Select(x => x.Item2).Distinct();
			var categoriesToAssign = planApi.Categories.Categories.Read(new ORFilterElement<Category>(distinctCategoryIds.Select(id => CategoryExposers.ID.Equal(id)).ToArray())).ToDictionary(x => x.ID);

			foreach (var poolInstanceIdWithCategory in poolInstanceIdsWithCategory)
			{
				if (existingCategoryItems.TryGetValue(Tuple.Create(poolInstanceIdWithCategory.Item1.ModuleId, poolInstanceIdWithCategory.Item1.Id), out var existingCategoryItem))
				{
					if (categoriesToAssign.TryGetValue(poolInstanceIdWithCategory.Item2, out var categoryToAssign))
					{
						existingCategoryItem.Category = categoryToAssign;
						categoryItemsToUpdate.Add(existingCategoryItem);
					}
					else
					{
						// Something weird is going on, the category to assign doesn't exist.
						// To be safe, delete the existing category item so that the resource pool won't be left in an inconsistent state with a reference to a non-existing category.

						categoryItemsToDelete.Add(existingCategoryItem);
					}
				}
				else
				{
					if (categoriesToAssign.TryGetValue(poolInstanceIdWithCategory.Item2, out var categoryToAssign))
					{
						categoryItemsToCreate.Add(new CategoryItem
						{
							Category = categoryToAssign,
							ModuleId = poolInstanceIdWithCategory.Item1.ModuleId,
							InstanceId = poolInstanceIdWithCategory.Item1.Id.ToString(),
						});
					}
					else
					{
						// nothing to do
					}
				}
			}

			var itemsToCreateOrUpdate = categoryItemsToCreate.Concat(categoryItemsToUpdate);
			if (itemsToCreateOrUpdate.Any())
			{
				planApi.Categories.CategoryItems.CreateOrUpdate(itemsToCreateOrUpdate);
			}

			if (categoryItemsToDelete.Any())
			{
				planApi.Categories.CategoryItems.Delete(categoryItemsToDelete);
			}
		}

		private void DeleteCategoryItems(ICollection<DomInstanceId> poolInstanceIds)
		{
			if (poolInstanceIds == null || poolInstanceIds.Count == 0)
			{
				return;
			}

			var filter = new ORFilterElement<CategoryItem>(poolInstanceIds.Select(x => CategoryItemExposers.ModuleId.Equal(x.ModuleId).AND(CategoryItemExposers.InstanceId.Equal(x.Id.ToString()))).ToArray());
			var categoryItemsToDelete = planApi.Categories.CategoryItems.Read(filter);

			planApi.Categories.CategoryItems.Delete(categoryItemsToDelete);
		}

		private void CreateOrUpdateOrchestrationSettings(ICollection<ResourcePool> resourcePools)
		{
			if (resourcePools == null)
			{
				throw new ArgumentNullException(nameof(resourcePools));
			}

			if (resourcePools.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided resource pools are valid", nameof(resourcePools));
			}

			// Settings that are not configured are not stored; the pool is saved without a reference to them.
			var poolsWithSettings = resourcePools.Where(x => x.OrchestrationSettings.IsConfigured).ToList();
			var resourcePoolIdByOrchestrationSettingsId = poolsWithSettings.ToDictionary(x => x.OrchestrationSettings.Id, x => x.Id);

			DomResourceStudioOrchestrationSettingsHandler.TryCreateOrUpdate(planApi, poolsWithSettings.Select(x => x.OrchestrationSettings).ToList(), out var domResult);

			// Settings created here are removed again when their pool is not saved, so they are not left behind unused.
			foreach (var settings in poolsWithSettings.Select(x => x.OrchestrationSettings).Where(x => x.IsNew && domResult.SuccessfulIds.Contains(x.Id)))
			{
				settingsReferences.CaptureCreated(resourcePoolIdByOrchestrationSettingsId[settings.Id], settings.Id);
			}

			foreach (var id in domResult.UnsuccessfulIds)
			{
				if (!resourcePoolIdByOrchestrationSettingsId.TryGetValue(id, out var resourcePoolId))
				{
					planApi.Logger.Error(this, $"Failed to find resource pool ID for orchestration settings ID", [id]);
					continue;
				}

				ReportError(resourcePoolId);

				if (domResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(resourcePoolId, traceData);
				}
			}
		}

		// Runs after the pools are written, so settings are only removed once nothing references them anymore.
		private void RemoveUnreferencedOrchestrationSettings(ICollection<DomResourcePool> savedDomResourcePools)
		{
			var idsToRemove = savedDomResourcePools
				.Where(x => SuccessfulIds.Contains(x.ID.Id))
				.SelectMany(x => settingsReferences.GetNoLongerReferenced(x.ID.Id, OrchestrationSettingsReferences.GetIds(x)))
				.Concat(settingsReferences.GetCreatedForOwnersNotSaved(SuccessfulIds.Contains))
				.ToList();

			DomResourceStudioOrchestrationSettingsHandler.RemoveUnreferenced(planApi, idsToRemove);
		}

		// Checked on the merged pools before anything is written, because the removal that follows the save would
		// otherwise silently discard a change someone else saved to those settings after this caller read them.
		private void ValidateNoLongerReferencedOrchestrationSettings(ICollection<ResourcePool> apiResourcePools, ICollection<DomChangeResults> changeResults)
		{
			var poolsById = apiResourcePools.ToDictionary(x => x.Id);

			var changed = settingsReferences.GetNoLongerReferencedAndChangedSinceRead(
				changeResults.Where(IsValid).Select(x => (x.Id, OrchestrationSettingsReferences.GetIds(new DomResourcePool(x.Instance)))),
				(poolId, settingsId) => poolsById[poolId].GetReadOrchestrationSettings(settingsId),
				ids => planApi.DomHelpers.SlcResourceStudioHelper.GetConfigurations(ids));

			foreach (var (poolId, settingsId) in changed)
			{
				ReportError(poolId, OrchestrationSettingsReferences.CreateChangedSinceReadError(settingsId));
			}
		}

		private void CreateOrUpdateFlowRules(ICollection<ResourcePool> resourcePools)
		{
			if (resourcePools == null)
			{
				throw new ArgumentNullException(nameof(resourcePools));
			}

			// A rule set that does not exist yet on an unchanged pool is skipped: the pool is not written either, so its pointer would not be stored.
			var poolsToPersist = resourcePools
				.Where(x => x.IsNew || !x.FlowRules.IsNew || x.HasChanges)
				.ToList();

			if (poolsToPersist.Count == 0)
			{
				return;
			}

			// The flow rules were validated together with the pools; a pool of this operation that failed since then (for
			// example on its name or category, which are only checked under the lock) is dropped as a target.
			foreach (var target in flowRuleTargetsInOperation.Where(x => !IsValid(x)))
			{
				flowRulesValidationContext.Drop(FlowRuleObject.ResourcePool(target.Id));
			}

			DomFlowRulesHandler.TryPersist(planApi, poolsToPersist.Select(x => x.FlowRules).ToList(), flowRulesValidationContext, out var domResult);
			ReportFlowRulesErrors(poolsToPersist, domResult);
		}

		private void CreateOrUpdateDomResourcePools(ICollection<DomResourcePool> domResourcePools)
		{
			if (domResourcePools == null)
			{
				throw new ArgumentNullException(nameof(domResourcePools));
			}

			if (domResourcePools.Count == 0)
			{
				return;
			}

			var domPoolsById = domResourcePools.ToDictionary(x => x.ID.Id);

			if (poolIdsWithCoreChanges.Count != 0)
			{
				CoreResourcePoolHandler.TryCreateOrUpdate(planApi, domResourcePools.Where(x => poolIdsWithCoreChanges.Contains(x.ID.Id)).ToList(), out var coreResult);

				foreach (var id in coreResult.UnsuccessfulIds)
				{
					ReportError(id);

					if (coreResult.TraceDataPerItem.TryGetValue(id, out var traceData))
					{
						PassTraceData(id, traceData);
					}

					domPoolsById.Remove(id);
				}
			}

			planApi.DomHelpers.SlcResourceStudioHelper.DomHelper.DomInstances.TryCreateOrUpdateInBatches(domPoolsById.Values.Select(x => x.ToInstance()), out var domResult);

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

			ReportSuccess(domResult.SuccessfulItems.Select(x => new DomResourcePool(x)));
		}

		private void TransitionToCompleted(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0)
			{
				return;
			}

			ValidateStateForCompleteAction(apiResourcePools);

			var lockResult = planApi.LockManager.LockAndExecute(apiResourcePools.Where(IsValid).ToList(), TransitionToCompletedLocked);
			ReportError(lockResult);
		}

		private void TransitionToCompletedLocked(ICollection<ResourcePool> apiResourcePools)
		{
			// The pools were read before the lock was granted. The CORE resource pool is created and linked to the stored
			// pool, so a pool that was completed in the meantime does not get a second CORE resource pool, and the link is
			// saved on the stored pool instead of on a copy that would overwrite later changes.
			var storedPools = GetStoredResourcePools(
				apiResourcePools,
				[ResourcePoolState.Draft],
				[ResourcePoolState.Complete],
				"Not allowed to complete a resource pool that is not in Draft state.");

			// Create CORE resource pools
			var poolsToCreate = storedPools
				.Select(x => x.OriginalInstance)
				.ToList();
			if (poolsToCreate.Count == 0)
			{
				return;
			}

			CoreResourcePoolHandler.TryCreateOrUpdate(planApi, poolsToCreate, out var coreResult);
			foreach (var id in coreResult.UnsuccessfulIds)
			{
				ReportError(id);

				if (coreResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(id, traceData);
				}
			}

			// Save link with CORE resource pools
			var poolsToSave = poolsToCreate.Where(x => coreResult.SuccessfulIds.Contains(x.ID.Id)).ToList();
			planApi.DomHelpers.SlcResourceStudioHelper.DomHelper.DomInstances.TryCreateOrUpdateInBatches(poolsToSave.Select(x => x.ToInstance()), out var domResult);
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

			// Transition DOM resource pools to Complete state
			foreach (var domInstanceId in domResult.SuccessfulIds)
			{
				try
				{
					var transitionedInstance = planApi.DomHelpers.SlcResourceStudioHelper.DomHelper.DomInstances.DoStatusTransition(domInstanceId, SlcResource_StudioIds.Behaviors.Resourcepool_Behavior.Transitions.Draft_To_Complete);
					ReportSuccess(new DomResourcePool(transitionedInstance));
				}
				catch (Exception ex)
				{
					ReportError(domInstanceId.Id, new MediaOpsErrorData() { ErrorMessage = ex.ToString() });
				}
			}

			// Update CORE resources
			var toUpdateCoreResources = storedPools
				.Where(x => !TraceDataPerItem.Keys.Contains(x.Id))
				.ToList();
			UpdateCoreResources(toUpdateCoreResources);
		}

		private void TransitionToDeprecated(ICollection<ResourcePool> apiResourcePools, ResourcePoolDeprecateOptions options)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0)
			{
				return;
			}

			ValidateStateForDeprecateAction(apiResourcePools);
			ValidateResourceStudioUsage(apiResourcePools.Where(IsValid).ToArray());
			ValidateWorkflowUsage(apiResourcePools.Where(IsValid).ToArray());

			var lockResult = planApi.LockManager.LockAndExecute(apiResourcePools.Where(IsValid).ToList(), pools => TransitionToDeprecatedLocked(pools, options));
			ReportError(lockResult);
		}

		private void TransitionToDeprecatedLocked(ICollection<ResourcePool> apiResourcePools, ResourcePoolDeprecateOptions options)
		{
			// The pools were read before the lock was granted. The resources of the pool can be deprecated before the DOM
			// transition, so the stored state is validated first.
			var poolsToDeprecate = GetStoredResourcePools(
				apiResourcePools,
				[ResourcePoolState.Complete],
				[ResourcePoolState.Deprecated],
				"Not allowed to deprecate a resource pool that is not in Completed state.");
			if (poolsToDeprecate.Count == 0)
			{
				return;
			}

			if (options.AllowResourceDeprecation)
			{
				DeprecatePoolResources(poolsToDeprecate);
			}

			foreach (var pool in poolsToDeprecate)
			{
				try
				{
					var transitionedInstance = planApi.DomHelpers.SlcResourceStudioHelper.DomHelper.DomInstances.DoStatusTransition(pool.OriginalInstance.ID, SlcResource_StudioIds.Behaviors.Resourcepool_Behavior.Transitions.Complete_To_Deprecated);
					ReportSuccess(new DomResourcePool(transitionedInstance));
				}
				catch (Exception ex)
				{
					ReportError(pool.Id, new MediaOpsErrorData() { ErrorMessage = ex.ToString() });
				}
			}
		}

		private void Delete(ICollection<ResourcePool> apiResourcePools, ResourcePoolDeleteOptions options)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0)
			{
				return;
			}

			ValidateStateForDeleteAction(apiResourcePools);
			PassTraceData(ResourcePoolFlowRuleUsageValidator.Validate(planApi, apiResourcePools.Where(IsValid).ToArray()));

			var deleteCorePoolsLockResult = planApi.LockManager.LockAndExecute(apiResourcePools.Where(IsValid).ToList(), pools => DeleteLocked(pools, options)); // Returns pools that require updates after referenced pools have been removed.
			ReportError(deleteCorePoolsLockResult);

			planApi.ResourcePools.Update(deleteCorePoolsLockResult.ActionResults);
		}

		private ICollection<ResourcePool> DeleteLocked(ICollection<ResourcePool> apiResourcePools, ResourcePoolDeleteOptions options)
		{
			// The pools were read before the lock was granted. The stored pools are validated first and everything that is
			// removed along with a pool (parent links, resources, resource assignments, categories, the CORE resource
			// pool) is based on them, so a pool that was completed in the meantime is left untouched.
			var poolsToDelete = GetStoredResourcePools(
				apiResourcePools,
				[ResourcePoolState.Draft, ResourcePoolState.Deprecated],
				[],
				"Not allowed to delete a resource pool that is not in Draft or Deprecated state.",
				isDelete: true);
			if (poolsToDelete.Count == 0)
			{
				return [];
			}

			// The pool's resources are deleted and unassigned first: a pool whose resources could not be unassigned is
			// not deleted, so its parent links, categories and CORE resource pool are only removed for the other pools.
			HandleDeleteOptions(poolsToDelete, options);
			UnassignResourcesFromPool(poolsToDelete);

			poolsToDelete = poolsToDelete.Where(IsValid).ToList();
			if (poolsToDelete.Count == 0)
			{
				return [];
			}

			RemovePoolFromParentPoolLinks(poolsToDelete);
			DeleteCategoryItems(poolsToDelete.Select(x => x.OriginalInstance.ID).ToArray());

			return DeleteCoreResourcePools(poolsToDelete);
		}

		private ICollection<ResourcePool> DeleteCoreResourcePools(ICollection<ResourcePool> poolsToDelete)
		{
			DeleteOrchestrationSettings(poolsToDelete.Where(IsValid).ToList());

			var domPoolsById = poolsToDelete.ToDictionary(x => x.Id, x => x.OriginalInstance);

			CoreResourcePoolHandler.TryDelete(planApi, domPoolsById.Values, out var coreResult);

			foreach (var id in coreResult.UnsuccessfulIds)
			{
				ReportError(id);

				if (coreResult.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(id, traceData);
				}

				domPoolsById.Remove(id);
			}

			var instancesToDelete = domPoolsById.Values.Select(x => x.ToInstance()).ToArray();
			planApi.DomHelpers.SlcResourceStudioHelper.DomHelper.DomInstances.TryDeleteInBatches(instancesToDelete, out var domResult);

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

			ReportSuccess(instancesToDelete.Where(x => domResult.SuccessfulIds.Contains(x.ID)).Select(x => new DomResourcePool(x)).ToArray());

			// Only the rules of pools that are gone are deleted, so a pool that could not be deleted keeps its restrictions.
			var deletedPoolIds = new HashSet<Guid>(domResult.SuccessfulIds.Select(x => x.Id));
			DeleteFlowRules(poolsToDelete.Where(x => deletedPoolIds.Contains(x.Id)).ToList());

			// Return affected pools that require updates
			return referencedApiResourcePoolsToUpdate.Where(x => !domResult.SuccessfulIds.Select(y => y.Id).Contains(x.Id)).ToList();
		}

		private void DeleteOrchestrationSettings(ICollection<ResourcePool> resourcePools)
		{
			if (resourcePools == null)
			{
				throw new ArgumentNullException(nameof(resourcePools));
			}

			if (resourcePools.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided resource pools are valid", nameof(resourcePools));
			}

			ResourcePool.LoadOrchestrationSettings(resourcePools);

			DomResourceStudioOrchestrationSettingsHandler.TryDelete(planApi, resourcePools.Select(x => x.OrchestrationSettings).ToList(), out _);
		}

		private void DeleteFlowRules(ICollection<ResourcePool> resourcePools)
		{
			if (resourcePools == null)
			{
				throw new ArgumentNullException(nameof(resourcePools));
			}

			if (resourcePools.Count == 0)
			{
				return;
			}

			if (!DomFlowRulesHandler.TryDelete(planApi, resourcePools.Select(x => x.FlowRules).ToList(), out var domResult))
			{
				planApi.Logger.Error(this, $"Failed to delete the flow rules of resource pools", domResult.UnsuccessfulIds.Cast<object>().ToArray());
			}
		}

		private void DeprecatePoolResources(ICollection<ResourcePool> apiResourcePools)
		{
			var resourcesPerPoolCollection = planApi.Resources.GetResourcesPerPool(apiResourcePools, ResourceState.Complete);
			var poolsPerResourceCollection = planApi.ResourcePools.GetPoolsPerResource(resourcesPerPoolCollection.Values.SelectMany(x => x).Distinct(new DefaultApiObjectComparer()).Cast<Resource>());

			var resourcesToDeprecate = new List<Resource>();
			foreach (var resourcesPerPool in resourcesPerPoolCollection)
			{
				var poolResourcesToDeprecate = resourcesPerPoolCollection.Values
					.SelectMany(x => x)
					.Distinct(new DefaultApiObjectComparer())
					.Cast<Resource>()
					.Where(x => poolsPerResourceCollection.TryGetValue(x, out var pools) && pools.Count == 1 && pools.First().Id == resourcesPerPool.Key.Id)
					.ToList();

				resourcesToDeprecate.AddRange(poolResourcesToDeprecate);
			}

			try
			{
				planApi.Resources.Deprecate(resourcesToDeprecate);
			}
			catch (MediaOpsBulkException<Guid> ex)
			{
				foreach (var traceData in ex.Result.TraceDataPerItem)
				{
					foreach (var error in traceData.Value.ErrorData)
					{
						ReportError(traceData.Key, error);
					}
				}
			}
		}

		private void RemovePoolFromParentPoolLinks(ICollection<ResourcePool> apiResourcePools)
		{
			var parentLinksPerPoolCollection = planApi.ResourcePools.GetParentPoolLinks(apiResourcePools);

			foreach (var pool in apiResourcePools)
			{
				if (parentLinksPerPoolCollection.TryGetValue(pool, out var parentPools))
				{
					foreach (var parentPool in parentPools)
					{
						parentPool.RemoveLinkedResourcePool(pool);

						referencedApiResourcePoolsToUpdate.Add(parentPool);
					}
				}
			}
		}

		private void HandleDeleteOptions(ICollection<ResourcePool> apiResourcePools, ResourcePoolDeleteOptions options)
		{
			if (options.DeleteDraftResources)
			{
				DeletePoolResources(apiResourcePools, ResourceState.Draft);
			}

			if (options.DeleteDeprecatedResources)
			{
				DeletePoolResources(apiResourcePools, ResourceState.Deprecated);
			}
		}

		private void DeletePoolResources(ICollection<ResourcePool> apiResourcePools, ResourceState state)
		{
			var resourcesPerPoolCollection = planApi.Resources.GetResourcesPerPool(apiResourcePools, state);
			var poolsPerResourceCollection = planApi.ResourcePools.GetPoolsPerResource(resourcesPerPoolCollection.Values.SelectMany(x => x).Distinct(new DefaultApiObjectComparer()).Cast<Resource>());

			var resourcesToDelete = new List<Resource>();
			foreach (var resourcesPerPool in resourcesPerPoolCollection)
			{
				var poolResourcesToDelete = resourcesPerPoolCollection.Values
					.SelectMany(x => x)
					.Distinct(new DefaultApiObjectComparer())
					.Cast<Resource>()
					.Where(x => poolsPerResourceCollection.TryGetValue(x, out var pools) && pools.Count == 1 && pools.First().Id == resourcesPerPool.Key.Id)
					.ToList();

				resourcesToDelete.AddRange(poolResourcesToDelete);
			}

			planApi.Resources.Delete(resourcesToDelete.Select(x => x.Id).ToArray());
		}

		private void UnassignResourcesFromPool(ICollection<ResourcePool> apiResourcePools)
		{
			var resourcesPerPoolCollection = planApi.Resources.GetResourcesPerPool(apiResourcePools);

			foreach (var resourcesPerPool in resourcesPerPoolCollection)
			{
				foreach (var resource in resourcesPerPool.Value)
				{
					resource.UnassignFromPool(resourcesPerPool.Key.Id);
				}
			}

			var resourcesToUpdate = resourcesPerPoolCollection.Values.SelectMany(x => x).Distinct(new DefaultApiObjectComparer()).Cast<Resource>().ToList();

			// Only pools in Draft or Deprecated state are deleted: jobs and workflows cannot use a Draft pool, and a pool
			// can only be deprecated when no job or workflow uses it, so the pool usage of the resources is not validated.
			if (DomResourceHandler.TryCreateOrUpdate(planApi, resourcesToUpdate, out var result, allowDeprecatedUpdates: true, validatePoolAssignmentUsage: false))
			{
				return;
			}

			// A pool that is still assigned to a resource is not deleted, so the resource does not refer to a pool that
			// no longer exists. This includes a resource whose state changed after it was read: deleting the pool again
			// reads the resource again.
			var failedIds = new HashSet<Guid>(result.UnsuccessfulIds);
			foreach (var resourcesPerPool in resourcesPerPoolCollection)
			{
				var failedResourceIds = resourcesPerPool.Value.Select(x => x.Id).Where(failedIds.Contains).ToList();
				if (failedResourceIds.Count == 0)
				{
					continue;
				}

				ReportError(resourcesPerPool.Key.Id, new MediaOpsErrorData
				{
					ErrorMessage = $"Failed to unassign the resources {String.Join(", ", failedResourceIds)} from resource pool {resourcesPerPool.Key.Id}, so the resource pool was not deleted.",
				});
			}
		}

		private void UpdateCoreResources(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0)
			{
				return;
			}

			var resources = planApi.Resources.GetResourcesPerPool(apiResourcePools, ResourceState.Complete)
				.Values
				.SelectMany(x => x)
				.Distinct(new DefaultApiObjectComparer())
				.Cast<Resource>();

			CoreResourceHandler.TryCreateOrUpdate(planApi, resources.Select(x => x.OriginalInstance).ToList(), out var coreResult);

			foreach (var traceData in coreResult.TraceDataPerItem)
			{
				foreach (var error in traceData.Value.ErrorData)
				{
					ReportError(traceData.Key, error);
				}
			}
		}

		private void ValidateIdsNotInUse(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0)
			{
				return;
			}

			var poolsRequiringValidation = apiResourcePools.Where(x => x.IsNew && x.HasUserDefinedId).ToList();
			if (poolsRequiringValidation.Count == 0)
			{
				return;
			}

			var poolsWithDuplicateIds = poolsRequiringValidation
				.GroupBy(pool => pool.Id)
				.Where(g => g.Count() > 1)
				.SelectMany(x => x)
				.ToList();

			foreach (var pool in poolsWithDuplicateIds)
			{
				var error = new ResourcePoolDuplicateIdError
				{
					ErrorMessage = $"Resource pool '{pool.Name}' has a duplicate ID.",
					Id = pool.Id,
				};

				ReportError(pool.Id, error);

				poolsRequiringValidation.Remove(pool);
			}

			foreach (var foundInstance in planApi.DomHelpers.SlcResourceStudioHelper.GetResourceStudioInstances(poolsRequiringValidation.Select(x => x.Id)))
			{
				planApi.Logger.Information(this, $"ID is already in use by a Resource Studio instance.", [foundInstance.ID.Id]);

				var error = new ResourcePoolIdInUseError
				{
					ErrorMessage = "ID is already in use.",
					Id = foundInstance.ID.Id,
				};

				ReportError(foundInstance.ID.Id, error);
			}
		}

		// The state rules, the state-dependent validations and the decision which changes go to the CORE resource pool
		// and its resources ran against the pools as they were read, before the lock was granted. A pool whose stored
		// state changed since then is rejected. The stored pools are returned so they are not read twice.
		private Dictionary<Guid, DomResourcePool> ValidateStoredStateForUpdateAction(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools.Count == 0)
			{
				return new Dictionary<Guid, DomResourcePool>();
			}

			var storedPoolsById = planApi.DomHelpers.SlcResourceStudioHelper.GetResourcePools(apiResourcePools.Select(x => x.Id)).ToDictionary(x => x.ID.Id);
			foreach (var pool in apiResourcePools)
			{
				// A pool that no longer exists is reported by the change detection.
				if (!storedPoolsById.TryGetValue(pool.Id, out var storedPool) || storedPool.Status == pool.OriginalInstance.Status)
				{
					continue;
				}

				var storedState = EnumExtensions.MapEnum<SlcResource_StudioIds.Behaviors.Resourcepool_Behavior.StatusesEnum, ResourcePoolState>(storedPool.Status);
				ReportError(pool.Id, new ResourcePoolInvalidStateError
				{
					ErrorMessage = $"The state of the resource pool changed from {pool.State} to {storedState} after the resource pool was read. Read the resource pool again and retry the update.",
					Id = pool.Id,
				});
			}

			return storedPoolsById;
		}

		// Re-reads the pools while holding the lock. The pools in one of the expected states are returned; a pool that
		// already reached one of the target states is reported as successful and any other one as an error. A pool that
		// no longer exists is reported as successful when deleting it, and as an error otherwise.
		private List<ResourcePool> GetStoredResourcePools(
			ICollection<ResourcePool> apiResourcePools,
			ICollection<ResourcePoolState> expectedStates,
			ICollection<ResourcePoolState> targetStates,
			string invalidStateMessage,
			bool isDelete = false)
		{
			var storedPoolsById = planApi.ResourcePools.Read(apiResourcePools.Select(x => x.Id).ToArray()).ToDictionary(x => x.Id);

			var storedPools = new List<ResourcePool>();
			foreach (var pool in apiResourcePools)
			{
				if (!storedPoolsById.TryGetValue(pool.Id, out var storedPool))
				{
					if (isDelete)
					{
						ReportSuccess(pool.OriginalInstance);
					}
					else
					{
						ReportError(pool.Id, new ResourcePoolNotFoundError { ErrorMessage = $"Resource pool with ID '{pool.Id}' no longer exists.", Id = pool.Id });
					}
				}
				else if (expectedStates.Contains(storedPool.State))
				{
					storedPools.Add(storedPool);
				}
				else if (targetStates.Contains(storedPool.State))
				{
					ReportSuccess(storedPool.OriginalInstance);
				}
				else
				{
					ReportError(pool.Id, new ResourcePoolInvalidStateError
					{
						ErrorMessage = invalidStateMessage,
						Id = pool.Id,
					});
				}
			}

			return storedPools;
		}

		private void ValidateStateForUpdateAction(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0)
			{
				return;
			}

			foreach (var pool in apiResourcePools.Where(x => x.State == ResourcePoolState.Deprecated))
			{
				var error = new ResourcePoolInvalidStateError
				{
					ErrorMessage = "Not allowed to update a resource pool in Deprecated state.",
					Id = pool.Id,
				};
				ReportError(pool.Id, error);
			}
		}

		private void ValidateStateForCompleteAction(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0)
			{
				return;
			}

			foreach (var pool in apiResourcePools.Where(x => x.State != ResourcePoolState.Draft))
			{
				var error = new ResourcePoolInvalidStateError
				{
					ErrorMessage = "Not allowed to complete a resource pool that is not in Draft state.",
					Id = pool.Id,
				};
				ReportError(pool.Id, error);
			}
		}

		private void ValidateStateForDeprecateAction(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0)
			{
				return;
			}

			foreach (var pool in apiResourcePools.Where(x => x.State != ResourcePoolState.Complete))
			{
				var error = new ResourcePoolInvalidStateError
				{
					ErrorMessage = "Not allowed to deprecate a resource pool that is not in Completed state.",
					Id = pool.Id,
				};
				ReportError(pool.Id, error);
			}
		}

		private void ValidateStateForDeleteAction(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0)
			{
				return;
			}

			foreach (var pool in apiResourcePools.Where(x => !new[] { ResourcePoolState.Draft, ResourcePoolState.Deprecated }.Contains(x.State)))
			{
				var error = new ResourcePoolInvalidStateError
				{
					ErrorMessage = "Not allowed to delete a resource pool that is not in Draft or Deprecated state.",
					Id = pool.Id,
				};
				ReportError(pool.Id, error);
			}
		}

		private void ValidateNames(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0)
			{
				return;
			}

			var poolsRequiringValidation = apiResourcePools.ToList();

			foreach (var pool in poolsRequiringValidation.Where(x => !InputValidator.IsNonEmptyText(x.Name)).ToArray())
			{
				var error = new ResourcePoolInvalidNameError
				{
					ErrorMessage = "Name cannot be empty.",
					Id = pool.Id,
				};

				ReportError(pool.Id, error);

				poolsRequiringValidation.Remove(pool);
			}

			foreach (var pool in poolsRequiringValidation.Where(x => !InputValidator.HasValidTextLength(x.Name)).ToArray())
			{
				var error = new ResourcePoolInvalidNameError
				{
					ErrorMessage = $"Name exceeds maximum length of {InputValidator.DefaultMaxTextLength} characters.",
					Id = pool.Id,
					Name = pool.Name,
				};

				ReportError(pool.Id, error);

				poolsRequiringValidation.Remove(pool);
			}

			var poolsWithDuplicateNames = poolsRequiringValidation
				.GroupBy(pool => pool.Name)
				.Where(g => g.Count() > 1)
				.SelectMany(x => x)
				.ToList();

			foreach (var pool in poolsWithDuplicateNames)
			{
				var error = new ResourcePoolDuplicateNameError
				{
					ErrorMessage = $"Resource pool '{pool.Name}' has a duplicate name.",
					Id = pool.Id,
					Name = pool.Name,
				};

				ReportError(pool.Id, error);

				poolsRequiringValidation.Remove(pool);
			}
		}

		private void ValidateDomNames(ICollection<ResourcePool> apiResourcePools)
		{
			FilterElement<DomInstance> Filter(string name) =>
				DomInstanceExposers.DomDefinitionId.Equal(SlcResource_StudioIds.Definitions.Resourcepool.Id)
				.AND(DomInstanceExposers.FieldValues.DomInstanceField(SlcResource_StudioIds.Sections.ResourcePoolInfo.Name).Equal(name));

			var domPoolsbyName = planApi.DomHelpers.SlcResourceStudioHelper.GetResourcePools(apiResourcePools.Select(x => x.Name), Filter)
				.GroupBy(x => x.Name)
				.ToDictionary(x => x.Key, x => (IReadOnlyCollection<DomResourcePool>)x.ToList());

			foreach (var pool in apiResourcePools)
			{
				if (!domPoolsbyName.TryGetValue(pool.Name, out var domPools))
				{
					MarkAsPoolWithCoreChanges(pool);
					continue;
				}

				var existingPools = domPools.Where(x => x.ID.Id != pool.Id).ToList();
				if (existingPools.Count == 0)
				{
					MarkAsPoolWithCoreChanges(pool);
					continue;
				}

				planApi.Logger.Information(this, $"Name '{pool.Name}' is already in use by DOM resource pool(s) with ID(s)", [existingPools.Select(x => x.ID.Id).ToArray()]);

				var error = new ResourcePoolNameExistsError
				{
					ErrorMessage = "Name is already in use.",
					Id = pool.Id,
					Name = pool.Name,
				};

				ReportError(pool.Id, error);
			}
		}

		private void ValidatePoolLinks(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0)
			{
				return;
			}

			var linkedResourcePoolIds = apiResourcePools
				.SelectMany(x => x.LinkedResourcePools)
				.Select(x => x.LinkedResourcePoolId)
				.Distinct()
				.ToList();
			var domPoolsById = planApi.DomHelpers.SlcResourceStudioHelper.GetResourcePools(linkedResourcePoolIds).ToDictionary(x => x.ID.Id);

			foreach (var pool in apiResourcePools)
			{
				foreach (var link in pool.LinkedResourcePools)
				{
					if (link.LinkedResourcePoolId == Guid.Empty)
					{
						var error = new ResourcePoolEmptyPoolLinkError
						{
							ErrorMessage = "Linked resource pool ID cannot be empty.",
							Id = pool.Id,
						};

						ReportError(pool.Id, error);
					}
					else if (link.LinkedResourcePoolId == pool.Id)
					{
						var error = new ResourcePoolSelfReferencingPoolLinkError
						{
							ErrorMessage = "A resource pool cannot link to itself.",
							Id = pool.Id,
						};

						ReportError(pool.Id, error);
					}
					else if (!domPoolsById.TryGetValue(link.LinkedResourcePoolId, out var linkedPool))
					{
						var error = new ResourcePoolPoolLinkNotFoundError
						{
							ErrorMessage = $"Linked resource pool with ID '{link.LinkedResourcePoolId}' {(link.IsNew ? "does not exist" : "no longer exists")}.",
							Id = pool.Id,
							LinkedResourcePoolId = link.LinkedResourcePoolId,
						};

						ReportError(pool.Id, error);
					}
					else if (linkedPool.Status == SlcResource_StudioIds.Behaviors.Resourcepool_Behavior.StatusesEnum.Deprecated)
					{
						var error = new ResourcePoolInvalidPoolLinkStateError
						{
							ErrorMessage = $"Linked resource pool with ID '{link.LinkedResourcePoolId}' is deprecated.",
							Id = pool.Id,
							LinkedResourcePoolId = link.LinkedResourcePoolId,
						};

						ReportError(pool.Id, error);
					}
				}
			}
		}

		// Runs last in the validation step, so the context only contains pools that passed their own validation: a rule
		// that targets a pool of the same call is only accepted when that pool will be written. A pool that fails on its
		// flow rules is no valid target either, so the remaining pools are validated again until no new pool fails.
		private void ValidateFlowRules(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			var candidates = apiResourcePools.Where(IsValid).ToList();

			while (candidates.Count > 0)
			{
				var validationContext = new FlowRulesValidationContext();
				foreach (var pool in candidates)
				{
					validationContext.Add(FlowRuleObject.ResourcePool(pool.Id), pool.State == ResourcePoolState.Deprecated);
				}

				DomFlowRulesHandler.TryValidate(planApi, candidates.Select(x => x.FlowRules).ToList(), validationContext, out var result);
				ReportFlowRulesErrors(candidates, result);

				var remaining = candidates.Where(IsValid).ToList();
				if (remaining.Count == candidates.Count)
				{
					flowRulesValidationContext = validationContext;
					flowRuleTargetsInOperation.AddRange(candidates);
					return;
				}

				candidates = remaining;
			}
		}

		private void ReportFlowRulesErrors(ICollection<ResourcePool> resourcePools, DomInstanceBulkOperationResult<FlowrulesInstance> result)
		{
			if (!result.HasFailures)
			{
				return;
			}

			var resourcePoolIdByFlowRulesId = resourcePools
				.GroupBy(x => x.FlowRules.Id)
				.ToDictionary(x => x.Key, x => x.First().Id);

			foreach (var id in result.UnsuccessfulIds)
			{
				if (!resourcePoolIdByFlowRulesId.TryGetValue(id, out var resourcePoolId))
				{
					planApi.Logger.Error(this, $"Failed to find resource pool ID for flow rules ID", [id]);
					continue;
				}

				ReportError(resourcePoolId);

				if (result.TraceDataPerItem.TryGetValue(id, out var traceData))
				{
					PassTraceData(resourcePoolId, traceData);
				}
			}
		}
		private void ValidateCapabilities(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0)
			{
				return;
			}

			var capabilityIds = apiResourcePools
				.SelectMany(x => x.Capabilities)
				.Select(x => x.Id)
				.Distinct()
				.ToList();
			var capabilitiesById = planApi.Capabilities.Read(capabilityIds).ToDictionary(x => x.Id);

			foreach (var pool in apiResourcePools)
			{
				var duplicateSettings = pool.Capabilities
					.GroupBy(x => x.Id)
					.Where(g => g.Count() > 1)
					.ToDictionary(x => x.Key, x => x.Count());

				foreach (var kvp in duplicateSettings)
				{
					var error = new ResourcePoolInvalidCapabilitySettingsError
					{
						Id = pool.Id,
						CapabilityId = kvp.Key,
						ErrorMessage = $"Capability with ID '{kvp.Key}' is defined {kvp.Value} times. Duplicate capability settings are not allowed.",
					};

					ReportError(pool.Id, error);
				}

				if (duplicateSettings.Count > 0)
				{
					continue;
				}

				foreach (var capabilitySettings in pool.Capabilities)
				{
					if (capabilitySettings.Id == Guid.Empty)
					{
						var error = new ResourcePoolInvalidCapabilitySettingsError
						{
							ErrorMessage = "Capability ID cannot be empty.",
						};

						ReportError(pool.Id, error);
						continue;
					}

					if (!capabilitiesById.TryGetValue(capabilitySettings.Id, out var capability))
					{
						var error = new ResourcePoolInvalidCapabilitySettingsError
						{
							ErrorMessage = $"Capability with ID '{capabilitySettings.Id}' not found.",
							CapabilityId = capabilitySettings.Id,
						};

						ReportError(pool.Id, error);
						continue;
					}

					if (capabilitySettings.Discretes.Count == 0)
					{
						var error = new ResourcePoolInvalidCapabilitySettingsError
						{
							ErrorMessage = "At least one discrete value must be specified for the capability.",
							CapabilityId = capabilitySettings.Id,
						};

						ReportError(pool.Id, error);
						continue;
					}

					foreach (var discreteValue in capabilitySettings.Discretes)
					{
						if (!capability.Discretes.Contains(discreteValue))
						{
							var error = new ResourcePoolInvalidCapabilitySettingsError
							{
								ErrorMessage = $"Discrete value '{discreteValue}' is not valid for capability '{capability.Name}'.",
								CapabilityId = capabilitySettings.Id,
							};

							ReportError(pool.Id, error);
						}
					}
				}
			}
		}

		private void ValidateCategories(ICollection<ResourcePool> apiResourcePools)
		{
			if (apiResourcePools == null)
			{
				throw new ArgumentNullException(nameof(apiResourcePools));
			}

			if (apiResourcePools.Count == 0 || apiResourcePools.All(x => x.CategoryId == null))
			{
				return;
			}

			var resourcePoolScope = planApi.Categories.Scopes.Read(ScopeExposers.Name.Equal(CategoryScopes.ResourcePools)).FirstOrDefault();
			if (resourcePoolScope == null)
			{
				foreach (var pool in apiResourcePools.Where(x => !string.IsNullOrEmpty(x.CategoryId)))
				{
					var error = new ResourcePoolCategoryScopeNotFoundError
					{
						ErrorMessage = $"Category with scope '{CategoryScopes.ResourcePools}' not found.",
						Id = pool.Id,
					};

					ReportError(pool.Id, error);
				}

				return;
			}

			var categoryIds = Enumerable.ToHashSet(planApi.Categories.Categories.GetByScope(resourcePoolScope).Select(x => x.ID.ToString()));

			foreach (var pool in apiResourcePools)
			{
				if (pool.CategoryId == null)
				{
					continue;
				}

				if (!categoryIds.Contains(pool.CategoryId))
				{
					var error = new ResourcePoolCategoryNotFoundError
					{
						ErrorMessage = $"Category with ID '{pool.CategoryId}' not found in Scope '{CategoryScopes.ResourcePools}'.",
						CategoryId = pool.CategoryId,
						Id = pool.Id,
					};

					ReportError(pool.Id, error);
				}
			}
		}

		private void ValidateResourceStudioUsage(ICollection<ResourcePool> apiResourcePools)
		{
			PassTraceData(SlcResourceStudioResourcePoolUsageValidator.Validate(planApi, apiResourcePools));
		}

		private void ValidateWorkflowUsage(ICollection<ResourcePool> apiResourcePools)
		{
			PassTraceData(SlcWorkflowResourcePoolUsageValidator.Validate(planApi, apiResourcePools));
		}

		private ICollection<DomChangeResults> GetPoolsWithChanges(ICollection<ResourcePool> apiResourcePools, IReadOnlyDictionary<Guid, DomResourcePool> storedPoolsById)
		{
			return GetItemsWithChanges<ResourcePool, DomResourcePool>(
				apiResourcePools,
				p => p.OriginalInstance,
				p => p.GetInstanceWithChanges(),
				ids => ids.Where(storedPoolsById.ContainsKey).Select(id => storedPoolsById[id]),
				p => new ResourcePoolNotFoundError { ErrorMessage = $"Resource pool with ID '{p.Id}' no longer exists.", Id = p.Id },
				(p, msg) => new ResourcePoolValueAlreadyChangedError { ErrorMessage = msg, Id = p.Id })
				.ToList();
		}

		private void MarkAsPoolWithCoreChanges(ResourcePool resourcePool)
		{
			if (resourcePool == null)
			{
				throw new ArgumentNullException(nameof(resourcePool));
			}

			if (resourcePool.State != ResourcePoolState.Complete)
			{
				return;
			}

			poolIdsWithCoreChanges.Add(resourcePool.Id);
		}
	}
}
