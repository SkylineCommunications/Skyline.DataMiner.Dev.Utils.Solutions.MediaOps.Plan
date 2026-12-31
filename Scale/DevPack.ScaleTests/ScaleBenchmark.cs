namespace DevPack.ScaleTests
{
	using System.Collections.Concurrent;

	using DevPack.ScaleTests.Configuration;
	using DevPack.ScaleTests.Measurements;
	using DevPack.ScaleTests.Reporting;
	using DevPack.ScaleTests.ScaleUp;

	using Newtonsoft.Json.Linq;

	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer.Loggers;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer.Models;

	/// <summary>
	/// Provisions each scale level once and measures the workload with concurrent Plan clients.
	/// </summary>
	[TestClass]
	[TestCategory("IntegrationTest")]
	[DoNotParallelize]
	public sealed class ScaleBenchmark : IPerformanceLogger
	{
		[TestMethod]
		public void RunPlanScaleBenchmark()
		{
			try
			{
				RunBenchmark();
			}
			catch (Exception exception)
			{
				string? details = FailureDetails.DescribeServerError(exception);
				if (details == null)
				{
					throw;
				}

				throw new InvalidOperationException(details, exception);
			}
		}

		private void RunBenchmark()
		{
			var config = Config.Load();
			if (!config.UseRealDma)
			{
				Assert.Inconclusive("Set MEDIAOPS_PLAN_USE_REAL_DMA=true to run the scale benchmark on a test system.");
			}

			using var connection = CreateConnection(config);
			var api = new MediaOpsPlanApi(connection);
			var clients = new List<IMediaOpsPlanApi> { api };
			var additionalConnections = new List<IConnection>();
			try
			{
				for (int run = 1; run < config.ParallelRuns; run++)
				{
					var runConnection = CreateConnection(config);
					additionalConnections.Add(runConnection);
					clients.Add(new MediaOpsPlanApi(runConnection));
				}

				RunLevels(api, clients, config);
			}
			finally
			{
				foreach (var runConnection in additionalConnections)
				{
					runConnection.Dispose();
				}
			}
		}

		private void RunLevels(MediaOpsPlanApi api, IReadOnlyList<IMediaOpsPlanApi> clients, Config config)
		{
			var started = DateTime.UtcNow;
			var attempts = new List<Attempt>();
			var examples = new JObject();
			var sampler = new SystemSampler();
			using var progress = new RunProgress(sampler);
			var workload = new MediaOpsWorkload(api, new ArtifactWriter(api), started, config.ParallelRuns, progress.Log);
			var jobCreator = api.Jobs;

			using (sampler)
			{
				foreach (var level in config.Levels)
				{
					var deferredDeletes = new ConcurrentQueue<Guid>();
					bool removeResources = true;
					try
					{
						using (progress.Start(level.Name, "Setup"))
						{
							workload.Grow(level);
						}

						using (progress.Start(level.Name, "Measurement"))
						{
							var runs = clients.Select((client, index) => Task.Run(
								() => Measure(client, jobCreator, workload, level, index, deferredDeletes, progress))).ToArray();
							Task.WaitAll(runs);
							attempts.AddRange(runs.SelectMany(run => run.Result).OrderBy(attempt => attempt.StartUtc));
						}
						sampler.Stage = $"{level.Name} Examples";
						examples.Add(level.Name, BundleWriter.SnapshotExamples(workload.ReadExamples()));
						removeResources = level == config.Levels.Last();
					}
					finally
					{
						using (progress.Start(level.Name, "Cleanup"))
						{
							workload.JobIds.AddRange(deferredDeletes);
							workload.Cleanup(removeResources);
						}
					}
				}
			}

			string archive = BundleWriter.Save(started, config, attempts, sampler.Samples, progress.Durations, examples);
			progress.Log($"Results saved: {archive}");
			Console.WriteLine($"Scale results: {archive}");
		}

		private static IConnection CreateConnection(Config config)
		{
			var connection = ConnectionSettings.GetConnection(config.Host);
			try
			{
				connection.Authenticate(config.Username, config.Password, config.Domain);
				connection.Subscribe();
				return connection;
			}
			catch
			{
				connection.Dispose();
				throw;
			}
		}

		private List<Attempt> Measure(IMediaOpsPlanApi api, IJobsRepository jobCreator, MediaOpsWorkload workload, ScaleLevel level, int run,
			ConcurrentQueue<Guid> deferredDeletes, RunProgress progress)
		{
			int firstRound = run * ScaleLevel.MeasuredRounds;
			var attempts = new List<Attempt>();
			using var measurement = new PerformanceTracker(new PerformanceCollector(this), level.Name, "Measurement");
			var booking = new BookingRound(api, jobCreator, measurement, attempts, (id, exception) =>
			{
				deferredDeletes.Enqueue(id);
				lock (progress)
				{
					progress.Log($"Jobs.Delete failed for {id}: {FailureDetails.Describe(exception)}");
				}
			});

			for (int round = 1; round <= ScaleLevel.MeasuredRounds; round++)
			{
				var workflow = workload.Bookings[(round - 1) % workload.Bookings.Count];
				var start = workflow.Start.AddMinutes(run * ScaleLevel.SlotMinutes);
				var selection = new BookingSelection(workflow.WorkflowId, workflow.PoolId, workflow.ResourceIds, start);
				booking.Run(level.Name, firstRound + round, selection, workload.JobIds);

				if (round % 10 == 0)
				{
					lock (progress)
					{
						progress.Log($"Run {run + 1} measurements: {round}/{ScaleLevel.MeasuredRounds}");
					}
				}
			}

			return attempts;
		}

		void IPerformanceLogger.Report(List<PerformanceData> data)
		{
			// BookingRound records the call timings; RunProgress records the stage duration.
		}
	}
}
