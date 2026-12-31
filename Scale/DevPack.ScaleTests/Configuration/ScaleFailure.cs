namespace DevPack.ScaleTests.Configuration
{
	/// <summary>
	/// Marks a failed benchmark operation when Plan returns an unusable result.
	/// </summary>
	internal sealed class ScaleFailure : Exception
	{
		private ScaleFailure(string message) : base(message)
		{
		}

		internal static void Require(bool condition, string message)
		{
			if (!condition)
			{
				throw new ScaleFailure(message);
			}
		}
	}
}