namespace RT_MediaOps.Plan.RST.Capabilities
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.SDM;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;

	using SLDataGateway.API.Querying;
	using SLDataGateway.API.Types.Querying;

	[TestClass]
	public sealed class CapabilityPartialReaderTests
	{
		private static readonly Capability[] Capabilities =
		{
			new Capability { Name = "A" },
			new Capability { Name = "B" }.SetDiscretes(new[] { "X", "Y" }),
			new Capability { Name = "C" },
		};

		[TestMethod]
		public void SupportedFieldNames_ContainsEveryCapabilityExposer()
		{
			var exposerNames = typeof(CapabilityExposers).GetFields()
				.Select(x => x.GetValue(null))
				.OfType<FieldExposer>()
				.Select(x => x.fieldName)
				.ToList();

			CollectionAssert.AreEquivalent(exposerNames, CreateReader(out _).SupportedFieldNames.ToList());
		}

		[TestMethod]
		public void ReadPartial_UnknownField_ThrowsBeforeReading()
		{
			var unknownField = new Exposer<Capability, string>(x => x.Name, "Unknown");
			var reader = CreateReader(out var readCount);

			Assert.ThrowsException<NotSupportedException>(() => reader.ReadPartial(Select(CapabilityExposers.Id).Include(unknownField)));
			Assert.ThrowsException<NotSupportedException>(() => reader.ReadPartialPaged(Select(CapabilityExposers.Id).Include(unknownField), 2));
			Assert.AreEqual(0, readCount());
		}

		[TestMethod]
		public void ReadPartial_ExposerOfOtherType_ThrowsNotSupportedException()
		{
			var reader = CreateReader(out _);

			Assert.ThrowsException<NotSupportedException>(() => reader.GetFields(new FieldExposer[] { ResourceExposers.Name }));
			Assert.ThrowsException<NotSupportedException>(() => reader.GetFields(new FieldExposer[] { new Exposer<Capability, int>(x => x.Name.Length, CapabilityExposers.Name.fieldName) }));
		}

		[TestMethod]
		public void ReadPartial_KnownFieldWithOtherDelegate_ReadsTheSupportedValue()
		{
			var name = new Exposer<Capability, string>(x => "Not the name", CapabilityExposers.Name.fieldName);

			var partialObjects = CreateReader(out _).ReadPartial(new PartialQuery<Capability>(new TRUEFilterElement<Capability>().ToQuery()).Include(name)).ToList();

			CollectionAssert.AreEqual(Capabilities.Select(x => x.Name).ToList(), partialObjects.Select(x => x.GetValue(name)).ToList());
		}

		[TestMethod]
		public void ReadPartialPaged_SelectedFields_ReturnsValuesOfFullObjects()
		{
			var pages = CreateReader(out _).ReadPartialPaged(Select(CapabilityExposers.Id).Include(CapabilityExposers.Discretes), 2).ToList();
			var partialObjects = pages.SelectMany(x => x).ToList();

			CollectionAssert.AreEqual(Capabilities.Select(x => x.Id).ToList(), partialObjects.Select(x => x.GetValue(CapabilityExposers.Id)).ToList());
			CollectionAssert.AreEqual(Capabilities[1].Discretes.ToList(), partialObjects[1].GetValues(CapabilityExposers.Discretes).ToList());
			Assert.IsTrue(partialObjects.All(x => !x.HasField(CapabilityExposers.Name)));
		}

		private static IPartialQuery<Capability> Select<TField>(Exposer<Capability, TField> field)
		{
			return new PartialQuery<Capability>(new TRUEFilterElement<Capability>().ToQuery()).Include(field);
		}

		private static ProjectionPartialReader<Capability> CreateReader(out Func<int> readCount)
		{
			var count = 0;
			readCount = () => count;

			return new ProjectionPartialReader<Capability>(
				_ =>
				{
					count++;
					return Capabilities;
				},
				(_, pageSize) =>
				{
					count++;
					return Capabilities.Select((x, i) => (x, i)).GroupBy(x => x.i / pageSize).Select(g => (IPagedResult<Capability>)new Skyline.DataMiner.Solutions.MediaOps.Plan.API.PagedResult<Capability>(g.Select(x => x.x).ToList(), g.Key, pageSize, (g.Key + 1) * pageSize < Capabilities.Length)).ToList();
				},
				CapabilitiesRepository.PartialFields);
		}
	}
}
