# QAOpsPackage

This project builds a **DataMiner QAOps Test Package** (`.dmtest`) for `Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan`. The legacy workflow builds the same project with `-p:DataMinerType=Package` to deploy the installer and Catalog prerequisites as a `.dmapp` before running the tests directly.

## What this package tests

QAOps executes the harvested [DevPack.Tests](../DevPack.Tests/) MSTest assembly. CI runs the same suite in simulation for **Unit Tests** and with a real-Agent connection for **Integration Tests**. [DevPack.UnitTesting](../DevPack.UnitTesting/) is its simulation support library.

The integration tests cover the MediaOps Plan API against a real DataMiner System, including:

- **Properties**: property definitions and values.
- **Resource Studio / RST**: resources, resource pools, capabilities, capacities, configurations, resource properties, and filtering behavior.
- **Workflow**: jobs, workflows, recurring jobs, scheduling properties, and job settings.

The QAOps credentials branch in `DevPack.Tests/RegressionTests/Config.cs` enables real-Agent mode and connects to `localhost` with the encrypted QAOps credentials.

## Execution and package contents

The QAOps target must run DataMiner 10.6.11 or later. For a local build, store an organization key that can download the Catalog prerequisites in the project's `skyline:sdk:dataminertoken` user secret. CI reads the key from the `SKYLINE__SDK__DATAMINERTOKEN` GitHub secret.

`TestPackageContent/qaops.config.xml` sets `PerformPackageInstallation` to `true`. QAOps runs [`QAOpsPackage.cs`](QAOpsPackage.cs) before starting the test pipeline. The current setup order is:

1. `InstallDefaultContent()` installs the embedded Catalog packages in filename order: Standard Data Model Registration, Categories, then the **full MediaOps Plan solution**.

   The solution release selected by `Range 2` runs its own installer and supplies the initial Plan and People & Organizations DOM schemas. Release `2.0.0`, for example, imports the shipped JSON schemas and seeds the same shared fixtures. The range does not pin that release or its installer behavior.

2. The `InstallDomModules()` extension from the Plan DevPack built from this checkout reconciles Properties, Relationships, Resource Studio, and Workflow on top of the deployed solution. It does not reconcile the People & Organizations schema.
3. The installer creates the `Job Types` and `Resource Pools` category scopes and the reserved `Job` relationship object type only if they are missing. It creates the reserved object type directly through DOM because the public API does not allow creating reserved names.

**Intentional overlap for now:** QAOps reconciles the Plan schemas after the full solution has already installed them. The fixture checks are fallbacks and skip entries that the solution already seeded. Keep this redundancy until provisioning ownership is clarified. These tests exercise the source-built DevPack on top of a full solution deployment, not a fresh DevPack-only installation.

Use a target and an embedded solution release compatible with the `2.0.X` schema. The DevPack under test does not include Flow Rules. Its installer can soft-delete fields from a newer schema, including one supplied by the embedded solution.

Test initialization and reconnects do not run this setup. Real-Agent quarantine tests require the `MediaOps_SRM_QuarantineHandling` callback to be configured on the target. Check what the selected solution release deploys and what the environment provides separately.

This package currently contains:

- the Standard Data Model Registration, Categories, and full MediaOps Plan solution packages declared in [`PackageContent/CatalogReferences.xml`](PackageContent/CatalogReferences.xml)
- `Scripts/Install.xml` and its dependencies in `Scripts/InstallDependencies`, including the Plan DevPack built from this checkout
- the harvested build output of `Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan.Tests`, including the library built from the checked-out source
- the [QAOps pipeline scripts](TestPackageContent/TestPackagePipeline/)

Visual Studio references the Plan DevPack project directly, and the solution builds the test project before the package. The install script compiles before it can install the embedded prerequisites. Because the SDK normally omits solution-library NuGet DLLs from `Scripts/InstallDependencies`, the package build stages the required DLLs from the active DevPack build and bundles them as direct assembly references.

## CI execution

[`Plan-CICD.yml`](../.github/workflows/Plan-CICD.yml) runs validation, builds `MediaOps Plan.UnitTests.slnf` with MSBuild, and runs the complete simulated suite with VSTest. This unit build harvests test output into the runner's temporary directory to avoid Windows path-length limits.

When [integration is required](../README.md#triggers-and-job-order), `USE_QAOPS` selects one backend. A **Plan CICD** dispatch can override the repository setting for that run with `use_qaops`:

- `true`: build the `.dmtest` and submit it with `dataminer-qaops test-run-and-wait`. The QAOps Bridge runs the harvested suite. See [QAOps configuration](../README.md#qaops-configuration).
- `false`: [Plan Regression](../.github/workflows/Plan-Regression.yml) builds the `.dmapp`, uploads it to the volatile Catalog, deploys it, and runs the same test DLL from Windows via SLNet. The QAOps PowerShell pipeline is not used. See [Legacy configuration](../README.md#legacy-configuration).

On Sunday at 01:00 UTC and on manual runs, [Plan Weekly](../.github/workflows/Plan-Weekly.yml) pins `main` for `MediaOps RT` and the highest numeric release branch for `MediaOps RC` before running QAOps on each. RT also runs legacy at the same commit after QAOps and any retry, even if QAOps failed or timed out. RC runs QAOps only. Both backends share the target's GitHub concurrency lock. The weekly summary links each **Plan CICD** attempt. A legacy retry includes a fresh deployment. See [Test results](../README.md#test-results) for the artifacts from each attempt.

The [execution script](TestPackageContent/TestPackagePipeline/2.TestPackageExecution.ps1) reports `pipeline_ExecuteMediaOpsPlanIntegrationTests` separately from individual MSTest cases. For a weekly QAOps retry, `TESTSFAILED` must include a failed MSTest case and an `Ok` for that marker, with no `Fail` for the same marker. `PowerShell Failure` and `General Phase Failure` are system messages and do not count as failed tests.

## What gets cleaned up after the run

The integration tests create and track test data, and the test cleanup code attempts to remove the objects it created, including:

- jobs and workflows
- properties and property setting collections
- resources and resource pools
- capabilities, capacities, configurations, and resource properties
- categories
- elements and services
- core resources and core resource pools

Cleanup is **best-effort**. If a delete or deprecate operation fails, cleanup continues with the remaining tracked objects. Some temporary data may remain until the QAOps test environment is discarded.

Test cleanup does not remove the installed Catalog packages, reconciled DOM schemas, or shared test fixtures.
