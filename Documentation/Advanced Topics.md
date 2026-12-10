# Advanced Topics

This document covers advanced features of the `Skyline.DataMiner.Solutions.MediaOps.Plan` API: resource/pool and job state management, timing constraints, configuration state, orchestration settings and state, data references, eligible resources, Resource Studio ↔ SRM synchronization, logging, and installation checks.

## State Management

Resources and resource pools follow a lifecycle with three states: **Draft**, **Complete**, and **Deprecated**.

### Resource State Transitions

```mermaid
stateDiagram-v2
  direction LR
  Draft --> Complete
  Complete --> Deprecated
  Deprecated --> Complete
```

Resources are created in the **Draft** state. Once fully configured, they can be transitioned to **Complete** state to make them available for planning. A completed resource can be **Deprecated** when it is no longer needed, and restored back to **Complete** if required again.

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
using Skyline.DataMiner.Solutions.MediaOps.Plan.Automation;

var api = engine.GetMediaOpsPlanApi();

// Create a resource (starts in Draft state)
var resource = api.Resources.Create(new UnmanagedResource
{
    Name = "Camera 1",
    Concurrency = 1,
});
// resource.State == ResourceState.Draft

// Transition to Complete
var completed = api.Resources.Complete(resource);
// completed[0].State == ResourceState.Complete

// Transition to Deprecated
var deprecated = api.Resources.Deprecate(resource);
// deprecated[0].State == ResourceState.Deprecated

// Restore from Deprecated back to Complete
var restored = api.Resources.Restore(resource);
// restored[0].State == ResourceState.Complete
```

### Batch State Transitions

State transitions can be performed on multiple resources at once:

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
using Skyline.DataMiner.Solutions.MediaOps.Plan.Automation;

// Complete multiple resources
var completedResources = api.Resources.Complete(new[] { resource1, resource2, resource3 });

// Deprecate multiple resources
var deprecatedResources = api.Resources.Deprecate(new[] { resource1.Id, resource2.Id });

// Restore multiple resources
var restoredResources = api.Resources.Restore(new[] { resource1, resource2 });
```

### Resource Pool State Transitions

Resource pools follow the same lifecycle:

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
using Skyline.DataMiner.Solutions.MediaOps.Plan.Automation;

// Complete a pool
var completed = api.ResourcePools.Complete(pool);

// Deprecate a pool
var deprecated = api.ResourcePools.Deprecate(pool);

// Deprecate with options
var deprecated = api.ResourcePools.Deprecate(pool, new ResourcePoolDeprecateOptions
{
    AllowResourceDeprecation = true, // Also deprecate resources in the pool
});

// Restore a pool
var restored = api.ResourcePools.Restore(pool);
```

## Job Lifecycle

Jobs go through a richer lifecycle than resources/pools, since a job also has a schedule and, once confirmed, a core reservation backing it.

```mermaid
stateDiagram-v2
  direction LR
  Draft --> Tentative: SaveAsTentative
  Draft --> Completed: MarkAsCompleted
  Tentative --> Confirmed: Confirm
  Tentative --> Completed: MarkAsCompleted
  Tentative --> Canceled: Cancel
  Confirmed --> Tentative: ReturnToTentative
  Confirmed --> Running: TransitionToRunning
  Confirmed --> Canceled: Cancel
  Running --> Completed: TransitionToCompleted
