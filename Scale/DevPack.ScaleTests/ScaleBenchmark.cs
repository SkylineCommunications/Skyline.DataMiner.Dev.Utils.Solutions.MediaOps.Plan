namespace DevPack.ScaleTests
{
	using DevPack.ScaleTests.Configuration;
	using DevPack.ScaleTests.Measurements;
	using DevPack.ScaleTests.Reporting;
	using DevPack.ScaleTests.ScaleUp;

	using Skyline.DataMiner.CICD.Tools.WinEncryptedKeys.Lib;
	using Skyline.DataMiner.Net;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Runs all three levels in order on the QAOps Agent using one Plan client.
	/// </summary>
	[TestClass]
	[TestCategory("IntegrationTest")]
	[DoNotParallelize]
	public sealed class ScaleBenchmark
	{
		[TestMethod]
		public void RunPlanScaleBenchmark()
		{
			string user = ReadKey("QAOpsDataMinerUser");
			string password = ReadKey("QAOpsDataMinerPassword");
			using var connection = ConnectionSettings.GetConnection("localhost");
			connection.Authenticate(user, password, String.Empty);
			connection.Subscribe();

			var api = connection.GetMediaOpsPlanApi();
			var started = DateTime.UtcNow;
			var attempts = new List<Attempt>();
			var sampler = new SystemSampler();
			using var progress = new RunProgress(sampler);
			var workload = new MediaOpsWorkload(api, new MediaOpsArtifactWriter(api), started, progress.Log);

			using (sampler)
			{
				foreach (var level in ScaleLevel.All)
				{
					bool removeResources = true;
					try
					{
						using (progress.Start(level.Name, "Setup"))
						{
							workload.Grow(level);
						}

						Measure(api, workload, level, attempts, progress);
						removeResources = level == ScaleLevel.All.Last();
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

			string archive = BundleWriter.Save(started, attempts, sampler.Samples, progress.Durations);
			progress.Log($"Results saved: {archive}");
			Console.WriteLine($"Scale results: {archive}");

			var failed = attempts.FirstOrDefault(attempt => attempt.Error != null);
			if (failed != null)
			{
				Assert.Fail($"{failed.Level} round {failed.Round}, {failed.Operation}: {failed.Error}");
			}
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

		private static string ReadKey(string name)
		{
			bool found = Keys.TryRetrieveKey(name, out string? value);
			ScaleFailure.Require(found, $"Missing QAOps key: {name}.");

			return value;
		}
	}
}
