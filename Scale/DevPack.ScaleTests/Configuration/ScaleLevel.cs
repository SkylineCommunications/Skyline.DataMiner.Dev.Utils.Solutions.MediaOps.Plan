namespace DevPack.ScaleTests.Configuration
{
	/// <summary>
	/// Defines the cumulative workload and how often to measure it.
	/// </summary>
	internal sealed class ScaleLevel
	{
		internal const int WarmupRounds = 10;
		internal const int MeasuredRounds = 200;
		internal const int SlotMinutes = 10;

		internal static readonly ScaleLevel[] All =
		[
			new ScaleLevel()
			{
				Name = "Low",
				Resources = 100,
				Pools = 5,
				Workflows = 5,
				Capabilities = 5,
				Capacities = 5,
				Jobs = 10,
				NodesPerNewJob = [3],
			},
			new ScaleLevel()
			{
				Name = "Medium",
				Resources = 1000,
				Pools = 8,
				Workflows = 25,
				Capabilities = 10,
				Capacities = 5,
				Jobs = 50,
				NodesPerNewJob = [7, 8],
			},
			new ScaleLevel()
			{
				Name = "High",
				Resources = 2000,
				Pools = 10,
				Workflows = 100,
				Capabilities = 20,
				Capacities = 10,
				Jobs = 100,
				NodesPerNewJob = [15],
			},
		];

		public string Name { get; private set; } = String.Empty;

		public int Resources { get; private set; }

		public int Pools { get; private set; }

		public int Workflows { get; private set; }

		public int Capabilities { get; private set; }

		public int Capacities { get; private set; }

		public int Jobs { get; private set; }

		public int[] NodesPerNewJob { get; private set; } = [];
	}
}