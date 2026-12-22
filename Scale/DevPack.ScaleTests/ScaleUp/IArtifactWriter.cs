namespace DevPack.ScaleTests.ScaleUp
{
	using Skyline.DataMiner.Net.Messages;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Storage.DOM;

	using Parameter = Skyline.DataMiner.Net.Profiles.Parameter;

	/// <summary>
	/// Keeps the workload independent of ArtifactUpdater's storage APIs.
	/// </summary>
	internal interface IArtifactWriter
	{
		void Write(IReadOnlyCollection<Parameter> parameters);

		void Write(IReadOnlyCollection<ResourcePool> pools);

		void Write(IReadOnlyCollection<Resource> resources);

		void Write(IReadOnlyCollection<ReservationInstance> reservations);

		void Write(IReadOnlyCollection<DomInstanceBase> instances);
	}
}