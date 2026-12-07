namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM;
	using Skyline.DataMiner.Utils.DOM.Extensions;

	using DomResourceStudioOrchestrationSetting = Storage.DOM.SlcResource_Studio.ConfigurationInstance;

	internal sealed class DomResourceStudioOrchestrationSettingsHandler : DomOrchestrationSettingsHandler<ResourceStudioOrchestrationSettings, DomResourceStudioOrchestrationSetting>
	{
		private DomResourceStudioOrchestrationSettingsHandler(MediaOpsPlanApi planApi) : base(planApi)
		{
		}

		internal static bool TryCreateOrUpdate(MediaOpsPlanApi planApi, ICollection<OrchestrationSettings> apiOrchestrationSettings, out DomInstanceBulkOperationResult<DomResourceStudioOrchestrationSetting> result)
		{
			var handler = new DomResourceStudioOrchestrationSettingsHandler(planApi);
			handler.CreateOrUpdate(apiOrchestrationSettings.OfType<ResourceStudioOrchestrationSettings>().ToList());

			result = new DomInstanceBulkOperationResult<DomResourceStudioOrchestrationSetting>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		internal static bool TryDelete(MediaOpsPlanApi planApi, ICollection<OrchestrationSettings> apiOrchestrationSettings, out DomInstanceBulkOperationResult<DomResourceStudioOrchestrationSetting> result)
		{
			var handler = new DomResourceStudioOrchestrationSettingsHandler(planApi);
			handler.Delete(apiOrchestrationSettings.OfType<ResourceStudioOrchestrationSettings>().ToList());

			result = new DomInstanceBulkOperationResult<DomResourceStudioOrchestrationSetting>(handler.SuccessfulItems, handler.UnsuccessfulItems, handler.TraceDataPerItem);

			return !result.HasFailures;
		}

		/// <summary>
		/// Removes stored orchestration settings that their owner stopped referencing when it was saved.
		/// </summary>
		/// <remarks>
		/// A failure is only logged. The owner was already saved without the reference, so settings that could not be
		/// removed are merely left behind unused.
		/// </remarks>
		/// <param name="planApi">The API used to remove the settings.</param>
		/// <param name="ids">The IDs of the settings to remove.</param>
		internal static void RemoveUnreferenced(MediaOpsPlanApi planApi, ICollection<Guid> ids)
		{
			if (ids == null || ids.Count == 0)
			{
				return;
			}

			new DomResourceStudioOrchestrationSettingsHandler(planApi).RemoveUnreferenced(ids);
		}

		protected override void CreateOrUpdateDomInstances(ICollection<ResourceStudioOrchestrationSettings> apiOrchestrationSettings)
		{
			if (apiOrchestrationSettings.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided orchestration settings are valid", nameof(apiOrchestrationSettings));
			}

			var toCreate = apiOrchestrationSettings.Where(x => x.IsNew).ToList();
			var toUpdate = apiOrchestrationSettings.Except(toCreate).ToList();

			var changeResults = GetSettingsWithChanges(toUpdate);

			var toCreateDomInstances = toCreate
				.Where(IsValid)
				.Select(x => x.GetInstanceWithChanges())
				.ToList();

			var toUpdateDomInstances = changeResults
				.Where(IsValid)
				.Select(x => new DomResourceStudioOrchestrationSetting(x.Instance))
				.ToList();

			PersistDomInstances(toCreateDomInstances.Concat(toUpdateDomInstances).ToList());
		}

		protected override void DeleteDomInstances(ICollection<ResourceStudioOrchestrationSettings> apiOrchestrationSettings)
		{
			if (apiOrchestrationSettings.Any(x => !IsValid(x)))
			{
				throw new ArgumentException($"Not all provided orchestration settings are valid", nameof(apiOrchestrationSettings));
			}

			DeleteDomResourceStudioInstances(apiOrchestrationSettings.Select(x => x.OriginalInstance).ToList());
		}

		private void RemoveUnreferenced(ICollection<Guid> ids)
		{
			try
			{
				var instances = planApi.DomHelpers.SlcResourceStudioHelper.GetConfigurations(ids).Select(x => x.ToInstance()).ToList();
				if (instances.Count == 0)
				{
					return;
				}

				planApi.DomHelpers.SlcResourceStudioHelper.DomHelper.DomInstances.TryDeleteInBatches(instances, out var domResult);
				foreach (var id in domResult.UnsuccessfulIds)
				{
					planApi.Logger.Error(this, "Failed to remove orchestration settings that are no longer referenced", [id.Id]);
				}
			}
			catch (Exception ex)
			{
				planApi.Logger.Error(this, $"Failed to remove orchestration settings that are no longer referenced: {ex}", ids.Cast<object>().ToArray());
			}
		}

		private ICollection<DomChangeResults> GetSettingsWithChanges(ICollection<ResourceStudioOrchestrationSettings> apiOrchestrationSettings)
		{
			return GetItemsWithChanges<ResourceStudioOrchestrationSettings, DomResourceStudioOrchestrationSetting>(
				apiOrchestrationSettings,
				p => p.OriginalInstance,
				p => p.GetInstanceWithChanges(),
				ids => planApi.DomHelpers.SlcResourceStudioHelper.GetConfigurations(ids),
				p => new OrchestrationSettingsNotFoundError { ErrorMessage = $"Resource studio orchestration setting with ID '{p.Id}' no longer exists.", Id = p.Id },
				(p, msg) => new OrchestrationSettingsValueAlreadyChangedError { ErrorMessage = msg, Id = p.Id })
				.ToList();
		}

		private void PersistDomInstances(ICollection<DomResourceStudioOrchestrationSetting> domInstances)
		{
			if (domInstances.Count == 0)
			{
				return;
			}

			var instancesToCreateOrUpdate = domInstances.Select(x => x.ToInstance()).ToList();
			planApi.DomHelpers.SlcResourceStudioHelper.DomHelper.DomInstances.TryCreateOrUpdateInBatches(instancesToCreateOrUpdate, out var domResult);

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

			ReportSuccess(domResult.SuccessfulItems.Select(x => new DomResourceStudioOrchestrationSetting(x)));
		}

		private void DeleteDomResourceStudioInstances(ICollection<DomResourceStudioOrchestrationSetting> domInstances)
		{
			if (domInstances.Count == 0)
			{
				return;
			}

			var instancesToDelete = domInstances.Select(x => x.ToInstance()).ToList();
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

			ReportSuccess(instancesToDelete.Where(x => domResult.SuccessfulIds.Contains(x.ID)).Select(x => new DomResourceStudioOrchestrationSetting(x)).ToArray());
		}
	}
}
