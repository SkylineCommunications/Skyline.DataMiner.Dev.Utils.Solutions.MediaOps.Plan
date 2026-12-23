namespace Skyline.DataMiner.Solutions.MediaOps.Plan.Extensions
{
	using System;
	using System.Collections.Generic;
	using System.Threading;

	internal static class ExceptionExtensions
	{
		// Matched by name, because the core package has no reference to SLManagedAutomation.
		private static readonly HashSet<string> ScriptTerminationExceptionNames = new HashSet<string>
		{
			"Skyline.DataMiner.Automation.InteractiveUserDetachedException",
			"Skyline.DataMiner.Automation.ScriptAbortException",
			"Skyline.DataMiner.Automation.ScriptForceAbortException",
			"Skyline.DataMiner.Automation.ScriptTimeoutException",
		};

		/// <summary>
		/// Determines whether the exception ends the Automation script that is calling the API. Such an exception must reach
		/// the script and can't be handled as the failure of a single item.
		/// </summary>
		internal static bool IsScriptTermination(this Exception exception)
		{
			if (exception is ThreadAbortException)
			{
				return true;
			}

			for (var type = exception?.GetType(); type != null; type = type.BaseType)
			{
				if (ScriptTerminationExceptionNames.Contains(type.FullName))
				{
					return true;
				}
			}

			return false;
		}
	}
}