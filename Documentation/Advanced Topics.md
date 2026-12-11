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

Deprecating a resource is refused while it is used by a job that has not ended, an active recurring job, or a workflow. Deprecation ends the availability window of the linked SRM resource at the time of deprecation, so it can no longer be booked; SRM refuses this when other ongoing or future bookings still use the resource. Restoring the resource removes the availability window again, replacing any window that was configured directly in SRM.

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

For recovery after a missed reservation event, `Jobs.SynchronizeStateWithResult(jobId)` reports the state observed under the job lock and the reconciled job. `Changed` compares those states for successful calls; it does not prove which actor performed a concurrent transition. A failed call can have partially transitioned the job, so re-read it to inspect its current state. Reconciliation does not execute orchestration or modify the reservation.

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

Available reference types:

- `ResourceNameReference`, `ResourcePropertyReference` and `ResourceLinkedObjectIdReference` read the resource assigned to a node. Without a `nodeId`, they use the node that holds the setting.
- `CapabilityParameterReference`, `CapacityParameterReference` and `ConfigurationParameterReference` read another setting. Without a `nodeId`, they read the settings of the workflow or job itself, not those of the node that holds the setting; pass the node's ID to read a setting of a node (including the same node).
- `JobNameReference` reads the name of the job, also when it has a `nodeId`. `JobPropertyReference` reads a job property, or a property of the node when it has a `nodeId`. In a workflow, both stay unresolved, because there is no job yet.

References are resolved through a `ReferenceResolver` (or the job/workflow-specific `JobReferenceResolver` / `WorkflowReferenceResolver`). `ResolveValue(...)` returns a `ResolvedValue`:

- When the referenced value (property, node, setting, ...) does not exist or has no value, `IsResolved` is `false` and `UnresolvedReference` holds the reference that could not be followed.
- When following the chain of references leads back to itself, a **`CircularReferenceException`** is thrown.

A resolved value can still be unusable for the setting that holds the reference: a number setting needs a value that parses as a number (invariant culture, no thousands separators) within its range, and a discrete setting needs a value that matches the display name or value of one of its options (case-sensitive).

Job save/confirm flows validate references internally so that a job with broken references surfaces a clear error instead of silently orchestrating with a missing value. Confirming reports a `JobUnresolvedReferenceError` per setting, with the `NodeId` (`null` for the job itself) and `SettingId` of the setting that holds the reference. For custom tooling that needs to preview a resolved value, use `JobReferenceResolver` or `WorkflowReferenceResolver` and inspect the `ResolvedValue` returned by `ResolveValue(...)`.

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

## Flow Rules

Flow rules constrain which objects may be directly connected in the node graph of a job, workflow or recurring job. Flow rules are a generic concept: an owner and a target are identified by a `FlowRuleObjectType` and an ID. Today the only type is `ResourcePool`: each resource pool owns one rule set (`ResourcePool.FlowRules`, a `FlowRuleCollection`), stored in its own DOM instance and persisted together with the pool.

`api.FlowRuleCollections` is read-only, because rule sets are only written through their owner. It implements the SDM read interfaces (`IPageableRepository<FlowRuleCollection>`, `ICountableRepository<FlowRuleCollection>`), so rule sets can be filtered, queried, paged and counted with `FlowRuleCollectionExposers` (`Id`, `OwnerType`, `OwnerId`, `Rules.TargetId`), like the other repositories.

### Rule model

- Two independent directions: `Before` (other node → owning object) and `After` (owning object → other node).
- Per direction an optional **default** rule and any number of **overrides** for specific target objects (`TargetType` + `TargetId`). An override takes precedence over the default; a direction without a default behaves as `Allowed`.
- Outcomes: `Allowed`, `Warning` (allowed but flagged), `Forbidden`. Each rule can carry a message.
- An override may target the owning object itself, to constrain connections between two nodes of the same object.

### Evaluation

A connection `A → B` is evaluated against the `After` rules of `A` and the `Before` rules of `B`; the most restrictive outcome wins (`Forbidden` > `Warning` > `Allowed`). `FlowRuleEvaluation` exposes both endpoints (`FromObjectType`/`FromObjectId`, `ToObjectType`/`ToObjectId`), the outcome per side, the applied rules and the messages of the decisive rule(s). In a node graph, resource pool nodes and resource nodes are evaluated through their resource pool; other nodes are skipped.

