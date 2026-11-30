# Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan.Automation

Use the MediaOps Plan API from a DataMiner automation script targeting .NET Framework 4.8. The `GetMediaOpsPlanApi()` extension accepts either `Engine` or `IEngine` and returns an `IMediaOpsPlanApi` using the engine's user connection.

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.Automation;

var plan = engine.GetMediaOpsPlanApi();
var job = plan.Jobs.Read(jobId);
```

See the API examples for the [main line](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan/blob/main/Documentation/Quick%20Reference.md) or [2.0.X](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan/blob/2.0.X/Documentation/Quick%20Reference.md).
