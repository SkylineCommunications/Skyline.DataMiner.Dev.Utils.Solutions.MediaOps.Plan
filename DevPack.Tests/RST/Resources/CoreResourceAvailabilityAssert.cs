namespace RT_MediaOps.Plan.RST.Resources
{
	using System;

	using Skyline.DataMiner.Net.ResourceManager.Objects.ResourceAvailability;

	using CoreResource = Skyline.DataMiner.Net.Messages.Resource;
	using CoreResourceMode = Skyline.DataMiner.Net.Messages.ResourceMode;

	internal static class CoreResourceAvailabilityAssert
	{
		/// <summary>
		/// Asserts that the CORE resource of a deprecated resource can no longer be booked from the deprecation onwards.
		/// The obsolete Unavailable mode is no longer used for this.
		/// </summary>
		public static void IsDeprecated(CoreResource coreResource, DateTimeOffset deprecatedAfter, DateTimeOffset deprecatedBefore)
		{
			Assert.IsNotNull(coreResource);
			Assert.AreEqual(CoreResourceMode.Available, coreResource.Mode, "Expected deprecation not to use the obsolete Unavailable mode.");

			var window = coreResource.AvailabilityWindow as BasicAvailabilityWindow;
			Assert.IsNotNull(window, "Expected the deprecated CORE resource to have an availability window.");
			Assert.AreEqual(DateTimeOffset.MinValue, window.AvailableFrom);
			Assert.IsNull(window.RollingWindowConfiguration);

			// Allow for the precision with which the Agent stores the time.
			Assert.IsTrue(
				window.AvailableUntil >= deprecatedAfter.AddSeconds(-1) && window.AvailableUntil <= deprecatedBefore.AddSeconds(1),
				$"Expected the availability window to end at the deprecation, between {deprecatedAfter:O} and {deprecatedBefore:O}, but it ends at {window.AvailableUntil:O}.");
		}

		/// <summary>
		/// Asserts that the CORE resource can be booked at any time.
		/// </summary>
		public static void IsAvailable(CoreResource coreResource)
		{
			Assert.IsNotNull(coreResource);
			Assert.AreEqual(CoreResourceMode.Available, coreResource.Mode);

			if (coreResource.AvailabilityWindow is BasicAvailabilityWindow window)
			{
				Assert.AreEqual(DateTimeOffset.MinValue, window.AvailableFrom, "Expected the availability window not to have a start.");
				Assert.AreEqual(DateTimeOffset.MaxValue, window.AvailableUntil, "Expected the availability window not to have an end.");
				Assert.IsNull(window.RollingWindowConfiguration, "Expected the availability window not to have a rolling window.");
			}
			else
			{
				Assert.IsNull(coreResource.AvailabilityWindow, "Expected the CORE resource not to have an availability window.");
			}
		}
	}
}
