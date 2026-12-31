namespace DevPack.ScaleTests.Reporting
{
	using DevPack.ScaleTests.Measurements;

	using Skyline.DataMiner.Utils.PerformanceAnalyzer;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer.Loggers;
	using Skyline.DataMiner.Utils.PerformanceAnalyzer.Models;

	/// <summary>
	/// Shows progress on the Agent and records each stage's duration for the offline report.
	/// </summary>
	internal sealed class RunProgress : IPerformanceLogger, IDisposable
	{
		private readonly SystemSampler sampler;
		private readonly StreamWriter file;
		private string level = String.Empty;

		internal RunProgress(SystemSampler sampler)
		{
			this.sampler = sampler;
			string path = Path.Combine(BundleWriter.OutputDirectory, "progress.txt");
			file = new StreamWriter(path, append: false) { AutoFlush = true };
		}

		internal List<object> Durations { get; } = [];

		internal PerformanceTracker Start(string load, string stage)
		{
			level = load;
			sampler.Stage = $"{level} {stage}";
			Log($"{stage} started");
			return new PerformanceTracker(new PerformanceCollector(this), level, stage);
		}

		internal void Log(string message)
		{
			file.WriteLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC  {level,-6}  {message}");
		}

		void IPerformanceLogger.Report(List<PerformanceData> data)
		{
			var timing = data.Single();
			Durations.Add(new
			{
				Level = level,
				Stage = timing.MethodName,
				Milliseconds = timing.ExecutionTime.TotalMilliseconds,
			});

			Log($"{timing.MethodName} finished in {timing.ExecutionTime:c}");
		}

		public void Dispose()
		{
			file.Dispose();
		}
	}
}
