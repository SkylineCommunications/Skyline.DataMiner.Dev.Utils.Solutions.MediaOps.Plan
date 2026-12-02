# Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan.GQI

Use the MediaOps Plan API from a GQI ad hoc data source or custom operator targeting .NET Framework 4.8. The `GetMediaOpsPlanApi()` extension returns an `IMediaOpsPlanApi` using the connection supplied by `GQIDMS`.

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.GQI;

var plan = gqiDms.GetMediaOpsPlanApi();
var pool = plan.ResourcePools.Read(poolId);
```

See the API examples for the [main line](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan/blob/main/Documentation/Quick%20Reference.md) or [2.0.X](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan/blob/2.0.X/Documentation/Quick%20Reference.md).