```

- **`SaveAsTentative`** – Draft → Tentative.
- **`Confirm`** – Tentative → Confirmed. This is also where the underlying core reservation is created.
- **`ReturnToTentative`** – Confirmed → Tentative, to allow further edits before confirming again.
- **`Start`** (optionally with `JobStartOptions.NewStartTime`) – does not change `JobState` itself; it pulls a confirmed job's pre-roll start (and all node starts) forward to the current time so it begins immediately instead of waiting for its scheduled time. `TransitionToRunning` is still what moves it to `Running`, once its core reservation reports running.
- **`TransitionToRunning`** – Confirmed → Running. The job's pre-roll start time must have passed and its core reservation must already be running; use this once a job's reservation has actually started (whether that was triggered by `Start` or by reaching its scheduled pre-roll start on its own).
- **`Stop`** (optionally with `JobStopOptions.NewPostRollEnd`) – ends a running job early by moving its end to the current time; the job cannot already be in its pre-roll or post-roll window. Like `Start`, it does not change `JobState` by itself.
- **`TransitionToCompleted`** – Running → Completed, once the core reservation has ended (its status is authoritative even if the job's persisted post-roll end has not passed yet). A reservation that is still reported as running but whose end time has been reached also counts as ended, because SRM runs the reservation end event before it updates the reservation status. A Confirmed job whose reservation already ended is moved through Running to Completed.
- **`Cancel`** – Tentative or Confirmed → Canceled.
- **`MarkAsCompleted`** – Draft or Tentative → Completed, for a job whose end time already lies in the past (for example, historical data import). With this action no automated actions will take place.
- **`Delete`** (with `JobDeleteOptions.ForceDelete`) – removes the job; `ForceDelete = true` bypasses the usual state restrictions on delete.

The job state follows the state of its core reservation (Pending ↔ Tentative, Confirmed ↔ Confirmed, Ongoing ↔ Running, Ended ↔ Completed, Canceled ↔ Canceled):

- `Confirm`, `Cancel`, `ReturnToTentative` and `TransitionToCompleted` work on the job as stored, not on the passed object, so unsaved changes are ignored and the confirm validations run against the stored job.
- Once the core reservation is running or has ended, the job can no longer return to Tentative or be canceled. Those calls fail with a `JobInvalidStateError`, and the reservation is left untouched.
- SRM starts a confirmed reservation on its own, so `Cancel` and `ReturnToTentative` of a Confirmed job are also rejected with a `JobInvalidStateError` when its core reservation starts within the next 5 seconds. This leaves enough margin between checking the reservation status and changing it. A reservation that is started manually in SRM within that short check-and-write window is not covered.
- If a reservation event was missed, these calls catch the job up with its reservation: a Confirmed job with a running reservation is moved to Running, and one with an ended reservation is moved to Completed. `Confirm` does the same for a job whose reservation already started or ended, so it never pushes the reservation back to Confirmed. A job moved to Running is checked again just before the call releases the job lock, so a reservation that ended in the meantime also completes the job. If the job can't follow, the call fails and tells you to call `TransitionToRunning` or `TransitionToCompleted`.

Every transition method has a single-job overload (`Job` or `Guid`) and a batch overload (`IEnumerable<Job>` or `IEnumerable<Guid>`) that returns the updated jobs. `RecurringJob` follows a simpler, independent lifecycle: **Active → Completed** (`RecurringJobs.Complete`) and **Active → Cancelled** (`RecurringJobs.Cancel`).

## Timing Constraints

A job's timing window (`PreRollStart <= Start <= End <= PostRollEnd`) is validated as a whole, and further constrained depending on the job's current state:

- **Draft / Tentative** – only the basic ordering rules apply, plus a minimum gap between adjacent boundaries (pre-roll start/start, start/end, end/post-roll end).
- **Confirmed** – a changed pre-roll start or start must still lie sufficiently far in the future; the job hasn't started yet, so it must remain possible to prepare for it.
- **Running** – any changed boundary (pre-roll start, start, end, post-roll end) must still lie in the future; a boundary that already occurred can no longer be changed.
- **Completed / Canceled** – no timing changes are accepted at all.

These checks surface as `MediaOpsException`/`MediaOpsBulkException<Guid>` with specific `MediaOpsErrorData` types (for example `JobInvalidPreRollError`, `JobStartChangeNotAllowedError`, `JobRunningInPreRollError`) whose `ErrorMessage` explains exactly which rule failed — inspect `MediaOpsException.TraceData.ErrorData` (or `MediaOpsBulkException<Guid>.Result`) rather than parsing the message text.

## Configuration State

`ConfigurationState` reports whether a job, recurring job, node, or set of orchestration settings has all the values it needs:

| Value | Meaning |
| --- | --- |
| `Unknown` | Not (yet) calculated. |
| `NoParametersDefined` | No capabilities/capacities/configurations/orchestration events are defined at all. |
| `MandatoryValuesMissing` | At least one mandatory capability, capacity or configuration has no value and no resolvable `Reference`. |
| `NonMandatoryValuesMissing` | All mandatory values are present, but at least one optional one is missing. |
| `AllValuesProvided` | Every defined value (mandatory and optional) is present or resolvable. |

Use `ConfigurationStateCalculator` to compute it on demand — it batches the lookup of the capability/capacity/configuration definitions and orchestration script requirements it needs, so a single instance should be reused across a batch of jobs or recurring jobs rather than constructed per job:

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
using Skyline.DataMiner.Solutions.MediaOps.Live.API;
using Skyline.DataMiner.Solutions.MediaOps.Live.API.Extensions;

IConnection connection = /* create or retrieve connection */;
var planApi = connection.GetMediaOpsPlanApi();
var liveApi = connection.GetMediaOpsLiveApi(); // ConfigurationStateCalculator also needs the MediaOps Live API.

var calculator = new ConfigurationStateCalculator(planApi, liveApi, jobs); // or a single job / recurring job(s)

foreach (var job in jobs)
{
    var jobState = calculator.GetJobConfigurationState(job);
    bool jobMissingMandatory = calculator.HasMissingMandatoryValues(job);

    foreach (var node in job.NodeGraph.Nodes)
    {
        var nodeState = calculator.GetNodeConfigurationState(node);
    }
}

// Or calculate the state of a standalone set of orchestration settings (e.g. on a resource pool or workflow).
var settingsCalculator = ConfigurationStateCalculator.ForSettings(planApi, liveApi, pool.OrchestrationSettings);
var poolState = settingsCalculator.GetConfigurationState(pool.OrchestrationSettings);
```

