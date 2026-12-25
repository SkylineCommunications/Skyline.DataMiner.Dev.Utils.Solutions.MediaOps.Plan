namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	/// <summary>Applies the start actions failures that the Resource Manager reported for a job onto that job.</summary>
	internal static class StartActionsFailureReport
	{
		private const int MaxErrorMessageLength = 300;

		/// <summary>Adds or updates the start actions failure error and flags the resource nodes of the failing resources.</summary>
		public static void Apply(MediaOpsPlanApi planApi, Job job, ICollection<StartActionsFailure> failures)
		{
			if (planApi == null)
			{
				throw new ArgumentNullException(nameof(planApi));
			}

			if (job == null)
			{
				throw new ArgumentNullException(nameof(job));
			}

			if (failures == null)
			{
				throw new ArgumentNullException(nameof(failures));
			}

			var resourceNodes = job.NodeGraph.Nodes.OfType<JobResourceNode>().ToList();
			var resourcesById = planApi.Resources.Read(resourceNodes.Select(node => node.ResourceId).Distinct().ToList()).ToDictionary(resource => resource.Id);

			var descriptions = new List<string>();
			foreach (var failure in failures)
			{
				var nodes = failure.CoreResourceId == Guid.Empty
					? new List<JobResourceNode>()
					: resourceNodes.Where(node => resourcesById.TryGetValue(node.ResourceId, out var resource) && resource.CoreResourceId == failure.CoreResourceId).ToList();

				foreach (var node in nodes)
				{
					node.HasError = true;
				}

				descriptions.Add(Describe(failure, nodes.Select(node => resourcesById[node.ResourceId].Name).FirstOrDefault()));
			}

			job.AddError(new StartActionsFailedJobValidationError(ComposeMessage(descriptions.Distinct().ToList())));
		}

		private static string Describe(StartActionsFailure failure, string jobResourceName)
		{
			var resourceName = jobResourceName ?? failure.ResourceName;
			if (String.IsNullOrWhiteSpace(resourceName) && failure.CoreResourceId != Guid.Empty)
			{
				resourceName = failure.CoreResourceId.ToString();
			}

			var reason = String.IsNullOrWhiteSpace(failure.Details) ? failure.Reason : $"{failure.Reason}: {failure.Details.Trim()}";
			return String.IsNullOrWhiteSpace(resourceName) ? reason : $"'{resourceName}' ({reason})";
		}

		private static string ComposeMessage(IReadOnlyCollection<string> descriptions)
		{
			if (descriptions.Count == 0)
			{
				return "The reservation of the job could not be started.";
			}

			var message = $"The reservation of the job could not be started: {String.Join("; ", descriptions)}.";
			return message.Length <= MaxErrorMessageLength ? message : $"The reservation of the job could not be started because of {descriptions.Count} failure(s).";
		}
	}
}
