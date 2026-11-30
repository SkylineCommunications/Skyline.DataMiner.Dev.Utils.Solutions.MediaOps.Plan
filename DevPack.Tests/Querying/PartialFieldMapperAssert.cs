namespace RT_MediaOps.Plan.Querying
{
	using System;
	using System.Collections.Generic;
	using System.Linq;
	using System.Reflection;

	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;

	/// <summary>
	/// Contains shared assertions to validate the field mappers used by partial reads.
	/// </summary>
	internal static class PartialFieldMapperAssert
	{
		/// <summary>
		/// Asserts that the mapper supports exactly the public exposers of the specified exposer types, including those of
		/// their nested types, and that each of them can be selected on its own.
		/// </summary>
		public static void SupportsEveryPublicExposer<T, TContext>(DomPartialFieldMapper<T, TContext> mapper, params Type[] exposerTypes)
			where T : ApiObject
			where TContext : DomPartialReadContext
		{
			var publicExposers = exposerTypes.SelectMany(GetPublicExposers).ToList();

			CollectionAssert.AreEquivalent(publicExposers.Select(x => x.fieldName).ToList(), mapper.SupportedFieldNames.ToList());

			foreach (var exposer in publicExposers)
			{
				mapper.CreateSelectedFields(new[] { exposer });
			}
		}

		private static IEnumerable<FieldExposer> GetPublicExposers(Type type)
		{
			var exposers = type.GetFields(BindingFlags.Public | BindingFlags.Static)
				.Where(x => typeof(FieldExposer).IsAssignableFrom(x.FieldType))
				.Select(x => (FieldExposer)x.GetValue(null));

			return exposers.Concat(type.GetNestedTypes(BindingFlags.Public).SelectMany(GetPublicExposers));
		}
	}
}
