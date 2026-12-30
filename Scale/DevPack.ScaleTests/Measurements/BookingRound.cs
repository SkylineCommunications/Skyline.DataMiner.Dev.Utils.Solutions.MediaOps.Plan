namespace DevPack.ScaleTests.Measurements
{
	using DevPack.ScaleTests.Reporting;
	using DevPack.ScaleTests.ScaleUp;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer;

	/// <summary>
	/// Times the dashboard batch read separately from a complete booking and its individual calls.
	/// </summary>
	internal sealed class BookingRound
	{
		private readonly IMediaOpsPlanApi api;
		private readonly IJobsRepository jobCreator;
		private readonly PerformanceTracker measurement;
		private readonly List<Attempt> attempts;
		private readonly Action<Guid, Exception> deferDeletion;

		internal BookingRound(IMediaOpsPlanApi api, IJobsRepository jobCreator, PerformanceTracker measurement, List<Attempt> attempts,
			Action<Guid, Exception> deferDeletion)
		{
			this.api = api;
			this.jobCreator = jobCreator;
			this.measurement = measurement;
			this.attempts = attempts;
			this.deferDeletion = deferDeletion;
		}

		internal void Run(string level, int round, BookingSelection selection, IReadOnlyCollection<Guid> jobIds)
		{
			try
			{
				var calls = new MeasuredPlanCalls(api, measurement, attempts, level, round);
				calls.ReadJobs(jobIds);
			}
			catch (Exception)
			{
				// The read attempt already recorded the failure. Continue with the separate booking measurement.
			}

			Book(level, round, selection);
		}

		private void Book(string level, int round, BookingSelection selection)
		{
			string name = $"SCALETEST {level} {round}";
			Job? job = null;
			Job? readback = null;
			string? error = null;
			var booking = new PerformanceTracker(measurement, "Plan", "Booking.Confirmed");

			try
			{
				using (booking)
				{
					var calls = new MeasuredPlanCalls(api, booking, attempts, level, round);
					SelectResources(calls, selection);
					job = PrepareJob(calls, selection, name);

					var draft = calls.CreateJob(job, jobCreator);
					var tentative = calls.SaveJobAsTentative(draft);
					calls.ConfirmJob(tentative);
					readback = calls.ReadConfirmedJob(job.Id);
				}
			}
			catch (Exception exception)
			{
				error = FailureDetails.Describe(exception);
			}
			finally
			{
				if (job != null)
				{
					DeleteJob(job.Id);
				}
			}

			string input = $"Job: {name}\nWorkflow ID: {selection.WorkflowId}\nResources: {selection.ResourceIds.Length}\nStart: {selection.Start:O}\nEnd: {selection.End:O}";
			string output = readback == null ? "No confirmed job read back" : $"Job: {readback.Name} ({readback.State})";
			attempts.Add(new Attempt(level, round, booking.TrackedMethod, input, output, error));
		}

		private void DeleteJob(Guid id)
		{
			try
			{
				api.Jobs.Delete(id, new JobDeleteOptions { ForceDelete = true });
			}
			catch (Exception exception)
			{
				deferDeletion(id, exception);
			}
		}

		private static void SelectResources(MeasuredPlanCalls calls, BookingSelection selection)
		{
			calls.ReadResources(selection.ResourceIds);
			var pool = calls.ReadResourcePool(selection.PoolId);
			calls.GetResourcesInPool(pool);
			calls.GetEligibleResources(pool, selection.Start, selection.End, selection.ResourceIds);
		}

		private Job PrepareJob(MeasuredPlanCalls calls, BookingSelection selection, string name)
		{
			var workflows = calls.ReadCompleteWorkflows();
			var workflow = workflows.Single(item => item.Id == selection.WorkflowId);
			calls.GetJobSettings();

			var job = Job.FromWorkflow(api, workflow);
			job.Name = name;
			job.PreRollStart = selection.Start;
			job.Start = selection.Start;
			job.End = selection.End;
			job.PostRollEnd = selection.End;

			return job;
		}
	}
}
