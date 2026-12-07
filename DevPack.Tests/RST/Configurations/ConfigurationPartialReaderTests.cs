namespace RT_MediaOps.Plan.RST.Configurations
{
	using System;
	using System.Linq;

	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.SDM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;

	using SLDataGateway.API.Querying;

	[TestClass]
	public sealed class ConfigurationPartialReaderTests
	{
		private static readonly Configuration[] Configurations =
		{
			new DiscreteTextConfiguration { Name = "Text" }.AddDiscrete(new TextDiscrete("A", "A")).AddDiscrete(new TextDiscrete("B", "B")),
			new DiscreteNumberConfiguration { Name = "Number" }.AddDiscrete(new NumberDiscrete(1, "One")),
			new TextConfiguration { Name = "Other" },
		};

		[TestMethod]
		public void SupportedFieldNames_ContainsEveryConfigurationExposer()
		{
			var exposerNames = new[] { typeof(ConfigurationExposers), typeof(DiscreteTextConfigurationExposers), typeof(DiscreteNumberConfigurationExposers) }
				.SelectMany(x => x.GetFields())
				.Select(x => x.GetValue(null))
				.OfType<FieldExposer>()
				.Select(x => x.fieldName)
				.ToList();

			CollectionAssert.AreEquivalent(exposerNames, CreateReader().SupportedFieldNames.ToList());
		}

		[TestMethod]
		public void ReadPartial_UnknownField_ThrowsBeforeReading()
		{
			var unknownField = new Exposer<Configuration, string>(x => x.Name, "Unknown");
			var reader = new ProjectionPartialReader<Configuration>(_ => throw new AssertFailedException("Read before validating."), (_, _) => throw new AssertFailedException("Read before validating."), ConfigurationsRepository.PartialFields);

			Assert.ThrowsException<NotSupportedException>(() => reader.ReadPartial(new PartialQuery<Configuration>(new TRUEFilterElement<Configuration>().ToQuery()).Include(unknownField)));
			Assert.ThrowsException<NotSupportedException>(() => reader.ReadPartialPaged(new PartialQuery<Configuration>(new TRUEFilterElement<Configuration>().ToQuery()).Include(unknownField), 2));
		}

		[TestMethod]
		public void ReadPartial_Discretes_ReturnsValuesOfFullObjects()
		{
			var partialQuery = new PartialQuery<Configuration>(new TRUEFilterElement<Configuration>().ToQuery())
				.Include(DiscreteTextConfigurationExposers.Discretes)
				.Include(DiscreteNumberConfigurationExposers.Discretes);

			var partialObjects = CreateReader().ReadPartial(partialQuery).ToList();

			CollectionAssert.AreEqual(new[] { "A", "B" }, partialObjects[0].GetValues(DiscreteTextConfigurationExposers.Discretes).ToList());
			CollectionAssert.AreEqual(new[] { 1m }, partialObjects[1].GetValues(DiscreteNumberConfigurationExposers.Discretes).ToList());
			Assert.AreEqual(0, partialObjects[2].GetValues(DiscreteTextConfigurationExposers.Discretes).Count());
			Assert.AreEqual(0, partialObjects[2].GetValues(DiscreteNumberConfigurationExposers.Discretes).Count());
		}

		private static ProjectionPartialReader<Configuration> CreateReader()
		{
			return new ProjectionPartialReader<Configuration>(_ => Configurations, (_, _) => throw new NotSupportedException(), ConfigurationsRepository.PartialFields);
		}
	}
}