### Enforcement

| Where | Behavior |
| --- | --- |
| Creating or updating a job or workflow; creating a recurring job | A `Forbidden` connection that is **new or changed** in that save fails it with `JobNodeGraphForbiddenConnectionError`, `WorkflowNodeGraphForbiddenConnectionError` or `RecurringJobNodeGraphForbiddenConnectionError`. A connection is considered changed when one of its endpoints now references another object (for example after swapping a resource for one of another pool). |
| Connections stored before the rules changed | These connections do not block otherwise permitted edits to jobs or workflows. `Jobs.Validate` reports them with `FlowRuleViolationJobValidationError` (`J701`); the error is cleared automatically by the save that resolves the connection. |
| `Warning` connections | Never block a save; use `api.FlowRuleCollections.Evaluate(...)` to flag them in a UI. |

### Lifecycle and validation

- Saving a resource pool validates its flow rules and rejects duplicate rules (`FlowRuleCollectionDuplicateRuleError`), messages longer than 150 characters (`FlowRuleCollectionInvalidMessageError`), and new overrides that target an object that does not exist (`FlowRuleCollectionTargetNotFoundError`) or is deprecated (`FlowRuleCollectionTargetInvalidStateError`). These errors derive from `FlowRuleCollectionInvalidRuleError` and identify the rule set (`Id`), its owner (`OwnerType`, `OwnerId`) and the rule (`Direction`, `TargetType`, `TargetId`); the owning pool is reported as failed as well. An override may target a pool that is created in the same call, as long as that pool is saved as well. When two saves start from the same version, their rules are merged; a merge that would result in a duplicate rule is rejected with `FlowRuleCollectionDuplicateRuleError`.
- Deleting a resource pool that is targeted by overrides of other pools fails with `ResourcePoolInUseByFlowRulesError`; remove the overrides first, or delete the referencing pools in the same call. A referencing pool only unblocks the delete when it can be deleted itself. Deleting a pool removes its own rule set once the pool is deleted.
- The checks above run when the change is made; a concurrent change of the referenced object is not locked against (the same applies to the other references between objects). An override to a pool that no longer exists never matches, and the edit check of a node graph runs on the version that was read, so a merge with a concurrent save can still result in a forbidden connection, which `Jobs.Validate` then reports (`J701`).
- Deprecating a pool keeps its rules and the overrides that target it, so restoring it brings the configuration back.
- Resource pools created before flow rules existed get their rule set on their next save.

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

During Plan synchronization, an existing Confirmed scheduled event that is already due is preserved instead of being
triggered immediately by Plan. An event deliberately rescheduled into the future can still be updated. Preserving an event
does not itself detect or fail a missed orchestration.

The same applies to an event that MediaOps Live already executed or handed off to its deferred script, even when that happened a few seconds before its scheduled time (MediaOps Live may execute a scheduled event up to 5 seconds early): as long as the event keeps its time it is never reset or triggered a second time.

MediaOps Live stores event times in whole seconds, so a requested time is compared to the stored one after dropping its fractional seconds; the times that Plan stores for the job are not changed.

MediaOps Live does not replace the scheduler task of an event while that task is due (within the minimum scheduling time of 5 seconds, or overdue), however long ago that was, and it does not touch a callback of an older version that only identifies its events (a task without the time it was scheduled for). When an event has to move to a later time, whatever its state (a Failed or Completed event that keeps its old task too), the synchronization is refused with a `NotSupportedException` (logged as a synchronization failure, nothing saved) if:

- the task that the event references is still there and due, or
- such an ID-only callback still lists the event and is not the task that the event references (a referenced task that is not due is cleaned up by MediaOps Live). That callback executes whatever state the event has by then, so it could run the replacement early or remove its schedule.

Synchronize again once the task has been executed or removed. Only the scheduler tasks that MediaOps Live recognizes as its own are taken into account (the description `MediaOps Live Orchestration Event`, the script `ORC-AS-EventOrchestration` and its event list parameter), on any agent of the cluster, so an unrelated task that reuses the referenced agent and task ID does not hold the event back. A reference to a task that no longer exists, a stale reference, or a timestamped task that is not referenced does not hold the event back either. Moving the event to an earlier time or to the past is not refused: the event is left as it is and MediaOps Live executes it at its existing time, within seconds. The decision is made from the event as it was loaded and the time of saving, so a task that becomes due while the configuration is being mapped is preserved or refused instead of the event being handed off.

