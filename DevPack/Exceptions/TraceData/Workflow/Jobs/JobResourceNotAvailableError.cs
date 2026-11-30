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
		/// Gets the IDs of the jobs that already use the resource during the requested time range.
		/// Bookings of the resource that do not belong to a job are not included.
		/// The collection is empty when the conflicting bookings could not be identified.
		/// </summary>
		public IReadOnlyCollection<Guid> ConflictingJobIds { get; internal set; } = new List<Guid>();
	}
}
