namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Apps.ManagerStore.Select;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.Sections;
	using Skyline.DataMiner.SDM;

	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;

	/// <summary>
	/// Base for the <see cref="IDomPartialFieldMapper{T}"/> implementations. Derived mappers only declare which fields
	/// can be selected and how they are read from a <typeparamref name="TContext"/>; this class validates the selected
	/// fields, creates the DOM field selection and converts the partial DOM instances in batches.
	/// </summary>
	/// <typeparam name="T">The type of the API object.</typeparam>
	/// <typeparam name="TContext">The type that holds what is known about one DOM instance during a partial read.</typeparam>
	internal abstract class DomPartialFieldMapper<T, TContext> : IDomPartialFieldMapper<T>
		where T : ApiObject
		where TContext : DomPartialReadContext
	{
		private readonly string domInstanceName;

		/// <param name="domInstanceName">The name of the DOM instance the object is stored in, as used in error messages (e.g. "job").</param>
		protected DomPartialFieldMapper(string domInstanceName)
		{
			this.domInstanceName = domInstanceName ?? throw new ArgumentNullException(nameof(domInstanceName));
		}

		/// <summary>
		/// Gets the names of the fields that can be selected.
		/// </summary>
		public IReadOnlyCollection<string> SupportedFieldNames => Fields.Keys.ToList();

		/// <summary>
		/// Gets the fields that can be selected, by the field name of their exposer.
		/// </summary>
		protected abstract IReadOnlyDictionary<string, PartialField> Fields { get; }

		/// <summary>
		/// Gets the DOM fields that are selected regardless of the selected fields.
		/// </summary>
		protected virtual IEnumerable<FieldDescriptorID> AlwaysSelectedDescriptors => Enumerable.Empty<FieldDescriptorID>();

		/// <summary>
		/// Creates the DOM field selection needed to read the specified fields.
		/// </summary>
		/// <exception cref="NotSupportedException">Thrown when one of the fields can't be read partially.</exception>
		public SelectedFields<DomInstance> CreateSelectedFields(IEnumerable<FieldExposer> fields)
		{
			if (fields == null)
			{
				throw new ArgumentNullException(nameof(fields));
			}

			var selectedFields = new SelectedFields<DomInstance>();
			var descriptorIds = new HashSet<Guid>();
			var selectsStatus = false;

			foreach (var descriptor in AlwaysSelectedDescriptors.Where(x => descriptorIds.Add(x.Id)))
			{
				selectedFields.Add(descriptor);
			}

			foreach (var field in GetFields(fields).Select(x => x.Field))
			{
				selectsStatus |= field.SelectsStatus;

				foreach (var descriptor in field.Descriptors.Where(x => descriptorIds.Add(x.Id)))
				{
					selectedFields.Add(descriptor);
				}
			}

			if (selectsStatus || descriptorIds.Count == 0)
			{
				// Also selected when the fields are read elsewhere (e.g. only the ID), so the read never selects no fields at all.
				selectedFields.Add(DomInstanceExposers.StatusId);
			}

			return selectedFields;
		}

		/// <summary>
		/// Converts a batch of partial DOM instances into partial objects containing the specified fields. Data stored
		/// outside the DOM instances is read once for the whole batch.
		/// </summary>
		/// <param name="planApi">The API used to read data stored outside the DOM instances. Only required when such fields are selected.</param>
		/// <param name="domPartialObjects">The partial DOM instances, read with <see cref="CreateSelectedFields"/>.</param>
		/// <param name="fields">The fields to return.</param>
		/// <exception cref="NotSupportedException">Thrown when one of the fields can't be read partially.</exception>
		public IReadOnlyList<PartialObject<T>> CreatePartialObjects(MediaOpsPlanApi planApi, IEnumerable<DomPartialObject> domPartialObjects, IEnumerable<FieldExposer> fields)
		{
			if (domPartialObjects == null)
			{
				throw new ArgumentNullException(nameof(domPartialObjects));
			}

			if (fields == null)
			{
				throw new ArgumentNullException(nameof(fields));
			}

			var selected = GetFields(fields).ToList();
			var contexts = domPartialObjects
				.Select(CreateContext)
				.Where(IsReturned)
				.ToList();

			if (contexts.Count == 0)
			{
				return Array.Empty<PartialObject<T>>();
			}

			LoadFullInstancesWhereNeeded(planApi, contexts, selected.Select(x => x.Field).ToList());
			if (contexts.Count == 0)
			{
				return Array.Empty<PartialObject<T>>();
			}

			foreach (var load in selected.Select(x => x.Field.Load).Where(x => x != null).Distinct())
			{
				load(() => RequireApi(planApi), contexts);
			}

			return contexts
				.Select(context =>
				{
					var builder = PartialObject<T>.CreateBuilder();
					foreach (var (exposer, field) in selected)
					{
						field.Include(builder, exposer, context);
					}

					return builder.Build();
				})
				.ToList();
		}

		/// <summary>
		/// Creates the context of one partial DOM instance.
		/// </summary>
		protected abstract TContext CreateContext(DomPartialObject domPartialObject);

		/// <summary>
		/// Gets whether the object is returned, so objects a full read skips can be skipped as well.
		/// </summary>
		protected virtual bool IsReturned(TContext context)
		{
			return true;
		}

		/// <summary>
		/// Reads the full DOM instances of the specified contexts, for the fields whose sections can't be combined.
		/// Must be overridden when a field uses <see cref="PartialField.WithCanCombineSections"/>.
		/// </summary>
		/// <returns>The contexts whose full DOM instance was read. The others were deleted after the partial read and are omitted.</returns>
		protected virtual IReadOnlyCollection<TContext> LoadFullInstances(MediaOpsPlanApi planApi, IReadOnlyList<TContext> contexts)
		{
			throw new NotSupportedException($"Reading the full {domInstanceName} DOM instances isn't supported.");
		}

		protected static string ReadString(DomPartialObject partialObject, FieldDescriptorID descriptor)
		{
			return partialObject.TryGetValue<string>(descriptor, out var value) ? value : null;
		}

		protected static Guid ReadGuid(DomPartialObject partialObject, FieldDescriptorID descriptor)
		{
			return partialObject.TryGetValue<Guid>(descriptor, out var value) ? value : Guid.Empty;
		}

		private void LoadFullInstancesWhereNeeded(MediaOpsPlanApi planApi, List<TContext> contexts, IReadOnlyCollection<PartialField> fields)
		{
			var checks = fields.Where(x => x.CanCombineSections != null).Select(x => x.CanCombineSections).ToList();
			if (checks.Count == 0)
			{
				return;
			}

			var toRead = contexts.Where(context => checks.Any(canCombine => !canCombine(context))).ToList();
			if (toRead.Count == 0)
			{
				return;
			}

			if (planApi == null)
			{
				throw new InvalidOperationException($"The selected fields require reading the full {domInstanceName} DOM instance.");
			}

			var loaded = new HashSet<TContext>(LoadFullInstances(planApi, toRead));
			var deleted = new HashSet<TContext>(toRead.Where(x => !loaded.Contains(x)));
			if (deleted.Count > 0)
			{
				// Their selected values can't be combined, so they are skipped like a full read would.
				contexts.RemoveAll(deleted.Contains);
			}
		}

		private MediaOpsPlanApi RequireApi(MediaOpsPlanApi planApi)
		{
			return planApi ?? throw new InvalidOperationException($"The selected fields require data that is stored outside the {domInstanceName} DOM instance.");
		}

		private IEnumerable<(FieldExposer Exposer, PartialField Field)> GetFields(IEnumerable<FieldExposer> fields)
		{
			// Partial objects look up values by exposer instance, so the instances themselves are de-duplicated.
			var seen = new HashSet<FieldExposer>();

			foreach (var exposer in fields)
			{
				if (exposer == null || !seen.Add(exposer))
				{
					continue;
				}

				if (exposer.FilterType != typeof(T) || !Fields.TryGetValue(exposer.fieldName, out var field) || !field.ExposerType.IsInstanceOfType(exposer))
				{
					throw new NotSupportedException($"Field '{exposer.fieldName}' can't be read partially. Supported fields: {String.Join(", ", Fields.Keys)}.");
				}

				yield return (exposer, field);
			}
		}

		/// <summary>
		/// Describes how one field is read: the DOM fields it needs and how its value is created from the context.
		/// </summary>
		internal sealed class PartialField
		{
			private readonly Action<PartialObject<T>.Builder, FieldExposer, TContext> include;

			private PartialField(Type exposerType, Action<PartialObject<T>.Builder, FieldExposer, TContext> include, FieldDescriptorID[] descriptors)
			{
				ExposerType = exposerType;
				this.include = include;
				Descriptors = descriptors ?? Array.Empty<FieldDescriptorID>();
			}

			/// <summary>
			/// Gets the type the selected exposer must have, so the value can be included with the exposer's field type.
			/// </summary>
			public Type ExposerType { get; }

			public IReadOnlyCollection<FieldDescriptorID> Descriptors { get; }

			public bool SelectsStatus { get; private set; }

			/// <summary>
			/// Gets a check whether the values of the sections that occur multiple times can be combined per section.
			/// When it fails for an object, the field is read from the full DOM instance.
			/// </summary>
			public Func<TContext, bool> CanCombineSections { get; private set; }

			/// <summary>
			/// Gets the action that reads the data stored outside the DOM instances once per batch. Fields that share the
			/// same action only trigger it once. The action gets the API through a getter that throws when no API is available.
			/// </summary>
			public Action<Func<MediaOpsPlanApi>, IReadOnlyList<TContext>> Load { get; private set; }

			public static PartialField Scalar<TField>(Func<TContext, TField> read, params FieldDescriptorID[] descriptors)
			{
				return new PartialField(
					typeof(Exposer<T, TField>),
					(builder, exposer, context) => builder.Include((Exposer<T, TField>)exposer, read(context)),
					descriptors);
			}

			public static PartialField Single<TField>(Func<DomPartialObject, TField> read, params FieldDescriptorID[] descriptors)
			{
				return Scalar(x => read(x.PartialObject), descriptors);
			}

			public static PartialField ForString(FieldDescriptorID descriptor)
			{
				return Single(x => ReadString(x, descriptor), descriptor);
			}

			public static PartialField ForGuid(FieldDescriptorID descriptor)
			{
				return Single(x => ReadGuid(x, descriptor), descriptor);
			}

			public static PartialField Collection<TField>(Func<TContext, IEnumerable<TField>> read, params FieldDescriptorID[] descriptors)
			{
				return new PartialField(
					typeof(DynamicListExposer<T, TField>),
					(builder, exposer, context) => builder.Include((DynamicListExposer<T, TField>)exposer, read(context).ToList()),
					descriptors);
			}

			public PartialField WithSelectsStatus()
			{
				SelectsStatus = true;
				return this;
			}

			public PartialField WithCanCombineSections(Func<TContext, bool> canCombineSections)
			{
				CanCombineSections = canCombineSections;
				return this;
			}

			public PartialField WithLoad(Action<Func<MediaOpsPlanApi>, IReadOnlyList<TContext>> load)
			{
				Load = load;
				return this;
			}

			public void Include(PartialObject<T>.Builder builder, FieldExposer exposer, TContext context)
			{
				include(builder, exposer, context);
			}
		}
	}
}