Jobs, recurring jobs, and their nodes expose the last calculated value through `ConfigurationState`. It is stored when a job is created or updated, and when a recurring job is created. For jobs, query it with `JobExposers.ConfigurationState` or `JobExposers.Nodes.ConfigurationState`.

## Data References and Reference Resolution

Capability, capacity and configuration settings (`CapabilitySetting`, `CapacitySetting`, `ConfigurationSetting`) can hold a `Reference` (a `DataReference`) instead of, or in addition to, a literal value. A reference lets a value be resolved dynamically instead of being hard-coded on the workflow/job — for example, take the value from a resource property, from a job property, or from the job's name:

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

// Resolve from a job property instead of a fixed value.
job.OrchestrationSettings.AddCapability(new CapabilitySetting(capabilityId)
{
    Reference = new JobPropertyReference(jobPropertyId),
});

// Resolve from a resource property of the resource assigned to a specific node.
node.OrchestrationSettings.AddConfiguration(new TextConfigurationSetting(configurationId)
{
    Reference = new ResourcePropertyReference(resourcePropertyId, nodeId: node.Id),
});
```

Available reference types: `ResourceNameReference`, `ResourcePropertyReference`, `ResourceLinkedObjectIdReference`, `CapabilityParameterReference`, `CapacityParameterReference`, `ConfigurationParameterReference` (all node-scoped — they resolve relative to a specific node, defaulting to the node that owns the setting when `nodeId` is omitted), and `JobNameReference` / `JobPropertyReference` (job-scoped, not tied to a node).

References are resolved through a `ReferenceResolver` (or the job/workflow-specific `JobReferenceResolver` / `WorkflowReferenceResolver`). Resolution can fail in two ways, both surfaced as exceptions rather than silent defaults:

- **`UnresolvedReferenceException`** – the referenced value (property, node, ...) does not exist or has no value.
- **`CircularReferenceException`** – following the chain of references leads back to itself.

Job save/confirm flows validate references internally so that a job with broken references surfaces a clear error instead of silently orchestrating with a missing value. For custom tooling that needs to preview a resolved value, use `JobReferenceResolver` or `WorkflowReferenceResolver` and inspect the `ResolvedValue` returned by `ResolveValue(...)`.

## Resource Pool Options

### Delete Options

When deleting a resource pool, you can control what happens to its resources:

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
using Skyline.DataMiner.Solutions.MediaOps.Plan.Automation;

api.ResourcePools.Delete(pool, new ResourcePoolDeleteOptions
{
    DeleteDraftResources = true,      // Delete resources in Draft state
    DeleteDeprecatedResources = true,  // Delete resources in Deprecated state
});
```

### Deprecate Options

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
using Skyline.DataMiner.Solutions.MediaOps.Plan.Automation;

api.ResourcePools.Deprecate(pool, new ResourcePoolDeprecateOptions
{
    AllowResourceDeprecation = true, // Also deprecate resources assigned to this pool
});
```

## Orchestration Settings

Orchestration settings define automation behavior for resource pools and workflows. They contain capability, capacity, configuration, and orchestration event settings.

For a broader overview of orchestration concepts in MediaOps Live, see the official [Orchestration documentation](https://aka.dataminer.services/1177WCNlk).

### Resource Pool Orchestration Settings

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.Automation;

var pool = api.ResourcePools.Read(poolId);

// Access orchestration settings
var orchestrationSettings = pool.OrchestrationSettings;

// Get configured capabilities
var capabilities = orchestrationSettings.Capabilities;

// Get configured capacities
var capacities = orchestrationSettings.Capacities;

// Get configured configurations
var configurations = orchestrationSettings.Configurations;

// Get orchestration events
var events = orchestrationSettings.OrchestrationEvents;
```

