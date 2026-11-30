namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying
{
	using System;
	using System.Collections.Generic;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.Sections;

	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;

	/// <summary>
	/// Holds what is known about one DOM instance during a partial read. Can be used as is when every field is read
	/// directly from the selected DOM fields, or extended to hold data that is combined or read elsewhere.
	/// </summary>
	internal class DomPartialReadContext
	{
		public DomPartialReadContext(DomPartialObject partialObject)
		{
			PartialObject = partialObject ?? throw new ArgumentNullException(nameof(partialObject));
		}

		public DomPartialObject PartialObject { get; }

		public Guid Id => PartialObject.Id.Id;

		/// <summary>
		/// Gets the values of a field of a section that can occur multiple times, or an empty list when the field isn't filled in.
		/// </summary>
		protected List<TValue> GetValues<TValue>(FieldDescriptorID descriptor)
		{
			return PartialObject.TryGetValues<TValue>(descriptor, out var values) && values != null ? values : new List<TValue>();
		}
	}
}
