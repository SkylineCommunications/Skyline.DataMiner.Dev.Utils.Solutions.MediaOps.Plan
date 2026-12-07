namespace RT_MediaOps.Plan.RST.Capacities
{
	using System;
	using System.Linq;

	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.SDM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;

	using SLDataGateway.API.Querying;

	[TestClass]
	public sealed class CapacityPartialReaderTests
	{
		private static readonly Capacity[] Capacities =
		{
			new NumberCapacity { Name = "A", Units = "Mbps", RangeMin = 1, Decimals = 2 },
			new RangeCapacity { Name = "B" },
		};

		[TestMethod]
		public void SupportedFieldNames_ContainsEveryCapacityExposer()
		{
			var exposerNames = typeof(CapacityExposers).GetFields()
				.Select(x => x.GetValue(null))
				.OfType<FieldExposer>()
				.Select(x => x.fieldName)
				.ToList();

			CollectionAssert.AreEquivalent(exposerNames, CreateReader().SupportedFieldNames.ToList());
		}

		[TestMethod]
		public void ReadPartial_UnknownField_ThrowsBeforeReading()
		{
			var unknownField = new Exposer<Capacity, string>(x => x.Name, "Unknown");
			var reader = new ProjectionPartialReader<Capacity>(_ => throw new AssertFailedException("Read before validating."), (_, _) => throw new AssertFailedException("Read before validating."), CapacitiesRepository.PartialFields);

			Assert.ThrowsException<NotSupportedException>(() => reader.ReadPartial(new PartialQuery<Capacity>(new TRUEFilterElement<Capacity>().ToQuery()).Include(unknownField)));
			Assert.ThrowsException<NotSupportedException>(() => reader.ReadPartialPaged(new PartialQuery<Capacity>(new TRUEFilterElement<Capacity>().ToQuery()).Include(unknownField), 2));
		}

		[TestMethod]
		public void ReadPartial_EveryField_ReturnsValuesOfFullObjects()
		{
			var partialQuery = typeof(CapacityExposers).GetFields()
				.Select(x => x.GetValue(null))
				.OfType<FieldExposer>()
				.Aggregate<FieldExposer, IPartialQuery<Capacity>>(
					new PartialQuery<Capacity>(new TRUEFilterElement<Capacity>().ToQuery()),
					(query, field) => field switch
					{
						Exposer<Capacity, Guid> x => query.Include(x),
						Exposer<Capacity, string> x => query.Include(x),
						Exposer<Capacity, bool> x => query.Include(x),
						Exposer<Capacity, decimal> x => query.Include(x),
						Exposer<Capacity, int> x => query.Include(x),
						_ => throw new AssertFailedException($"Unexpected exposer type for {field.fieldName}."),
					});

			var partialObjects = CreateReader().ReadPartial(partialQuery).ToList();

			Assert.AreEqual(Capacities[0].Id, partialObjects[0].GetValue(CapacityExposers.Id));
			Assert.AreEqual("Mbps", partialObjects[0].GetValue(CapacityExposers.Units));
			Assert.IsTrue(partialObjects[0].GetValue(CapacityExposers.HasUnits));
			Assert.AreEqual(1m, partialObjects[0].GetValue(CapacityExposers.RangeMin));
			Assert.IsTrue(partialObjects[0].GetValue(CapacityExposers.HasRangeMin));
			Assert.IsFalse(partialObjects[0].GetValue(CapacityExposers.HasRangeMax));
			Assert.AreEqual(2, partialObjects[0].GetValue(CapacityExposers.Decimals));
			Assert.IsFalse(partialObjects[1].GetValue(CapacityExposers.HasUnits));
			Assert.AreEqual(0m, partialObjects[1].GetValue(CapacityExposers.RangeMin));
			Assert.IsFalse(partialObjects[1].GetValue(CapacityExposers.HasDecimals));
		}

		private static ProjectionPartialReader<Capacity> CreateReader()
		{
			return new ProjectionPartialReader<Capacity>(_ => Capacities, (_, _) => throw new NotSupportedException(), CapacitiesRepository.PartialFields);
		}
	}
}
