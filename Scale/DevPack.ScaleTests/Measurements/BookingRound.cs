namespace DevPack.ScaleTests.Measurements
{
	using DevPack.ScaleTests.Configuration;
	using DevPack.ScaleTests.ScaleUp;

	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.SDM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer;

	/// <summary>
	/// Times the dashboard batch read separately from a complete booking and its individual calls.
	/// </summary>
	internal sealed class BookingRound
	{
		private readonly IMediaOpsPlanApi api;
		private readonly PerformanceTracker measurement;
		private readonly List<Attempt> attempts;
		private PerformanceTracker booking = null!;
		private string? activeCall;

		internal BookingRound(IMediaOpsPlanApi api, PerformanceTracker measurement, List<Attempt> attempts)
		{
			this.api = api;
			this.measurement = measurement;
			this.attempts = attempts;
		}

		internal void Run(string level, int round, BookingSelection selection, IReadOnlyCollection<Guid> jobIds)
		{
			ReadBatch(level, round, jobIds);
			Book(level, round, selection);
		}

		private void ReadBatch(string level, int round, IReadOnlyCollection<Guid> jobIds)
		{
			string? error = null;
			var batch = new PerformanceTracker(measurement, "Plan", "Jobs.Read (batch)");
			try
			{
				Job[] jobs;
				using (batch)
				{
					jobs = api.Jobs.Read(jobIds).ToArray();
				}

				ScaleFailure.Require(jobs.Length == jobIds.Count, $"Expected {jobIds.Count} seeded jobs, received {jobs.Length}.");
			}
			catch (Exception exception) when (exception is MediaOpsException or MediaOpsBulkException or ScaleFailure)
			{
				error = exception.Message;
			}

			attempts.Add(new Attempt(level, round, batch.TrackedMethod, error));
		}

		private void Book(string level, int round, BookingSelection selection)
		{
			Job? job = null;
			string? error = null;
			activeCall = null;

			try
			{
				using (booking = new PerformanceTracker(measurement, "Plan", "Booking.Confirmed"))
				{
					SelectResources(selection);
					job = PrepareJob(selection, $"SCALETEST {level} {round}");

					var draft = Call("Jobs.Create", () => api.Jobs.Create(job));
					var tentative = Call("Jobs.SaveAsTentative", () => api.Jobs.SaveAsTentative(draft), saved => saved.State == JobState.Tentative);
					Call("Jobs.Confirm", () => api.Jobs.Confirm(tentative), saved => saved.State == JobState.Confirmed);
					Call("Jobs.Read", () => api.Jobs.Read(job.Id), stored => stored.State == JobState.Confirmed);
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

			foreach (var call in booking.TrackedMethod.SubMethods)
			{
				string? callError = call.MethodName == activeCall ? error : null;
				attempts.Add(new Attempt(level, round, call, callError));
			}

			attempts.Add(new Attempt(level, round, booking.TrackedMethod, error));
		}

		private void SelectResources(BookingSelection selection)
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

		private Job PrepareJob(BookingSelection selection, string name)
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
