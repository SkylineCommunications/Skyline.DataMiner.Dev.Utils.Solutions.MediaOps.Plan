namespace DevPack.ScaleTests.Measurements
{
	using DevPack.ScaleTests.Configuration;
	using DevPack.ScaleTests.ScaleUp;

	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.SDM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer.Loggers;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer.Models;

	/// <summary>
	/// Measures a tentative booking and its individual Plan calls, excluding job deletion.
	/// </summary>
	internal sealed class BookingRound : IPerformanceLogger
	{
		private readonly IMediaOpsPlanApi api;
		private readonly BookingSelection selection;
		private readonly List<Attempt> attempts;
		private PerformanceTracker booking = null!;
		private PerformanceData timing = null!;
		private string? activeCall;

		internal BookingRound(IMediaOpsPlanApi api, BookingSelection selection, List<Attempt> attempts)
		{
			this.api = api;
			this.selection = selection;
			this.attempts = attempts;
		}

		internal void Run(string level, string phase, int rounds)
		{
			for (int round = 1; round <= rounds; round++)
			{
				Book(level, phase, round);
			}
		}

		void IPerformanceLogger.Report(List<PerformanceData> data)
		{
			timing = data.Single();
		}

		private void Book(string level, string phase, int round)
		{
			Job? job = null;
			string? error = null;
			try
			{
				using (booking = new PerformanceTracker(new PerformanceCollector(this), "Plan", "Booking.Tentative"))
				{
					SelectResources();
					job = PrepareJob($"SCALETEST {level} {phase} {round}");

					var draft = Call("Jobs.Create", () => api.Jobs.Create(job));
					Call("Jobs.SaveAsTentative", () => api.Jobs.SaveAsTentative(draft), saved => saved.State == JobState.Tentative);
					Call("Jobs.Read", () => api.Jobs.Read(job.Id), stored => stored.State == JobState.Tentative);
				}
			}
			catch (Exception exception) when (exception is MediaOpsException or MediaOpsBulkException or ScaleFailure)
			{
				error = exception.Message;
			}
			finally
			{
				if (job != null)
				{
					api.Jobs.Delete(job.Id, new JobDeleteOptions { ForceDelete = true });
				}
			}

			foreach (var call in timing.SubMethods)
			{
				string? callError = call.MethodName == activeCall ? error : null;
				attempts.Add(new Attempt(level, phase, round, call, callError));
			}

			attempts.Add(new Attempt(level, phase, round, timing, error));
		}

		private void SelectResources()
		{
			var ids = selection.ResourceIds;
			Call("Resources.Read", () => api.Resources.Read(ids).ToArray(), resources => resources.Length == ids.Length);
			var pool = Call("ResourcePools.Read", () => api.ResourcePools.Read(selection.PoolId));
			Call("Resources.GetResourcesInPool", () => api.Resources.GetResourcesInPool(pool).ToArray());

			var request = new EligibleResourcesContext(selection.Start, selection.End)
			{
				Filter = ResourceExposers.ResourcePoolIds.Contains(pool.Id),
			};
			Call("Resources.GetEligibleResources",
				() => api.Resources.GetEligibleResources(request).EligibleResources.Select(item => item.Resource.Id).ToArray(),
				eligible => ids.All(eligible.Contains));
		}

		private Job PrepareJob(string name)
		{
			var complete = WorkflowExposers.State.Equal(WorkflowState.Complete);
			var workflows = Call("Workflows.Read", () => api.Workflows.Read(complete).ToArray());
			var workflow = workflows.Single(item => item.Id == selection.WorkflowId);
			Call("GlobalSettings.GetJobSettings", () => api.GlobalSettings.GetJobSettings());

			var job = Job.FromWorkflow(api, workflow);
			job.Name = name;
			job.PreRollStart = selection.Start;
			job.Start = selection.Start;
			job.End = selection.End;
			job.PostRollEnd = selection.End;

			return job;
		}

		private T Call<T>(string name, Func<T> action, Func<T, bool>? valid = null)
		{
			activeCall = name;
			T result;
			using (new PerformanceTracker(booking, "Plan", name))
			{
				result = action();
			}

			bool succeeded = result != null && (valid == null || valid(result));
			ScaleFailure.Require(succeeded, $"{name} did not return the expected result.");
			activeCall = null;

			return result;
		}
	}
}