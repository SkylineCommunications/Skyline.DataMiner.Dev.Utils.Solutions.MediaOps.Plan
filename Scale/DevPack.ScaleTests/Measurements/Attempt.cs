namespace DevPack.ScaleTests.Measurements
{
	using Skyline.DataMiner.Utils.PerformanceAnalyzer.Models;

	/// <summary>
	/// Links one API or full booking duration to its round and any error.
	/// </summary>
	internal sealed class Attempt
	{
		internal Attempt(string level, int round, PerformanceData timing, string? error)
		{
			Level = level;
			Round = round;
			Operation = timing.MethodName;
			StartUtc = timing.StartTime;
			Milliseconds = timing.ExecutionTime.TotalMilliseconds;
			Error = error;
		}

		public string Level { get; }

		public int Round { get; }

		public string Operation { get; }

		public DateTime StartUtc { get; }

		public double Milliseconds { get; }

		public string? Error { get; }
	}
}
