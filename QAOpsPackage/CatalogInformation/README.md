# MediaOps Plan API Tests

> [!IMPORTANT]
> This package is intended to run in **DataMiner QAOps**. It is a **test package**, not a production package.

## About

Use this package to check the **MediaOps Plan API against an installed Plan solution** on an isolated DataMiner System. QAOps runs the same MSTest suite used in simulation and reports results for the cases executed on the Agent.

## Key Features

- Verify property definitions and values.
- Test resource and resource pool behavior.
- Validate capabilities, capacities, and configurations.
- Test workflow and job behavior.

## Prerequisites

- DataMiner 10.6.11 or later.
- An isolated DataMiner QAOps test environment compatible with the MediaOps Plan `2.0.X` schema.

## Technical Reference

### Which components get installed

Before the tests start, QAOps installs Standard Data Model Registration, Categories, and the **full MediaOps Plan solution** in that order. The selected Catalog release supplies the Plan and People & Organizations DOM schemas. The test package then uses its bundled DevPack to reconcile the four Plan-owned modules and creates the `Job Types` and `Resource Pools` category scopes and the reserved `Job` relationship object type only if they are missing.

The two setup stages intentionally overlap for now, until it is clearer which package should provision each prerequisite. These tests run on top of a full solution deployment, not a DevPack-only installation.

### Which items remain in the System after a run

The installed dependencies, reconciled DOM schema, and shared test fixtures are not removed by test cleanup. Existing shared fixtures are preserved.

The tests attempt to remove the temporary objects they create and track. Cleanup is best-effort: some temporary data may remain if a cleanup operation fails.

For installer and schema details, see the package guide for the [main line](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan/blob/main/QAOpsPackage/README.md#execution-and-package-contents) or [2.0.X](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan/blob/2.0.X/QAOpsPackage/README.md#execution-and-package-contents).
