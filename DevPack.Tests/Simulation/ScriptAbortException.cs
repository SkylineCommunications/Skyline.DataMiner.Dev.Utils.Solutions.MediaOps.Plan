namespace Skyline.DataMiner.Automation
{
	using System;

	/// <summary>
	/// Stands in for the exception that ends an aborted script. The real one is in SLManagedAutomation, which can't be
	/// loaded by the test host. The DevPack recognizes the exception by its full name.
	/// </summary>
	internal sealed class ScriptAbortException : Exception
	{
	}
}