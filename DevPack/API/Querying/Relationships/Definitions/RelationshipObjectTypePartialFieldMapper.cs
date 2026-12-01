namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System.Collections.Generic;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;

	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using ObjectTypeInfo = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcRelationships.SlcRelationshipsIds.Sections.ObjectTypeInfo;

	/// <summary>
	/// Maps the <see cref="RelationshipObjectTypeExposers"/> that can be selected in a partial read to the DOM fields they are read
	/// from, and converts those values the same way <see cref="RelationshipObjectType"/> does when it parses a full DOM instance.
	/// All object type data is stored in the single object type info section of the object type DOM instance, so every field holds one value.
	/// </summary>
	internal sealed class RelationshipObjectTypePartialFieldMapper : DomPartialFieldMapper<RelationshipObjectType, DomPartialReadContext>
	{
		private static readonly Dictionary<string, PartialField> FieldsByName = new Dictionary<string, PartialField>
		{
			[RelationshipObjectTypeExposers.Id.fieldName] = PartialField.Scalar(x => x.Id),
			[RelationshipObjectTypeExposers.Name.fieldName] = PartialField.ForString(ObjectTypeInfo.ObjectName),
		};

		private RelationshipObjectTypePartialFieldMapper()
			: base("object type")
		{
		}

		public static RelationshipObjectTypePartialFieldMapper Instance { get; } = new RelationshipObjectTypePartialFieldMapper();

		protected override IReadOnlyDictionary<string, PartialField> Fields => FieldsByName;

		protected override DomPartialReadContext CreateContext(DomPartialObject domPartialObject)
		{
			return new DomPartialReadContext(domPartialObject);
		}
	}
}
