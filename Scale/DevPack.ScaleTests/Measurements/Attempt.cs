namespace DevPack.ScaleTests.Measurements
{
	using Skyline.DataMiner.Utils.PerformanceAnalyzer.Models;

	/// <summary>
	/// Links one API or full booking duration to its round and outcome.
	/// </summary>
	internal sealed class Attempt
	{
		internal Attempt(string level, int round, PerformanceData timing, string input, string output, string? error)
		{
			Level = level;
			Round = round;
			Operation = timing.MethodName;
			StartUtc = timing.StartTime;
			Milliseconds = timing.ExecutionTime.TotalMilliseconds;
			Input = input;
			Output = output;
			Error = error;
		}

		public string Level { get; }

		public int Round { get; }

		public string Operation { get; }

		public DateTime StartUtc { get; }

		public double Milliseconds { get; }

		public string Input { get; }

		public string Output { get; }

		public string? Error { get; }
	}
}
