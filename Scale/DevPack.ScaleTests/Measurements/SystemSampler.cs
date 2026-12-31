namespace DevPack.ScaleTests.Measurements
{

	using System.Diagnostics;

	/// <summary>
	/// Samples the Agent and its main processes while the benchmark thread makes Plan calls.
	/// </summary>
	internal sealed class SystemSampler : IDisposable
	{
		private readonly ManualResetEventSlim stop = new();
		private readonly Task sampling;
		private volatile string stage = "Setup";

		internal SystemSampler()
		{
			sampling = Task.Run(Collect);
		}

		internal string Stage
		{
			set { stage = value; }
		}

		internal List<object> Samples { get; } = [];

		public void Dispose()
		{
			stop.Set();
			sampling.GetAwaiter().GetResult();
			stop.Dispose();
		}

		private void Collect()
		{
			using var cpu = new PerformanceCounter("Processor", "% Processor Time", "_Total");
			using var memory = new PerformanceCounter("Memory", "Available MBytes");
			using var reads = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total");
			using var writes = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total");

			// Rate counters need a first reading before they can report an interval.
			cpu.NextValue();
			reads.NextValue();
			writes.NextValue();

			string[] names = ["SLNet", "SLDataMiner", "SLDataGateway", "SLAutomation"];
			var processes = names.SelectMany(Process.GetProcessesByName).Append(Process.GetCurrentProcess()).ToArray();
			var previous = processes.ToDictionary(process => process.Id, process => process.TotalProcessorTime);
			var interval = Stopwatch.StartNew();

			bool finished;
			do
			{
				finished = stop.Wait(1000);
				double seconds = interval.Elapsed.TotalSeconds;
				interval.Restart();

				var readings = new List<object>();
				foreach (var process in processes)
				{
					process.Refresh();
					var total = process.TotalProcessorTime;
					double used = (total - previous[process.Id]).TotalSeconds;
					previous[process.Id] = total;

					readings.Add(new
					{
						process.ProcessName,
						process.Id,
						CpuPercent = 100 * used / (seconds * Environment.ProcessorCount),
						process.PrivateMemorySize64,
					});
				}

				Samples.Add(new
				{
					Utc = DateTime.UtcNow,
					Stage = stage,
					CpuPercent = cpu.NextValue(),
					AvailableMB = memory.NextValue(),
					ReadBytesPerSecond = reads.NextValue(),
					WriteBytesPerSecond = writes.NextValue(),
					Processes = readings,
				});
			}
			while (!finished);

			foreach (var process in processes)
			{
				process.Dispose();
			}
		}
	}
}