### Configured Orchestration Settings

Workflows, jobs, recurring jobs, resource pools and their nodes always expose an `OrchestrationSettings` object. `IsConfigured` tells whether the object has settings of its own:

- New settings are not configured. Saving the owner stores nothing for them.
- Adding or setting capabilities, capacities, configurations or orchestration events marks the settings as configured, also when an empty collection is set. Removing values never changes this.
- Configured settings are stored when the owner is saved, also when they hold no values. They are read back as configured.
- Setting `IsConfigured` to `false` removes all values. Saving the owner then removes the stored settings.

This makes "nothing configured here" different from "configured, but empty". A client can use it to fall back to other settings, for example to the settings of the resource pool when a workflow node has none. The API itself never falls back.

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

var node = workflow.NodeGraph.Nodes.First();

// Use the settings of the resource pool when the node has none of its own.
var settings = node.OrchestrationSettings.IsConfigured
    ? node.OrchestrationSettings
    : pool.OrchestrationSettings;

// Store an empty configuration on the node, so it no longer falls back.
node.OrchestrationSettings.IsConfigured = true;

// Remove the settings of the node again.
node.OrchestrationSettings.IsConfigured = false;

workflow = api.Workflows.Update(workflow);
```

- Copying keeps whether settings are configured: `Duplicate`, `Job.FromWorkflow`, `Job.FromRecurringJob`, `RecurringJob.FromJob` and `CopyOrchestrationSettingsFrom`.
- Saving also removes the stored settings of a node that left the node graph. A node that is kept as history of a running job keeps its settings.
- When someone else changed those settings after you read them, the save is rejected with an `OrchestrationSettingsValueAlreadyChangedError` instead of removing that change. Read the object again and retry.
- Continue with the object returned by `Update` after removing settings. An object that was saved before still refers to the removed settings, so configuring that object again and saving it does not store them reliably.

### Orchestration Events

Orchestration events define scripts that are executed at specific points during the orchestration lifecycle:

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

// Available event types:
// - OrchestrationEventType.PrerollStart
// - OrchestrationEventType.PrerollStop
// - OrchestrationEventType.PostrollStart
// - OrchestrationEventType.PostrollStop
```

### Dynamic Inputs of an Orchestration Script

A dynamic orchestration script defines its own inputs by field path; see the Orchestration documentation of the MediaOps Live DevPack.
The `DynamicInputs` of the execution details hold either a value or a link per path. Only store the values that differ from the defaults of the script.

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Live.Orchestration.Script.Inputs;
using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

var details = new ScriptExecutionDetails("MyDynamicOrchestrationScript")
    .AddDynamicInput(new DynamicInputSetting("Downlink/Band") { Value = "Ku" })
    .AddDynamicInput(new DynamicInputSetting("Destinations/Destination 1/Endpoint") { Reference = new ResourceNameReference() });

var orchestrationEvent = new OrchestrationEvent
{
    EventType = OrchestrationEventType.PrerollStart,
    ExecutionDetails = details,
};

// Only the values that were provided directly; linked inputs are resolved for the job.
OrchestrationInputValues values = details.GetDynamicInputValues();
```

- Setting `Value` clears `Reference` and the other way around. Adding an input for a path that already exists replaces it.
- Only link a field whose `SupportsLinks` is `true` and that doesn't have `TriggersReevaluation` set. For other fields, the MediaOps apps show a disabled link button with a tooltip that explains why; date/time and duration fields can't be linked yet.
- For a Confirmed or Running job, every linked input is resolved and checked against its field, like a linked profile parameter.
  A link that can't be resolved, or whose value the field doesn't accept, is reported as an `OrchestrationSettingsUnresolvedReferenceError`.
  A link to a field the script no longer has is kept, and is only checked for a value.

## Orchestration State

Orchestration events (`OrchestrationEventType.PrerollStart` / `PrerollStop` / `PostrollStart` / `PostrollStop`) are reported back onto the job as they execute, independently of the job's own lifecycle state (`JobState`). This lets custom automation confirm that a specific automation step actually ran, without having to infer it from timing alone:

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
using Skyline.DataMiner.Solutions.MediaOps.Plan.Automation;

api.Jobs.SetOrchestrationState(jobId, new OrchestrationUpdateDetails
{
    Event = OrchestrationEventType.PrerollStart,
    EventState = OrchestrationEventState.Succeeded,
    Message = "Preroll completed successfully",
});

// Report a failure
api.Jobs.SetOrchestrationState(jobId, new OrchestrationUpdateDetails
{
    Event = OrchestrationEventType.PrerollStart,
    EventState = OrchestrationEventState.Failed,
    Message = "Preroll failed: device not reachable",
});
```

