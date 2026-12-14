namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	/// <summary>Represents resources whose linked element is paused, stopped, in error or no longer exists.</summary>
	public sealed class ResourceElementUnavailableJobValidationError : JobValidationError
	{
		/// <summary>The error code.</summary>
		public const string ErrorCode = "J106";

		/// <summary>Initializes a new instance of the <see cref="ResourceElementUnavailableJobValidationError"/> class.</summary>
		/// <param name="message">The message that lists the affected resources.</param>
		public ResourceElementUnavailableJobValidationError(string message)
			: base(ErrorCode, message)
		{
		}
	}
}
