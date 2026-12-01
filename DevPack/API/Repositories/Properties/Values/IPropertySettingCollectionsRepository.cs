namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using Skyline.DataMiner.SDM;

	/// <summary>
	/// Defines methods for managing <see cref="PropertySettingCollection"/> objects.
	/// </summary>
	/// <remarks>
	/// Partial reads (<see cref="IPartialReadableRepository{T}.ReadPartial(IPartialQuery{T})"/>) support every
	/// field of <see cref="PropertySettingCollectionExposers"/> and return the same values as a full read. Fields that hold a
	/// value per setting (e.g. <see cref="PropertySettingCollectionExposers.CustomPropertySettings.Name"/> or
	/// <see cref="PropertySettingCollectionExposers.PropertySettings.PropertyId"/>) are read with
	/// <see cref="PartialObject{T}.GetValues{TField}(Net.Messages.SLDataGateway.DynamicListExposer{T, TField})"/>.
	/// Selecting fields of the settings linked to a property reads those properties once per batch of collections.
	/// The fields below can't always be matched to their setting from the partial data. In the listed cases the full DOM
	/// instance is read instead, so selecting them gains nothing over a full <see cref="IRepository{T}.Read()"/>:
	/// <list type="bullet">
	/// <item><description><see cref="PropertySettingCollectionExposers.CustomPropertySettings.Value"/>,
	/// <see cref="PropertySettingCollectionExposers.StringPropertySettings.Value"/>,
	/// <see cref="PropertySettingCollectionExposers.BooleanPropertySettings.Value"/> and
	/// <see cref="PropertySettingCollectionExposers.DiscretePropertySettings.Value"/>: whenever the collection has a setting linked
	/// to a property and any setting has a value.</description></item>
	/// <item><description><see cref="PropertySettingCollectionExposers.CustomPropertySettings.Name"/>: whenever the collection has
	/// both settings linked to a property and named custom settings.</description></item>
	/// </list>
	/// Values are looked up by exposer instance, so read them with the exposers that were included in the query. The identifier
	/// is only returned when <see cref="PropertySettingCollectionExposers.Id"/> is included.
	/// <see cref="IPartialPageableRepository{T}.ReadPartialPaged(IPartialQuery{T})"/> returns the same objects in pages of 200.
	/// </remarks>
	public interface IPropertySettingCollectionsRepository : IRepository<PropertySettingCollection>, IPartialPageableRepository<PropertySettingCollection>
	{
	}
}
