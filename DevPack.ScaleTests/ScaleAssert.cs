namespace RT_MediaOps.Plan.Scale
{
	using Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Connection;

	/// <summary>
	/// Asserts that the round-trips of an operation don't grow with the amount of data.
	/// </summary>
	internal static class ScaleAssert
	{
		/// <summary>
		/// The latency of one round-trip on a DataMiner as a Service system with cloud storage, measured on
		/// mediaopsgeotestweu: POST resource-pools/parent-pools took 1 964 ms for 1 pool (7 round-trips) and 23 523 ms for
		/// 100 pools (106 round-trips). The real cost can be higher: GET resource-pools did not finish within 30 s for 100
		/// pools (103 round-trips), so the estimates are a lower bound.
		/// </summary>
		internal static readonly TimeSpan CloudLatencyPerRoundTrip = TimeSpan.FromMilliseconds(230);

		/// <summary>
		/// The time after which dataminer.services cuts an HTTP call, such as a call of a user-defined API from a
		/// low-code or web app, with HTTP 504.
		/// </summary>
		internal static readonly TimeSpan GatewayTimeout = TimeSpan.FromSeconds(30);

		/// <summary>
		/// Fails when the operation makes more round-trips for the large data set than for the small one. Both data sets
		/// must fit in a single page of a paged read, so an operation that scales makes as many round-trips for both.
		/// </summary>
		/// <param name="operation">The name of the operation, such as the route.</param>
		/// <param name="small">The round-trips for the small data set.</param>
		/// <param name="smallCount">The number of items in the small data set.</param>
		/// <param name="large">The round-trips for the large data set.</param>
		/// <param name="largeCount">The number of items in the large data set.</param>
		/// <param name="items">What the items are, in plural, for example "pools".</param>
		internal static void RoundTripsDoNotGrow(string operation, RoundTripMeasurement small, int smallCount, RoundTripMeasurement large, int largeCount, string items)
		{
			var report = $"{operation}{Environment.NewLine}" +
				$"  {smallCount} {items}: {small}{Environment.NewLine}" +
				$"  {largeCount} {items}: {large}";
			Console.WriteLine(report);

			if (large.RoundTrips <= small.RoundTrips)
			{
				return;
			}

			var perItem = (large.RoundTrips - small.RoundTrips) / (double)(largeCount - smallCount);
			var fixedRoundTrips = small.RoundTrips - (perItem * smallCount);
			var gatewayRoundTrips = GatewayTimeout.TotalMilliseconds / CloudLatencyPerRoundTrip.TotalMilliseconds;
			var maxItems = Math.Max(0, (int)Math.Floor((gatewayRoundTrips - fixedRoundTrips) / perItem));

			Assert.Fail(
				$"{operation} makes {perItem:0.##} extra round-trip(s) per item ({items}). " +
				$"At {CloudLatencyPerRoundTrip.TotalMilliseconds:0} ms per round-trip, it takes longer than the {GatewayTimeout.TotalSeconds:0} s " +
				$"dataminer.services limit from about {maxItems} {items}.{Environment.NewLine}{report}");
		}
	}
}
