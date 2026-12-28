namespace DevPack.ScaleTests.Configuration
{
	using Microsoft.Extensions.Configuration;

	/// <summary>
	/// Sets the dataset size and the resource node counts shared by jobs and workflows.
	/// </summary>
	internal sealed class ScaleLevel
	{
		internal const int ParallelRuns = 4;
		internal const int MeasuredRounds = 200;
		internal const int SlotMinutes = 10;

		internal static readonly ScaleLevel[] All =
		[
			new ScaleLevel()
			{
				Name = "Low",
				Resources = 10,
				Pools = 5,
				Workflows = 1,
				Capabilities = 1,
				Capacities = 1,
				Jobs = 2,
				NodeCounts = [3],
			},
			new ScaleLevel()
			{
				Name = "Medium",
				Resources = 5000,
				Pools = 50,
				Workflows = 50,
				Capabilities = 10,
				Capacities = 5,
				Jobs = 1000,
				NodeCounts = [7, 8, 9],
			},
			new ScaleLevel()
			{
				Name = "High",
				Resources = 10000,
				Pools = 100,
				Workflows = 100,
				Capabilities = 20,
				Capacities = 10,
				Jobs = 2000,
				NodeCounts = [10, 11, 12, 13, 14, 15],
			},
		];

		public string Name { get; private set; } = String.Empty;

		public int Resources { get; private set; }

		public int Pools { get; private set; }

		public int Workflows { get; private set; }

		public int Capabilities { get; private set; }

		public int Capacities { get; private set; }

		public int Jobs { get; private set; }

		public int WorkflowJobs => Jobs / 2;

		public int[] NodeCounts { get; private set; } = [];

		internal bool IsCustom => Name == "Custom";

		internal static ScaleLevel Custom(IConfiguration configuration)
		{
			return new ScaleLevel()
			{
				Name = "Custom",
				Resources = Int32.Parse(ValueOrOne(configuration, "SCALE_RESOURCES")),
				Pools = Int32.Parse(ValueOrOne(configuration, "SCALE_POOLS")),
				Workflows = Int32.Parse(ValueOrOne(configuration, "SCALE_WORKFLOWS")),
				Jobs = Int32.Parse(ValueOrOne(configuration, "SCALE_JOBS")),
				Capabilities = Int32.Parse(ValueOrOne(configuration, "SCALE_CAPABILITIES")),
				Capacities = Int32.Parse(ValueOrOne(configuration, "SCALE_CAPACITIES")),
				NodeCounts = ValueOrOne(configuration, "SCALE_NODE_COUNTS").Split(',').Select(Int32.Parse).ToArray(),
			};
		}

		private static string ValueOrOne(IConfiguration configuration, string key)
		{
			string value = configuration[key] ?? String.Empty;
			return String.IsNullOrWhiteSpace(value) ? "1" : value;
		}
	}
}
