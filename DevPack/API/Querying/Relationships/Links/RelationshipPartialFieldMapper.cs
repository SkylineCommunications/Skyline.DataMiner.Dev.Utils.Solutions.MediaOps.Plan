namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System.Collections.Generic;

	using Skyline.DataMiner.Net.Apps.DataMinerObjectModel;
	using Skyline.DataMiner.Net.Sections;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API.Querying;

	using DomPartialObject = Skyline.DataMiner.Net.Apps.ManagerStore.Select.PartialObject<Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstance, Skyline.DataMiner.Net.Apps.DataMinerObjectModel.DomInstanceId>;
	using LinkInfo = Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM.SlcRelationships.SlcRelationshipsIds.Sections.LinkInfo;

	/// <summary>
	/// Maps the <see cref="RelationshipExposers"/> that can be selected in a partial read to the DOM fields they are read
	/// from, and converts those values the same way <see cref="Relationship"/> does when it parses a full DOM instance.
	/// All relationship data is stored in the single link info section of the link DOM instance, so every field holds one value.
	/// </summary>
	internal sealed class RelationshipPartialFieldMapper : DomPartialFieldMapper<Relationship, DomPartialReadContext>
	{
		private static readonly Dictionary<string, PartialField> FieldsByName = new Dictionary<string, PartialField>
		{
			[RelationshipExposers.Id.fieldName] = PartialField.Scalar(x => x.Id),

			[RelationshipExposers.Parent.ObjectTypeId.fieldName] = PartialField.ForGuid(LinkInfo.ParentObjectType),
			[RelationshipExposers.Parent.ObjectId.fieldName] = PartialField.ForString(LinkInfo.ParentObjectID),
			[RelationshipExposers.Parent.ObjectName.fieldName] = PartialField.ForString(LinkInfo.ParentObjectName),
			[RelationshipExposers.Parent.Url.fieldName] = PartialField.ForString(LinkInfo.ParentURL),
			[RelationshipExposers.Parent.Order.fieldName] = ForLong(LinkInfo.ParentOrder),

			[RelationshipExposers.Child.ObjectTypeId.fieldName] = PartialField.ForGuid(LinkInfo.ChildObjectType),
			[RelationshipExposers.Child.ObjectId.fieldName] = PartialField.ForString(LinkInfo.ChildObjectID),
			[RelationshipExposers.Child.ObjectName.fieldName] = PartialField.ForString(LinkInfo.ChildObjectName),
			[RelationshipExposers.Child.Url.fieldName] = PartialField.ForString(LinkInfo.ChildURL),
			[RelationshipExposers.Child.Order.fieldName] = ForLong(LinkInfo.ChildOrder),
		};

		private RelationshipPartialFieldMapper()
			: base("link")
		{
		}

		public static RelationshipPartialFieldMapper Instance { get; } = new RelationshipPartialFieldMapper();

		protected override IReadOnlyDictionary<string, PartialField> Fields => FieldsByName;

		protected override DomPartialReadContext CreateContext(DomPartialObject domPartialObject)
		{
			return new DomPartialReadContext(domPartialObject);
		}

		private static PartialField ForLong(FieldDescriptorID descriptor)
		{
			return PartialField.Single(x => x.TryGetValue<long>(descriptor, out var value) ? value : 0L, descriptor);
		}
	}
}
