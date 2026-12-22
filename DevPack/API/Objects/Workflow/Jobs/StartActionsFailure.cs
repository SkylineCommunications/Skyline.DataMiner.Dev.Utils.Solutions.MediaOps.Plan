namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;

	/// <summary>
	/// Describes why the start actions of a job's reservation failed, as reported by the DataMiner Resource Manager.
	/// </summary>
	public sealed class StartActionsFailure
	{
		/// <summary>Initializes a new instance of the <see cref="StartActionsFailure"/> class.</summary>
		/// <param name="reason">The reason of the failure, for example <c>ResourceElementNotActive</c>.</param>
		/// <param name="coreResourceId">The ID of the core resource that caused the failure, or <see cref="Guid.Empty"/> when the failure is not linked to a resource.</param>
		/// <param name="resourceName">The name of that resource, used when it is not a resource of the job.</param>
		/// <param name="details">Additional details, such as the exception that was thrown.</param>
		/// <exception cref="ArgumentException">Thrown when <paramref name="reason"/> is <see langword="null"/> or whitespace.</exception>
		public StartActionsFailure(string reason, Guid coreResourceId = default, string resourceName = null, string details = null)
		{
			if (String.IsNullOrWhiteSpace(reason))
			{
				throw new ArgumentException("The reason cannot be null or whitespace.", nameof(reason));
			}

			Reason = reason;
			CoreResourceId = coreResourceId;
			ResourceName = resourceName;
			Details = details;
		}

		/// <summary>Gets the reason of the failure.</summary>
		public string Reason { get; }

		/// <summary>Gets the ID of the core resource that caused the failure, or <see cref="Guid.Empty"/> when the failure is not linked to a resource.</summary>
		public Guid CoreResourceId { get; }

		/// <summary>Gets the name of the resource that caused the failure, if known.</summary>
		public string ResourceName { get; }

		/// <summary>Gets additional details about the failure, if any.</summary>
		public string Details { get; }
	}
}