- A failure adds or updates the matching error on the job (`LIV101` pre-roll start, `LIV102` pre-roll stop, `LIV103` post-roll start, `LIV104` post-roll stop). A success is ignored and doesn't remove an earlier error.
- Always set `EventState` explicitly: its default value is `Succeeded`, so an update without it is ignored.
- Only the error is written: the job isn't revalidated, its reservation and MediaOps Live configuration aren't synchronized, and the error is also added to Completed and Canceled jobs.
- Every call, ignored update, written error and failure is logged through the logger passed to `api.SetLogger(...)`.

## Eligible Resources

`api.Resources.GetEligibleResources(EligibleResourcesContext)` finds resources that satisfy a set of capability/capacity requirements for a time range, together with how much of their capacity is already consumed:

- A resource is only returned if it has all the requested `CapabilitySettings` values and enough of each requested `CapacitySettings` amount left over for the whole time range.
- `EligibleResource.Usage.ConcurrencyConsumption` / `RemainingConcurrency` reflect how many concurrent reservations already overlap the requested time range, out of the resource's configured `Concurrency`.
- `EligibleResource.Usage.CapacityUsages` reports the same, per requested capacity: `NumberCapacityUsage` (current/remaining amount) or `RangeCapacityUsage` (current/remaining sub-ranges), depending on the capacity type.
- Usage is computed against every other overlapping reservation; there is no built-in way to exclude a specific job's own reservation, so when re-evaluating eligibility for an existing job node, expect that job's own current reservation to be counted like any other.
- `EligibleResourcesContext.Filter` narrows the candidate resources (for example, to a specific pool) *before* capability/capacity/availability are evaluated — it does not affect the usage calculation itself.

## Synchronization with SRM

Resource Studio (DOM) is the master for resource/resource pool configuration; SRM (Core) is a secondary system that mirrors it. Synchronization is deliberately a two-phase operation so nothing in SRM changes until you explicitly apply a selection:

1. **Detect** (`api.ResourcePools.GetOutOfSyncItems()` / `GetOutOfSyncItems(resourcePools)`) – compares every **completed** resource pool and completed resource against its SRM counterpart and returns a `SynchronizationReport`. Nothing is changed in SRM by this call.
   - `SynchronizationItem.Differences` lists what is different (a typed `SynchronizationDifference`, e.g. `NameDifference`, `CapacityDifference`, `MissingCoreObjectDifference`, ...); each difference only carries data, so you decide how (or whether) to present it.
   - `SynchronizationItem.CanSynchronize` is `false` when a **blocker** was found — a condition that prevents applying any change at all (for example, a duplicate name that would collide in SRM). `SynchronizationItem.Blockers` explains why, through `MediaOpsErrorData.ErrorMessage`.
2. **Apply** (`api.ResourcePools.Synchronize(items)`) – pushes the DOM configuration of the given items to SRM. Only pass items where `CanSynchronize` is `true`. Items are re-compared right before being applied, so a difference that disappeared in the meantime (because someone already fixed it) is simply skipped rather than reapplied. The returned `SynchronizationResult.Failures` reports, per item ID, why an item that could no longer be synchronized failed.

Only completed resources/pools participate; draft and deprecated objects are not compared or synchronized.

## Logging

The API supports custom logging through the `ILogger` interface. Logging is opt-in: if no logger is set, the API uses a no-op logger and does not write log messages.

### Setting a Logger

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.Automation;
using Skyline.DataMiner.Solutions.MediaOps.Plan.Logging;

