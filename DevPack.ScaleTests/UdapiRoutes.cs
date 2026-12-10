namespace RT_MediaOps.Plan.Scale
{
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Reads the same data through the devpack as the MOP-UDAPI-Plan routes of the Planning app, so the round-trips of a
	/// route can be measured on the simulated DataMiner System.
	/// </summary>
	/// <remarks>
	/// Mirrors <c>MOP-UDAPI-Plan/Controllers/V1/ResourcePoolsController.cs</c> and <c>Mapping/V1/ResourceMapper.cs</c>
	/// in SLC-S-MediaOps. Keep these in line when the routes change what they read.
	/// </remarks>
	internal static class UdapiRoutes
	{
		/// <summary>
		/// <c>GET mediaops/plan/v1/resource-pools</c> without filters: <c>ListResourcePools</c>, then <c>ToSortedDtos</c>.
		/// </summary>
		/// <param name="api">The API to read with.</param>
		internal static void ListResourcePools(IMediaOpsPlanApi api)
		{
			_ = api.ResourcePools.Read()
				.Select(ReadAsDto)
				.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
				.ToList();
		}

		/// <summary>
		/// <c>POST mediaops/plan/v1/resource-pools/parent-pools</c>: <c>GetParentPoolLinks</c>.
		/// </summary>
		/// <param name="api">The API to read with.</param>
		/// <param name="resourcePoolIds">The IDs of the pools in the request.</param>
		internal static void GetParentPools(IMediaOpsPlanApi api, IReadOnlyCollection<Guid> resourcePoolIds)
		{
			var poolsById = api.ResourcePools.Read(resourcePoolIds)
				.GroupBy(pool => pool.Id)
				.ToDictionary(group => group.Key, group => group.First());
			if (poolsById.Count == 0)
			{
				return;
			}

			var parentLinks = api.ResourcePools.GetParentPoolLinks(poolsById.Values.ToList());
			foreach (var id in resourcePoolIds.Where(poolsById.ContainsKey))
			{
				if (parentLinks.TryGetValue(poolsById[id], out var parents))
				{
					_ = parents.Select(ReadAsDto).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();
				}
			}
		}

		// Reads every property that ResourceMapper.ToDto(ResourcePool) puts in the response.
		private static string ReadAsDto(ResourcePool pool)
		{
			_ = pool.Capabilities.ToList();
			_ = pool.LinkedResourcePools.ToList();

			var settings = pool.OrchestrationSettings;
			_ = settings.Capabilities.ToList();
			_ = settings.Capacities.ToList();
			_ = settings.Configurations.ToList();
			_ = settings.OrchestrationEvents.ToList();

			_ = pool.FlowRules.ToList();
			return pool.Name;
		}
	}
}
