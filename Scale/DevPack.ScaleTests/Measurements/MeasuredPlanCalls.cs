namespace DevPack.ScaleTests.Measurements
{
	using DevPack.ScaleTests.Configuration;

	using Skyline.DataMiner.Net.Helper;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.SDM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer.Models;

	/// <summary>
	/// Times Plan API calls and records the input, output, and validation for each attempt.
	/// </summary>
	internal sealed class MeasuredPlanCalls
	{
		private const int JobReadBatchSize = 1000;

		private readonly IMediaOpsPlanApi api;
		private readonly PerformanceTracker parent;
		private readonly List<Attempt> attempts;
		private readonly string level;
		private readonly int round;

		internal MeasuredPlanCalls(IMediaOpsPlanApi api, PerformanceTracker parent, List<Attempt> attempts, string level, int round)
		{
			this.api = api;
			this.parent = parent;
			this.attempts = attempts;
			this.level = level;
			this.round = round;
		}

		internal Job[] ReadJobs(IReadOnlyCollection<Guid> jobIds)
		{
			int requested = jobIds.Count;
			var jobs = Measure("Jobs.Read (batch)",
				() => jobIds.Batch(JobReadBatchSize).SelectMany(ids => api.Jobs.Read(ids)).ToArray(), out var timing);

			Record(timing, $"Requested jobs: {requested}", $"Returned jobs: {jobs.Length}", jobs.Length == requested,
				$"Expected {requested} seeded jobs, received {jobs.Length}.");
			return jobs;
		}

		internal Resource[] ReadResources(IReadOnlyCollection<Guid> resourceIds)
		{
			var resources = Measure("Resources.Read", () => api.Resources.Read(resourceIds).ToArray(), out var timing);

			Record(timing, $"Requested resources: {resourceIds.Count}", $"Returned resources: {resources.Length}",
				resources.Length == resourceIds.Count);
			return resources;
		}

		internal ResourcePool ReadResourcePool(Guid id)
		{
			var pool = Measure("ResourcePools.Read", () => api.ResourcePools.Read(id), out var timing);

			Record(timing, $"Pool ID: {id}", pool == null ? "No pool returned" : $"Pool: {pool.Name}", pool != null);
			return pool!;
		}

		internal Resource[] GetResourcesInPool(ResourcePool pool)
		{
			var resources = Measure("Resources.GetResourcesInPool", () => api.Resources.GetResourcesInPool(pool).ToArray(), out var timing);

			Record(timing, $"Pool: {pool.Name}", $"Returned resources: {resources.Length}");
			return resources;
		}

		internal Guid[] GetEligibleResources(ResourcePool pool, DateTimeOffset start, DateTimeOffset end, IReadOnlyCollection<Guid> expectedIds)
		{
			var request = new EligibleResourcesContext(start, end)
			{
				Filter = ResourceExposers.ResourcePoolIds.Contains(pool.Id),
			};
			var eligible = Measure("Resources.GetEligibleResources",
				() => api.Resources.GetEligibleResources(request).EligibleResources.Select(item => item.Resource.Id).ToArray(), out var timing);

			int matched = expectedIds.Count(eligible.Contains);
			string input = $"Pool: {pool.Name}\nStart: {start:O}\nEnd: {end:O}\nExpected resources: {expectedIds.Count}";
			string output = $"Eligible resources: {eligible.Length}\nMatched expected resources: {matched}";
			Record(timing, input, output, matched == expectedIds.Count);
			return eligible;
		}

		internal Workflow[] ReadCompleteWorkflows()
		{
			var complete = WorkflowExposers.State.Equal(WorkflowState.Complete);
			var workflows = Measure("Workflows.Read", () => api.Workflows.Read(complete).ToArray(), out var timing);

			Record(timing, "State: Complete", $"Returned workflows: {workflows.Length}");
			return workflows;
		}

		internal JobSettings GetJobSettings()
		{
			var settings = Measure("GlobalSettings.GetJobSettings", () => api.GlobalSettings.GetJobSettings(), out var timing);

			string output = settings == null ? "No settings returned" : $"Key prefix: {settings.KeyPrefix}\nDesired job state: {settings.DesiredJobState}";
			Record(timing, "No arguments", output, settings != null);
			return settings!;
		}

		internal Job CreateJob(Job job)
		{
			string input = DescribeJob(job);
			var draft = Measure("Jobs.Create", () => api.Jobs.Create(job), out var timing);

			Record(timing, input, DescribeJob(draft), draft != null);
			return draft!;
		}

		internal Job SaveJobAsTentative(Job job)
		{
			string input = DescribeJob(job);
			var tentative = Measure("Jobs.SaveAsTentative", () => api.Jobs.SaveAsTentative(job), out var timing);

			Record(timing, input, DescribeJob(tentative), tentative?.State == JobState.Tentative);
			return tentative!;
		}

		internal Job ConfirmJob(Job job)
		{
			string input = DescribeJob(job);
			var confirmed = Measure("Jobs.Confirm", () => api.Jobs.Confirm(job), out var timing);

			Record(timing, input, DescribeJob(confirmed), confirmed?.State == JobState.Confirmed);
			return confirmed!;
		}

		internal Job ReadConfirmedJob(Guid id)
		{
			var job = Measure("Jobs.Read", () => api.Jobs.Read(id), out var timing);

			Record(timing, $"Job ID: {id}", DescribeJob(job), job?.State == JobState.Confirmed);
			return job!;
		}

		private static string DescribeJob(Job? job)
		{
			return job == null ? "No job returned" : $"Job: {job.Name} ({job.State})";
		}

		private T Measure<T>(string operation, Func<T> action, out PerformanceData timing)
		{
			using var tracker = new PerformanceTracker(parent, "Plan", operation);
			timing = tracker.TrackedMethod;
			return action();
		}

		private void Record(PerformanceData timing, string input, string output, bool succeeded = true, string? failureMessage = null)
		{
			string? error = succeeded ? null : failureMessage ?? $"{timing.MethodName} did not return the expected result.";
			attempts.Add(new Attempt(level, round, timing, input, output, error));
			ScaleFailure.Require(succeeded, error ?? String.Empty);
		}
	}
}