var api = engine.GetMediaOpsPlanApi();
api.SetLogger(new AutomationLogger(engine));
```

The same applies to clients obtained from an `IConnection`, `SLProtocol`, or `GQIDMS`. [Get the client for your context](Getting%20Started.md#obtaining-an-api-instance), set its logger, and use that instance for subsequent calls. A later call to `GetMediaOpsPlanApi()` creates a new client with its own logger.

### Automation Logger Example

The following `ILogger` implementation writes API log messages at or above `MinimumLogLevel` to the Automation script log with `IEngine.Log(string message)`. Each message is prefixed with its level, for example `[INF]`.

```csharp
using System;
using System.Runtime.CompilerServices;
using Skyline.DataMiner.Automation;
using Skyline.DataMiner.Solutions.MediaOps.Plan.Logging;

public sealed class AutomationLogger : ILogger
{
    private readonly IEngine engine;

    public enum LogLevel
    {
        Debug,
        Information,
        Warning,
        Error,
    }

    public LogLevel MinimumLogLevel { get; set; } = LogLevel.Information;

    public AutomationLogger(IEngine engine)
    {
        this.engine = engine ?? throw new ArgumentNullException(nameof(engine));
    }

    public void Debug(object callerInstance, string message, object[] args = null, [CallerMemberName] string methodName = "") => Log(LogLevel.Debug, message);

    public void Debug(string message) => Log(LogLevel.Debug, message);

    public void Error(object callerInstance, string message, object[] args = null, [CallerMemberName] string methodName = "") => Log(LogLevel.Error, message);

    public void Error(string message) => Log(LogLevel.Error, message);

    public void Information(object callerInstance, string message, object[] args = null, [CallerMemberName] string methodName = "") => Log(LogLevel.Information, message);

    public void Information(string message) => Log(LogLevel.Information, message);

    public void Warning(object callerInstance, string message, object[] args = null, [CallerMemberName] string methodName = "") => Log(LogLevel.Warning, message);

    public void Warning(string message) => Log(LogLevel.Warning, message);

    private void Log(LogLevel logLevel, string message)
    {
        if (logLevel < MinimumLogLevel)
        {
            return;
        }

        string prefix;
        switch (logLevel)
        {
            case LogLevel.Debug:
                prefix = "DBG";
                break;
            case LogLevel.Information:
                prefix = "INF";
                break;
            case LogLevel.Warning:
                prefix = "WRN";
                break;
            case LogLevel.Error:
                prefix = "ERR";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(logLevel));
        }

        engine.Log($"[{prefix}] {message}");
    }
}
```

## Installation and Setup

### Installing the DOM schema

Call `api.InstallDomModules()` explicitly on a client created by the DevPack to install or reconcile the Plan-owned Properties, Relationships, Resource Studio, and Workflow schemas. The extension method is in the `Skyline.DataMiner.Solutions.MediaOps.Plan.API` namespace. It requires DataMiner 10.6.11 or later and permission to configure DOM module settings. Creating an API client does not install the schema.

When deploying both schemas through the DevPacks, install `(slc)people_organizations` first through the People & Organizations DevPack's `InstallDomModules()` extension. Workflow references definitions from that module, but the Plan DevPack does not install it.

The DevPack declarations are authoritative. Removed fields and section links are retained as soft-deleted metadata. Each module's DOM Manager is reinitialized after reconciliation. Errors propagate and completed writes are not rolled back.

Use the `2.0.X` installer only on a compatible schema, including on regression targets. It does not declare Flow Rules and can soft-delete fields from a newer Plan schema.

This method does not deploy application scripts, seed fixtures, migrate instance data, or register the solution.

### Checking Installation Status

Check whether the MediaOps.PLAN application is registered. Installing the DOM schema alone does not register the application:

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.Automation;

var api = engine.GetMediaOpsPlanApi();

if (!api.IsInstalled())
{
    // Application is not installed
}
```

### Getting the Installed Version

Retrieve the version of the installed application:

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.Automation;

var api = engine.GetMediaOpsPlanApi();

if (api.IsInstalled(out string version))
{
    Console.WriteLine($"MediaOps.PLAN Version: {version}");
}
```

## System Capabilities

The API provides access to built-in system capabilities:

```csharp
using Skyline.DataMiner.Solutions.MediaOps.Plan.Automation;

// Access the Resource Type system capability
var resourceType = api.Capabilities.SystemCapabilities.ResourceType;

// The Resource Type capability includes discrete values:
// "Element", "Pool Resource", "Service", "Unlinked Resource", "Virtual Function"
```

## Next Steps

- **[Quick Reference](Quick%20Reference.md)** – Common snippets for repositories, querying, and resource management
- **[Getting Started](Getting%20Started.md)** – Installation and basic usage
