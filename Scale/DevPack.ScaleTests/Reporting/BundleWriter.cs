namespace DevPack.ScaleTests.Reporting
{
	using System.Globalization;
	using System.IO.Compression;
	using System.Reflection;
	using System.Text.RegularExpressions;

	using DevPack.ScaleTests.Configuration;
	using DevPack.ScaleTests.Measurements;

	using Newtonsoft.Json;
	using Newtonsoft.Json.Linq;
	using Newtonsoft.Json.Serialization;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Packages a run's metrics and offline reports for manual download.
	/// </summary>
	internal static class BundleWriter
	{
		private static readonly JsonSerializerSettings SerializerSettings = new()
		{
			ContractResolver = new CamelCasePropertyNamesContractResolver(),
			StringEscapeHandling = StringEscapeHandling.EscapeHtml,
		};

		internal static string OutputDirectory { get; } = Directory.CreateDirectory(Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Skyline", "MediaOpsPlan", "Scale")).FullName;

		internal static JObject SnapshotExamples(IReadOnlyDictionary<string, ApiNamedObject> examples)
		{
			return JObject.FromObject(examples, JsonSerializer.Create(SerializerSettings));
		}

		internal static string Save(DateTime startedUtc, Config config, List<Attempt> attempts, List<object> samples, List<object> durations, JObject examples)
		{
			var run = new
			{
				Environment = BuildMetadata("ScaleEnvironment"),
				CommitSha = BuildMetadata("CommitSha"),
				StartedUtc = startedUtc,
				Environment.MachineName,
				config.Host,
				config.ParallelRuns,
				config.Levels,
				RoundsPerLevel = config.ParallelRuns * ScaleLevel.MeasuredRounds,
				Durations = durations,
				Summaries = attempts.GroupBy(a => new { a.Level, a.Operation }).Select(Summarize),
				Attempts = attempts,
				Samples = samples,
				Examples = examples,
			};

			string json = JsonConvert.SerializeObject(run, SerializerSettings);

			string metricsName = MetricsFileName(run.Environment, run.CommitSha, startedUtc);
			string path = Path.Combine(OutputDirectory, Path.ChangeExtension(metricsName, ".zip"));

			using var archive = new ZipArchive(File.Open(path, FileMode.CreateNew), ZipArchiveMode.Create);
			Write(archive, metricsName, json);
			Write(archive, "report.html", ReadTemplate("report.html").Replace("<!--RUN-->", json));
			Write(archive, "trends.html", ReadTemplate("trends.html"));

			return path;
		}

		private static string? BuildMetadata(string key)
		{
			return typeof(BundleWriter).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
				.SingleOrDefault(attribute => attribute.Key == key)?.Value;
		}

		private static string MetricsFileName(string? environment, string? commitSha, DateTime startedUtc)
		{
			string timestamp = startedUtc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
			if (environment == null || commitSha == null)
			{
				return $"run_{timestamp}.json";
			}

			string name = Regex.Replace(environment, @"[^\p{L}\p{N}._-]+", "-");
			return $"{name}_{commitSha.Substring(0, 8)}_{timestamp}.json";
		}

		private static string ReadTemplate(string name)
		{
			using var template = typeof(BundleWriter).Assembly.GetManifestResourceStream($"DevPack.ScaleTests.Reporting.{name}");
			using var reader = new StreamReader(template);
			return reader.ReadToEnd();
		}

		private static void Write(ZipArchive archive, string name, string content)
		{
			using var writer = new StreamWriter(archive.CreateEntry(name).Open());
			writer.Write(content);
		}

		private static object Summarize(IEnumerable<Attempt> attempts)
		{
			var first = attempts.First();
			int count = attempts.Count();
			double[] times = attempts.Where(a => a.Error == null).Select(a => a.Milliseconds).OrderBy(ms => ms).ToArray();
			int failures = count - times.Length;

			// Only successful calls contribute latency. Use nearest rank for p95.
			int n = times.Length;
			double? median = n == 0 ? null : (times[(n - 1) / 2] + times[n / 2]) / 2;
			double? p95 = n == 0 ? null : times[(int)Math.Ceiling(n * 0.95) - 1];

			return new
			{
				first.Level,
				first.Operation,
				Count = count,
				Failures = failures,
				FailurePercent = 100.0 * failures / count,
				Min = n == 0 ? (double?)null : times[0],
				Average = n == 0 ? (double?)null : times.Average(),
				Median = median,
				P95 = p95,
				Max = n == 0 ? (double?)null : times[n - 1],
			};
		}
	}
}
