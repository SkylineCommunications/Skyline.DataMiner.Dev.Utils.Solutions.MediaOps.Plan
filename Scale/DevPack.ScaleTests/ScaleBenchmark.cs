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

			var api = new MediaOpsPlanApi(connection);
			var started = DateTime.UtcNow;
			var workload = new MediaOpsWorkload(api, new MediaOpsArtifactWriter(api), started);
			var attempts = new List<Attempt>();
			var sampler = new SystemSampler();

			try
			{
				using (sampler)
				{
					foreach (var level in ScaleLevel.All)
					{
						sampler.Stage = level.Name + " setup";
						workload.Grow(level);

						var booking = new BookingRound(api, workload.Booking, attempts);
						sampler.Stage = level.Name + " warm-up";
						booking.Run(level.Name, "Warm-up", ScaleLevel.WarmupRounds);

						sampler.Stage = level.Name + " measured";
						booking.Run(level.Name, "Measured", ScaleLevel.MeasuredRounds);
					}
				}

				string archive = BundleWriter.Save(started, attempts, sampler.Samples);
				Console.WriteLine($"Scale results: {archive}");
			}
			finally
			{
				workload.Cleanup();
			}

			var failed = attempts.FirstOrDefault(attempt => attempt.Error != null);
			if (failed != null)
			{
				Assert.Fail($"{failed.Level} {failed.Phase} round {failed.Round}, {failed.Operation}: {failed.Error}");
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
