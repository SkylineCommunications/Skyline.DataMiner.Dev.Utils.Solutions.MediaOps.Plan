# Orchestration settings: configuration flag

## Status

**Implemented for ADO 50005.** This document records the design and the decisions behind it.

The rejected alternative, making the settings nullable, would have broken every consumer that reads `OrchestrationSettings` without a null check.

## Problem

In 1.6.X a workflow node did not get orchestration settings when it was added. The solution could tell three situations apart:

| Workflow-node settings | Solution behavior when a job is created |
|---|---|
| Not defined | Use the settings of the related resource pool. |
| Defined and populated | Use the node's settings instead of the pool's. |
| Defined and empty | Use no settings; do not fall back to the pool. |

In 2.0.X every owner always got an empty settings object that was stored in DOM. "Nothing configured here" and "configured, but empty" could no longer be told apart, so the fallback was lost.

## Design

`OrchestrationSettings` keeps being non-null and gets a settable flag:

```csharp
node.OrchestrationSettings.IsConfigured
```

The flag decides whether the settings are stored when their owner is saved. It applies to every owner: workflows, jobs, recurring jobs, resource pools and their nodes.

| State | `IsConfigured` | Values | After saving the owner |
|---|---:|---|---|
| No settings of its own | `false` | None | No reference on the owner and no settings DOM instance |
| Empty configuration | `true` | None | The owner references an empty settings instance |
| Populated configuration | `true` | Present | The owner references a populated settings instance |

The flag itself is not stored. The reference from the owner to its settings instance is the stored truth: an owner with a reference is read as configured, an owner without one as not configured.

## Rules

### Changing the flag

- New settings are not configured.
- `Add*` and `Set*` mark the settings as configured, also when `Set*` receives an empty collection.
- `Remove*` and reading never change the flag. Configured settings that lose their last value stay configured and are stored empty.
- Setting `IsConfigured` to `false` removes all values at once. Settings that are not configured never hold values.
- The flag is part of `Equals` and `GetHashCode`, so switching between "not configured" and "configured and empty" is tracked as a change.

### Saving

| Transition | What saving does |
|---|---|
| Not configured, stays not configured | Nothing is stored. |
| Not configured to configured | The settings instance is created and the owner references it. |
| Configured, stays configured | The settings instance is updated, as before. |
| Configured to not configured | The owner is saved without the reference, then the settings instance is deleted. |

Saving an owner also deletes the settings instance of a node that left its node graph. A node that was removed from or swapped out of a running job is kept in the graph as history, so it keeps its reference and its settings. Those are deleted together with the job.

The settings a stored owner references are captured before the changes are merged into it. After the owner is written, every captured instance that the saved owner no longer references is deleted.

### Concurrent changes

The owner and its settings are separate DOM instances, so the conflict check of the owner does not see a change to its settings. Before anything is written, every settings instance that the merged owner no longer references is compared with the instance as the caller read it. When someone else saved a change to it in the meantime, the owner is rejected with an `OrchestrationSettingsValueAlreadyChangedError` and nothing is deleted. This covers settings that are no longer configured and the settings of a node that left the node graph. Settings the caller never read are not compared.

### Deleting is a separate write

The owner and its settings are separate DOM instances and there is no transaction over both.

- The settings instance is deleted after the owner was saved, so an owner never references a deleted instance.
- If the delete fails, the save still succeeds. The failure is logged and the instance stays behind unused.
- Settings instances are created before their owner is written. When the owner is then not written, the instances created for it are deleted again.
- There is no retry. Instances left behind this way are harmless: nothing references them.

### Copying

Copying keeps the flag. Settings that are not configured are copied as not configured, an empty configuration as an empty configuration.

This holds for `Duplicate`, `Job.FromWorkflow`, `Job.FromRecurringJob`, `RecurringJob.FromJob` and `NodeBase.CopyOrchestrationSettingsFrom`. `NodeGraph.Swap` only retargets references and never changes the flag.

### Reading

- The flag is known without loading the settings: stored settings are configured until they are loaded and cleared. Lazy loading per owner is unchanged.
- A reference to a settings instance that no longer exists is read as an empty configuration, as before. It counts as configured, so it never silently turns into a fallback.
- The configuration state stays `NoParametersDefined` for settings that are not configured and for an empty configuration.

## Fallback is client policy

`IsConfigured == false` only says that the owner has no settings of its own. The API never falls back to other settings.

The MediaOps solution decides what that means:

- A workflow node without settings follows its resource pool: the pool's settings are taken over when a job is created from the workflow.
- A job node always gets a stored configuration in the solution's own flows, also when it is empty.

The API does not enforce the second point. Other consumers can create job nodes without settings.

## Compatibility

### Compared with 1.6.X

Adding a node no longer stores settings for it, which is how 1.6.X behaved. The temporary IOData representation of 1.6.X was only used by the solution and is not restored.

### Compared with released 2.0.X

No public member was removed or changed. One behavior changed:

- An owner or node whose settings were never touched is now saved without settings. In 2.0.X it was saved with an empty configuration.
- A consumer that relied on that empty configuration must set `IsConfigured = true`.
- Existing code that adds or sets values keeps working, because that marks the settings as configured.

Data stored by 2.0.X is read unchanged: every stored configuration, also an empty one, is read as configured. Nothing is migrated.

An application that still writes with an older DevPack version does not know the flag. When it saves an owner that has no settings, it stores an empty configuration again.

## Known limits

- After removing settings, continue with the object returned by `Update`. An object that was saved before still refers to the removed settings, so configuring that object again and saving it does not store them reliably.
- Settings instances that earlier versions left behind for removed nodes are not cleaned up.
- Adding the same node object to the node graphs of two owners is not supported. Both owners then reference the same settings instance, so changing or removing it through one owner also affects the other.
- A negated filter on job-level capabilities, capacities or configurations only matches jobs whose stored settings hold parameter values. A job without settings is left out, just like a job with an empty configuration. Before this change an untouched job was stored with an empty configuration, so the results of these filters do not change.
