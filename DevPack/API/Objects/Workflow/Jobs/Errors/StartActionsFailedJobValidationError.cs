namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	/// <summary>
	/// Represents a failure of the start actions of the job's reservation, for example because the element of a resource
	/// was not active when the job had to start. The job is not started.
	/// </summary>
	/// <remarks>
	/// A job update keeps this error. <see cref="JobValidationResult.SyncToJob"/> removes it once every resource of the job
	/// is available again, and the transition of the job to running removes it as well.
	/// </remarks>
	public sealed class StartActionsFailedJobValidationError : JobValidationError
	{
		/// <summary>The error code.</summary>
		public const string ErrorCode = "J107";

		/// <summary>Initializes a new instance of the <see cref="StartActionsFailedJobValidationError"/> class.</summary>
		/// <param name="message">The message that describes why the start actions failed.</param>
		public StartActionsFailedJobValidationError(string message)
			: base(ErrorCode, message)
		{
		}
	}
}
