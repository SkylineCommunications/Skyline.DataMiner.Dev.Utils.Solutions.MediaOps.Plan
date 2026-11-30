# Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan.Protocol

Use the MediaOps Plan API from a connector QAction targeting .NET Framework 4.8. The `GetMediaOpsPlanApi()` extension on `SLProtocol` returns an `IMediaOpsPlanApi` using the protocol's user connection.

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.Protocol;

var plan = protocol.GetMediaOpsPlanApi();
var resource = plan.Resources.Read(resourceId);
```

See the API examples for the [main line](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan/blob/main/Documentation/Quick%20Reference.md) or [2.0.X](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan/blob/2.0.X/Documentation/Quick%20Reference.md).
