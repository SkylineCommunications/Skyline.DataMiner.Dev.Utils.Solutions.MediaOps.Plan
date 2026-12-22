namespace DevPack.ScaleTests.Reporting
{
	using System.IO.Compression;

	using DevPack.ScaleTests.Configuration;
	using DevPack.ScaleTests.Measurements;

	using Newtonsoft.Json;
	using Newtonsoft.Json.Serialization;

	/// <summary>
	/// Packages the latest run and an offline copy of its report for manual download.
	/// </summary>
	internal static class BundleWriter
	{
		internal static string Save(DateTime startedUtc, List<Attempt> attempts, List<object> samples)
		{
			var run = new
			{
				StartedUtc = startedUtc,
				Environment.MachineName,
				Levels = ScaleLevel.All,
				Summaries = attempts.GroupBy(a => new { a.Level, a.Phase, a.Operation }).Select(Summarize),
				Attempts = attempts,
				Samples = samples,
			};

			string json = JsonConvert.SerializeObject(run, new JsonSerializerSettings
			{
				ContractResolver = new CamelCasePropertyNamesContractResolver(),
				StringEscapeHandling = StringEscapeHandling.EscapeHtml,
			});

			string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
			var directory = Directory.CreateDirectory(Path.Combine(programData, "Skyline", "MediaOpsPlan", "Scale"));
			string path = Path.Combine(directory.FullName, "latest.zip");

			using var template = typeof(BundleWriter).Assembly.GetManifestResourceStream("DevPack.ScaleTests.Reporting.report.html");
			using var reader = new StreamReader(template);
			using var archive = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
			Write(archive, "run.json", json);
			Write(archive, "report.html", reader.ReadToEnd().Replace("<!--RUN-->", json));

			return path;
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
				first.Phase,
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