MediaOps Live evaluates "due" against its own clock while it saves, which can be a moment after Plan's last check, and it reports nothing back when it then keeps the old task: a Confirmed event stays behind with a task at another time, and a Draft event that has to be dispatched is marked as handed off but not dispatched. Plan reads the saved events back before dispatching anything. If an event that it changed still references its old task, the synchronization fails with an `InvalidOperationException` (logged as a synchronization failure) that names the events, and nothing is dispatched. This is reported, not repaired: MediaOps Live has no operation that replaces a task it considers due or that saves and dispatches atomically, so the event has to be corrected in MediaOps Live before the job is synchronized again.

Plan also validates the final set of events before saving: an event that must be triggered right away is not allowed to overtake an earlier event of the same job (pre-roll start, pre-roll stop, post-roll start, post-roll stop) that is preserved while MediaOps Live still has to execute it, for example the stop of a pre-roll without length. The synchronization is then refused with a `NotSupportedException` and nothing is saved. Earlier events that were already executed, that are Completed, Failed or being executed, or that are triggered by Plan as well, do not block it. A Confirmed event blocks it however long it is overdue: how long an event is overdue does not show that a scheduler callback cannot still execute it (callbacks of older versions have no limit, and a callback of a newer version can already be running), so only a state that MediaOps Live recorded settles it. Newer versions of MediaOps Live fail a Confirmed event that is still waiting more than 5 minutes after its time, which releases the later event on the next synchronization.

Preserving an event requires a MediaOps Live version that provides the preserving save (`SaveOrchestrationJobConfigurationPreservingEvents`). An older installed MediaOps Live (for example 1.2) only offers a save that rewrites every event of the job, including the ones Plan does not change, and it cannot be told to skip any of them. On such a version, synchronization keeps working through the regular save as long as every event that Plan leaves untouched is stable: Completed, Failed or Cancelled, or Confirmed and still at least the minimum scheduling time away. Events that are rescheduled, such as when a job is manually started or stopped, are still triggered. If an untouched event is being executed (Configuring), was handed off to its deferred script (Draft), or is Confirmed and already due, saving would roll its progress back, execute it again, or be rejected by MediaOps Live. The synchronization of that job then fails explicitly with a `NotSupportedException` (logged as a synchronization failure) and nothing is saved. This can be the case when a job is started or stopped while its pre-roll or post-roll is still being executed. Plan does not wait or retry, so on such a version that synchronization is skipped (for example the post-roll start is not triggered when the job is stopped during its pre-roll) until the next synchronization; update MediaOps Live to remove this limitation. The decision is checked against the event states loaded from MediaOps Live and against the clock sampled again right before saving, so an event that came due while the configuration was being mapped is preserved, refused or triggered, never silently rewritten.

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

Install `(slc)people_organizations` first through the People & Organizations DevPack's `InstallDomModules()` API. Workflow references definitions from that module, but the Plan DevPack does not install it.

The DevPack declarations are authoritative. Removed fields and section links are retained as soft-deleted metadata. Each module's DOM Manager is reinitialized after reconciliation. Errors propagate and completed writes are not rolled back.

Use the installer that matches the target's schema. The [2.0.X installer](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan/blob/2.0.X/Documentation/Advanced%20Topics.md#installing-the-dom-schema) does not declare Flow Rules and can soft-delete fields from a newer schema. This also applies when choosing a regression environment.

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

System capabilities are managed by MediaOps itself. Accessing `SystemCapabilities.ResourceType` creates the capability when it does not exist yet; this is the only way to create it. Creating, updating or deleting a system capability through `api.Capabilities` (`Create`, `CreateOrUpdate`, `Update` or `Delete`) fails with a `CapabilitySystemCapabilityError`.

## Next Steps

- **[Quick Reference](Quick%20Reference.md)** – Common snippets for repositories, querying, and resource management
- **[Getting Started](Getting%20Started.md)** – Installation and basic usage
