namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.SDM;

	using SLDataGateway.API.Querying;
	using SLDataGateway.API.Types.Querying;

	/// <summary>
	/// Implements <see cref="IPartialReadableRepository{T}"/> and <see cref="IPartialPageableRepository{T}"/> for API
	/// objects whose storage can't read a subset of fields (e.g. profile parameters). The objects are read in full and
	/// the selected fields are projected from them, so callers can use the same API for every repository. Like the DOM
	/// partial readers, only the supported fields can be selected; other fields throw a <see cref="NotSupportedException"/>.
	/// </summary>
	/// <typeparam name="T">The type of the API object.</typeparam>
	internal sealed class ProjectionPartialReader<T>
		where T : ApiObject
	{
		private readonly Func<IQuery<T>, IEnumerable<T>> read;
		private readonly Func<IQuery<T>, int, IEnumerable<IPagedResult<T>>> readPaged;
		private readonly IReadOnlyDictionary<string, ProjectedField> fields;

		/// <param name="read">Reads the full objects.</param>
		/// <param name="readPaged">Reads the full objects in pages.</param>
		/// <param name="supportedFields">The fields that can be selected.</param>
		public ProjectionPartialReader(Func<IQuery<T>, IEnumerable<T>> read, Func<IQuery<T>, int, IEnumerable<IPagedResult<T>>> readPaged, IEnumerable<ProjectedField> supportedFields)
		{
			this.read = read ?? throw new ArgumentNullException(nameof(read));
			this.readPaged = readPaged ?? throw new ArgumentNullException(nameof(readPaged));

			if (supportedFields == null)
			{
				throw new ArgumentNullException(nameof(supportedFields));
			}

			fields = supportedFields.ToDictionary(x => x.FieldName);
		}

		/// <summary>
		/// Gets the names of the fields that can be selected.
		/// </summary>
		public IReadOnlyCollection<string> SupportedFieldNames => fields.Keys.ToList();

		/// <exception cref="NotSupportedException">Thrown when one of the selected fields isn't supported.</exception>
		public IEnumerable<PartialObject<T>> ReadPartial(IPartialQuery<T> partialQuery)
		{
			var (query, selected) = Deconstruct(partialQuery);

			return read(query).Select(x => Project(x, selected));
		}

		/// <exception cref="NotSupportedException">Thrown when one of the selected fields isn't supported.</exception>
		public IEnumerable<IPagedResult<PartialObject<T>>> ReadPartialPaged(IPartialQuery<T> partialQuery, int pageSize)
		{
			var (query, selected) = Deconstruct(partialQuery);

			return ProjectPages(readPaged(query, pageSize), selected, pageSize);
		}

		/// <summary>
		/// Gets the supported fields for the selected exposers.
		/// </summary>
		/// <exception cref="NotSupportedException">Thrown when one of the exposers isn't supported.</exception>
		internal IReadOnlyList<(FieldExposer Exposer, ProjectedField Field)> GetFields(IEnumerable<FieldExposer> exposers)
		{
			if (exposers == null)
			{
				throw new ArgumentNullException(nameof(exposers));
			}

			// Partial objects look up values by exposer instance, so the instances themselves are de-duplicated.
			var seen = new HashSet<FieldExposer>();
			var selected = new List<(FieldExposer, ProjectedField)>();

			foreach (var exposer in exposers)
			{
				if (exposer == null || !seen.Add(exposer))
				{
					continue;
				}

				if (exposer.FilterType != typeof(T) || exposer.fieldName == null || !fields.TryGetValue(exposer.fieldName, out var field) || !field.ExposerType.IsInstanceOfType(exposer))
				{
					throw new NotSupportedException($"Field '{exposer.fieldName}' can't be read partially. Supported fields: {String.Join(", ", fields.Keys)}.");
				}

				selected.Add((exposer, field));
			}

			return selected;
		}

		/// <summary>
		/// Creates a partial object with the values the selected fields have on the object.
		/// </summary>
		internal static PartialObject<T> Project(T obj, IReadOnlyCollection<(FieldExposer Exposer, ProjectedField Field)> selected)
		{
			if (obj == null)
			{
				throw new ArgumentNullException(nameof(obj));
			}

			var builder = PartialObject<T>.CreateBuilder();

			foreach (var (exposer, field) in selected)
			{
				field.Include(builder, exposer, obj);
			}

			return builder.Build();
		}

		private (IQuery<T> Query, IReadOnlyList<(FieldExposer Exposer, ProjectedField Field)> Fields) Deconstruct(IPartialQuery<T> partialQuery)
		{
			if (partialQuery == null)
			{
				throw new ArgumentNullException(nameof(partialQuery));
			}

			if (partialQuery.Query?.Filter == null)
			{
				throw new ArgumentException("The query and its filter can't be null.", nameof(partialQuery));
			}

			var exposers = partialQuery.Fields?.Where(x => x != null).Select(x => x.Exposer).Where(x => x != null).ToList();
			if (exposers == null || exposers.Count == 0)
			{
				throw new ArgumentException("At least one field must be selected.", nameof(partialQuery));
			}

			return (partialQuery.Query, GetFields(exposers));
		}

		private static IEnumerable<IPagedResult<PartialObject<T>>> ProjectPages(IEnumerable<IPagedResult<T>> pages, IReadOnlyList<(FieldExposer Exposer, ProjectedField Field)> selected, int pageSize)
		{
			foreach (var page in pages)
			{
				yield return new PagedResult<PartialObject<T>>(page.Select(x => Project(x, selected)).ToList(), page.PageNumber, pageSize, page.HasNextPage);
			}
		}

		/// <summary>
		/// Describes a field that can be selected and how its value is read from the full object. The value is read with
		/// this function instead of the selected exposer's delegate, so exposers without a delegate can be selected as well.
		/// </summary>
		internal sealed class ProjectedField
		{
			private readonly Action<PartialObject<T>.Builder, FieldExposer, T> include;

			private ProjectedField(string fieldName, Type exposerType, Action<PartialObject<T>.Builder, FieldExposer, T> include)
			{
				FieldName = fieldName ?? throw new ArgumentNullException(nameof(fieldName));
				ExposerType = exposerType;
				this.include = include;
			}

			public string FieldName { get; }

			/// <summary>
			/// Gets the type the selected exposer must have, so the value can be included with the exposer's field type.
			/// </summary>
			public Type ExposerType { get; }

			public static ProjectedField Scalar<TField>(Exposer<T, TField> exposer, Func<T, TField> read)
			{
				if (exposer == null)
				{
					throw new ArgumentNullException(nameof(exposer));
				}

				if (read == null)
				{
					throw new ArgumentNullException(nameof(read));
				}

				return new ProjectedField(
					exposer.fieldName,
					typeof(Exposer<T, TField>),
					(builder, selected, obj) => builder.Include((Exposer<T, TField>)selected, read(obj)));
			}

			public static ProjectedField Collection<TField>(DynamicListExposer<T, TField> exposer, Func<T, IEnumerable<TField>> read)
			{
				if (exposer == null)
				{
					throw new ArgumentNullException(nameof(exposer));
				}

				if (read == null)
				{
					throw new ArgumentNullException(nameof(read));
				}

				return new ProjectedField(
					exposer.fieldName,
					typeof(DynamicListExposer<T, TField>),
					(builder, selected, obj) => builder.Include((DynamicListExposer<T, TField>)selected, (read(obj) ?? Enumerable.Empty<TField>()).ToList()));
			}

			public void Include(PartialObject<T>.Builder builder, FieldExposer exposer, T obj)
			{
				include(builder, exposer, obj);
			}
		}
	}
}
