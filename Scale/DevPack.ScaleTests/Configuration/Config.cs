namespace DevPack.ScaleTests.Configuration
{
	using System.Net;
	using System.Reflection;

	using Microsoft.Extensions.Configuration;

	using Skyline.DataMiner.CICD.Tools.WinEncryptedKeys.Lib;

	/// <summary>
	/// Selects the connection and workload for a local run or a packaged QAOps run.
	/// </summary>
	internal sealed class Config
	{
		private Config(IConfiguration configuration, bool isQaOps)
		{
			string? parallelRuns = configuration["SCALE_PARALLEL_RUNS"];
			ParallelRuns = String.IsNullOrWhiteSpace(parallelRuns) ? 1 : Int32.Parse(parallelRuns);

			UseRealDma = isQaOps || IsEnabled(configuration["MEDIAOPS_PLAN_USE_REAL_DMA"]);
			if (!UseRealDma)
			{
				return;
			}

			UseCustomScale = IsEnabled(configuration["USE_CUSTOM_SCALE"]);
			if (UseCustomScale)
			{
				Levels = [ScaleLevel.Custom(configuration)];
			}

			if (isQaOps)
			{
				Username = ReadKey("QAOpsDataMinerUser");
				Password = ReadKey("QAOpsDataMinerPassword");
				return;
			}

			string? prefix = configuration["CRED_PREFIX"];
			if (prefix == null)
			{
				var credentials = CredentialCache.DefaultNetworkCredentials;
				Username = credentials.UserName;
				Password = credentials.Password;
				Domain = credentials.Domain;
				Host = configuration["DATAMINER_HOST"] ?? "localhost";
				return;
			}

			Username = configuration[prefix + "_USERNAME"] ?? throw new ArgumentException($"Missing {prefix}_USERNAME.");
			Password = configuration[prefix + "_PASSWORD"] ?? throw new ArgumentException($"Missing {prefix}_PASSWORD.");
			Domain = configuration[prefix + "_DOMAIN"] ?? String.Empty;
			Host = configuration[prefix + "_HOST"] ?? "localhost";
		}

		internal bool UseRealDma { get; }

		internal int ParallelRuns { get; }

		internal bool UseCustomScale { get; }

		internal ScaleLevel[] Levels { get; } = ScaleLevel.All;

		internal string Host { get; } = "localhost";

		internal string Username { get; } = String.Empty;

		internal string Password { get; } = String.Empty;

		internal string Domain { get; } = String.Empty;

		internal static Config Load()
		{
			var assembly = Assembly.GetExecutingAssembly();
			var builder = new ConfigurationBuilder();
			bool isQaOps = Keys.TryRetrieveKey("BridgeId", out string? bridgeId) && !String.IsNullOrWhiteSpace(bridgeId);

			if (isQaOps)
			{
				var settings = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
					.ToDictionary(item => item.Key, item => (string?)item.Value);
				builder.AddInMemoryCollection(settings);
			}
			else
			{
				builder.AddUserSecrets(assembly).AddEnvironmentVariables();
			}

			return new Config(builder.Build(), isQaOps);
		}

		private static bool IsEnabled(string? value)
		{
			return String.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1";
		}

		private static string ReadKey(string name)
		{
			bool found = Keys.TryRetrieveKey(name, out string? value);
			ScaleFailure.Require(found, $"Missing QAOps key: {name}.");

			return value;
		}
	}
}
