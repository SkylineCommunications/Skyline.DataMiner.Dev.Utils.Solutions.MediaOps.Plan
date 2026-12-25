namespace DevPack.ScaleTests
{
	using DevPack.ScaleTests.Configuration;
	using DevPack.ScaleTests.Measurements;
	using DevPack.ScaleTests.Reporting;
	using DevPack.ScaleTests.ScaleUp;

	using Newtonsoft.Json.Linq;

	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Runs the selected scale levels in order using one Plan client.
	/// </summary>
	[TestClass]
	[TestCategory("IntegrationTest")]
	[DoNotParallelize]
	public sealed class ScaleBenchmark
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

		private static void RunBenchmark()
		{
			var config = Config.Load();
			if (!config.UseRealDma)
			{
				Assert.Inconclusive("Set MEDIAOPS_PLAN_USE_REAL_DMA=true to run the scale benchmark on a test system.");
			}

			using var connection = CreateConnection(config);
			var api = new MediaOpsPlanApi(connection);
			var started = DateTime.UtcNow;
			var attempts = new List<Attempt>();
			var examples = new JObject();
			var sampler = new SystemSampler();
			using var progress = new RunProgress(sampler);
			var workload = new MediaOpsWorkload(api, new ArtifactWriter(api), started, progress.Log);

			using (sampler)
			{
				foreach (var level in config.Levels)
				{
					bool removeResources = true;
					try
					{
						using (progress.Start(level.Name, "Setup"))
						{
							workload.Grow(level);
						}

						Measure(api, workload, level, attempts, progress);
						sampler.Stage = $"{level.Name} Examples";
						examples.Add(level.Name, BundleWriter.SnapshotExamples(workload.ReadExamples()));
						removeResources = level == config.Levels.Last();
					}
					finally
					{
						using (progress.Start(level.Name, "Cleanup"))
						{
							workload.Cleanup(removeResources);
						}
					}
				}
			}

			string archive = BundleWriter.Save(started, config.Levels, attempts, sampler.Samples, progress.Durations, examples);
			progress.Log($"Results saved: {archive}");
			Console.WriteLine($"Scale results: {archive}");

			var failed = attempts.FirstOrDefault(attempt => attempt.Error != null);
			if (failed != null)
			{
				Assert.Fail($"{failed.Level} round {failed.Round}, {failed.Operation}: {failed.Error}");
			}
		}

		private static IConnection CreateConnection(Config config)
		{
			var connection = ConnectionSettings.GetConnection(config.Host);
			connection.Authenticate(config.Username, config.Password, config.Domain);
			connection.Subscribe();

			return connection;
		}

		private static void Measure(IMediaOpsPlanApi api, MediaOpsWorkload workload, ScaleLevel level, List<Attempt> attempts, RunProgress progress)
		{
			using var measurement = progress.Start(level.Name, "Measurement");
			var booking = new BookingRound(api, measurement, attempts);

			for (int round = 1; round <= ScaleLevel.MeasuredRounds; round++)
			{
				var selection = workload.Bookings[(round - 1) % workload.Bookings.Count];
				booking.Run(level.Name, round, selection, workload.JobIds);

				if (round % 10 == 0)
				{
					progress.Log($"Measurements: {round}/{ScaleLevel.MeasuredRounds}");
				}
			}
		}
	}
}
