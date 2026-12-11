namespace Skyline.DataMiner.Solutions.MediaOps.Plan.UnitTesting.Connection
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	/// <summary>
	/// The round-trips to DataMiner of one operation, as measured by <see cref="RoundTripCountingConnection.Measure"/>.
	/// </summary>
	public sealed class RoundTripMeasurement
	{
		internal RoundTripMeasurement(int roundTrips, int messages, TimeSpan estimatedDuration, IReadOnlyList<KeyValuePair<string, int>> messagesByKind)
		{
			RoundTrips = roundTrips;
			Messages = messages;
			EstimatedDuration = estimatedDuration;
			MessagesByKind = messagesByKind ?? throw new ArgumentNullException(nameof(messagesByKind));
		}

		/// <summary>
		/// Gets the number of round-trips.
		/// </summary>
		public int RoundTrips { get; }

		/// <summary>
		/// Gets the number of messages.
		/// </summary>
		public int Messages { get; }

		/// <summary>
		/// Gets the time the round-trips take at the latency of the connection when they are sent one after the other.
		/// </summary>
		public TimeSpan EstimatedDuration { get; }

		/// <summary>
		/// Gets the number of messages per kind, ordered from the most frequent kind.
		/// </summary>
		public IReadOnlyList<KeyValuePair<string, int>> MessagesByKind { get; }

		/// <summary>
		/// Returns the counts and the messages per kind, one kind per line.
		/// </summary>
		/// <returns>The description of the measurement.</returns>
		public override string ToString()
		{
			var kinds = MessagesByKind.Select(x => $"    {x.Value,5} x {x.Key}");
			return $"{RoundTrips} round-trips, {Messages} messages, ~{EstimatedDuration.TotalSeconds:0.0} s estimated{Environment.NewLine}{String.Join(Environment.NewLine, kinds)}";
		}
	}
}
