namespace Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions
{
	using System;
	using System.Collections.Generic;

	/// <summary>
	/// Represents an error indicating that a specific resource required for a job operation is not available.
	/// </summary>
	public class JobResourceNotAvailableError : JobResourceError
	{
		/// <summary>
		/// Gets the IDs of identified jobs that conflict with the resource usage during the requested time range.
		/// Bookings of the resource that do not belong to a job are not included.
		/// The collection may be incomplete or empty when conflicting bookings cannot be identified.
		/// </summary>
		public IReadOnlyCollection<Guid> ConflictingJobIds { get; internal set; } = new List<Guid>();
	}
}
