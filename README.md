# Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan

This repository contains the public API of the `Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan` NuGet package (C# namespace `Skyline.DataMiner.Solutions.MediaOps.Plan`), used when developing custom solutions based on the MediaOps.PLAN solution.

## Installation

Add the NuGet package to your solution:

```bash
dotnet add package Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan
```

If you already have an `IConnection`, the core package is sufficient. To call `GetMediaOpsPlanApi()` directly on a runtime context, add the matching adapter:

- Automation scripts: [Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan.Automation](DevPack.Automation/README.md)
- Connector QActions: [Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan.Protocol](DevPack.Protocol/README.md)
- GQI ad hoc data sources and custom operators: [Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan.GQI](DevPack.GQI/README.md)

> [!NOTE]
> This library targets `.NET Framework 4.8`.

Adding the NuGet package or creating an API client does not install the DOM schema. Deployment code calls the `InstallDomModules()` extension from `Skyline.DataMiner.Solutions.MediaOps.Plan.API` on a client created by the Plan DevPack. It reconciles only Properties, Relationships, Resource Studio, and Workflow.

When deploying both schemas through the DevPacks, install People & Organizations first. See [Installing the DOM schema](Documentation/Advanced%20Topics.md#installing-the-dom-schema) for both steps and the `2.0.X` compatibility requirements.

## Documentation

| Document | Description |
| -------- | ----------- |
| [Getting Started](Documentation/Getting%20Started.md) | Installation, prerequisites, and the core concepts (resources, jobs, workflows, recurring jobs, node graphs, properties, relationships) |
| [Quick Reference](Documentation/Quick%20Reference.md) | Copyable snippets for every repository: CRUD, job/recurring job lifecycle, node graphs, properties, relationships, querying, and synchronization |
| [Advanced Topics](Documentation/Advanced%20Topics.md) | State machines, job timing rules, configuration state, data references, eligible resources, SRM synchronization, logging, and installation checks |

External resources:

- [DataMiner Docs](https://docs.dataminer.services/) - Official DataMiner documentation

## CI/CD pipeline

### Triggers and job order

[Plan CICD](.github/workflows/Plan-CICD.yml) starts with **Validate NuGets** and **Validate Tag Matches Branch**. Afterwards, **Unit Tests** runs the weekly orchestration tests and the simulated MSTest suite in `MediaOps Plan.UnitTests.slnf` on Windows. To run the orchestration tests locally, install the workflow parser with `python -m pip install PyYAML==6.0.3`, then run `python -m unittest discover -s .github/scripts` from the repository root.

| Trigger | Live regression | Skyline CICD and NuGet publishing |
| --- | --- | --- |
| Current-head approval or push to an approved PR targeting `main`[^approval] | `MediaOps RT` | None |
| Current-head approval or push to an approved PR targeting a `*.*.X` branch[^approval] | `MediaOps RC` | None |
| Other PR events or targets | None | None |
| Manual **Plan CICD** run | The `target_env` input | None |
| Sunday at 01:00 UTC or manual **Plan Weekly** run | `MediaOps RT`: QAOps then legacy; `MediaOps RC`: QAOps only | None |
| Push to `main` or `*.*.X`, including a merge | None | Skyline CICD build only |
| Push of a prerelease tag containing `-alpha` | None | Skyline CICD, followed by GitHub Packages publish |
| Push of another prerelease tag | `MediaOps RC` | Skyline CICD builds and publishes to GitHub Packages after regression passes |
| Push of a stable release tag[^stable-tag] | `MediaOps RC` | Skyline CICD builds and publishes to nuget.org after regression passes |

[^approval]: PR regression requires an open, non-draft PR from this repository. An approval starts regression on the current head; each subsequent push runs regression while an approval remains active. The selected backend rechecks the PR, its target branch, and the approval before submitting or deploying the package. Each run tests the test-merge commit for its own event.

[^stable-tag]: The tagged commit must be contained in the matching `<major>.<minor>.X` branch. It can be the branch head or an earlier commit on that branch.

[Plan Weekly](.github/workflows/Plan-Weekly.yml) runs on Sunday from the default branch (`main`). You can also start it from **Actions > Plan Weekly > Run workflow**. For either trigger, RT and RC independently pin a commit before starting QAOps: `main` for RT and the highest numeric `<major>.<minor>.X` branch for RC. A missing RC branch affects RC only. Both branches need the **Plan CICD** dispatch inputs `use_qaops` and `source_sha` and the corresponding regression workflow and scripts.

On RT, legacy runs at the pinned SHA after the QAOps case ends, including any retry. A rejected QAOps dispatch, a failed test, or a timeout still allows RT legacy to run. Canceling Plan Weekly stops further dispatches. To run legacy on RC, start **Plan CICD** directly with `target_env: MediaOps RC` and `use_qaops: false`.

The weekly summary links each child attempt and reports **passed**, **passed on retry**, **failed**, or **incomplete**. A confirmed test failure retries only that target and backend, once, at the same commit and package version. Legacy redeploys before retesting. Prerequisite failures, canceled children, and unconfirmed results do not trigger a retry. Both weekly triggers require all three cases to pass and mark RC legacy **not scheduled**.

The [Internal DataMiner CICD NuGet Solution workflow](.github/workflows/private-dataminer-cicd-internalnugetsolution.yml) runs separately for branch pushes, PRs, and manual runs.

## Regression testing

The repository has one runnable C# MSTest suite. CI runs it in simulation for unit tests and against a real DataMiner System with MediaOps Plan deployed for integration tests.

| Project | Purpose |
| --- | --- |
| [DevPack.Tests](./DevPack.Tests) | API and integration tests for properties, resources and resource pools, jobs, workflows, recurring jobs, relationships, querying, and orchestration. |
| [DevPack.UnitTesting](./DevPack.UnitTesting) | Support library used by `DevPack.Tests` for the in-memory DataMiner connection, stores, and test helpers. It is not a second test suite. |
| [QAOpsPackage](./QAOpsPackage/README.md) | Packages the suite for QAOps or builds the installer used by the legacy workflow. |

### CI execution

On runs that [require live regression](#triggers-and-job-order), the repository variable **`USE_QAOPS`** selects the integration backend by default. A **Plan CICD** dispatch can override it for that run through `use_qaops`; the default, `repository`, uses the variable. Plan Weekly sets the backend explicitly for each dispatch:

- `true`: **QAOps Integration Tests** (`qaops_integration_tests`).
- `false`: **Legacy Integration Tests** (`legacy_integration_tests`), using [Plan Regression](./.github/workflows/Plan-Regression.yml).

The effective value must be exactly `true` or `false`. A missing or invalid value fails the integration gate without starting either backend. Unit/build-only runs are unaffected. A Plan CICD run does not switch backends if the selected backend fails. Both backends use the automatic `GITHUB_TOKEN` to read GitHub Packages and recheck PR approval.

By default, Plan CICD tests the event commit. For a pinned dispatch, `source_sha` must be a full commit SHA in the dispatched branch's history, with the same `Plan-CICD.yml` and `Plan-Regression.yml` contents as the dispatch commit.

### QAOps configuration

Configure the **QAOps Integration Tests** job as follows:

| Configuration | Name | Purpose |
| --- | --- | --- |
| Environment variable | `QAOPS_CONFIGURATION_ID` | Selects the QAOps target. |
| Environment variable | `QAOPS_TEST_SUITE_ID` | Selects the QAOps test suite. |
| Environment secret | `QAOPS_TOKEN` | Authorizes the QAOps run. |
| Repository/organization secret | `SKYLINE__SDK__DATAMINERTOKEN` | Downloads Catalog dependencies while building the package. |

The QAOps job uses a Windows runner and .NET 10. Tests on the target get their DataMiner credentials from the [QAOps Bridge](./QAOpsPackage/README.md#what-this-package-tests).

### Legacy configuration

Configure the deploy and test jobs in **Plan Regression** as follows:

| Configuration | Name | Purpose |
| --- | --- | --- |
| Environment secret | `DATAMINER_TOKEN` | Deploy job: private volatile upload and deployment. The key must target the same System as `DATAMINER_HOST`. |
| Environment secrets | `DATAMINER_USERNAME`, `DATAMINER_PASSWORD` | Test job: DataMiner test authentication. |
| Environment variable | `DATAMINER_HOST` | Test job: SLNet host reachable from the Windows runner. |
| Environment variable (optional) | `DATAMINER_DOMAIN` | Test job: authentication domain. Defaults to empty. |
| Repository/organization secret | `SKYLINE__SDK__DATAMINERTOKEN` | Deploy job: Catalog dependency downloads during the package build. |

The test job sets `CRED_PREFIX=DATAMINER` and `MEDIAOPS_PLAN_USE_REAL_DMA=true`. It sets `MEDIAOPS_PLAN_LEGACY_RC_RUN=true` only for `MediaOps RC`.

### Test results

The **Integration Tests** job summary identifies the backend, target environment, source SHA, package version, and both backend outcomes. The selected backend must succeed; the other is skipped.

- **QAOps:** [View QAOps results](https://qaops-skyline.on.dataminer.services/app/8f36715b-d50d-4463-9d2d-c38170929ee4/Configurations) for `QAOPS_CONFIGURATION_ID`, or download the `qaops-results-<attempt>` JSON artifact.
- **Legacy:** inspect the **Legacy Integration Tests** job logs or download the `legacy-results-<attempt>` TRX artifact.

Each attempt retains its results for 14 days when available. On pinned dispatches, **Integration Tests** also publishes `weekly-result-<attempt>`. Plan Weekly uses it to verify the target, backend, tested SHA, and outcome.

Plan Weekly retries a QAOps run with `TESTSFAILED` only if an MSTest case failed and the runner [reported successful completion](QAOpsPackage/README.md#ci-execution). A missing, failed, or conflicting runner result leaves the attempt **incomplete**. For legacy, a retry requires a successful deployment on that attempt and a failed test recorded in the TRX.

`ElementResourceImport`, `FunctionResourceWithElementLinkImport`, and `HappyPathCrud_ElementLink` report **Inconclusive** when the `Generic Camera` connector is absent on QAOps or in a legacy `MediaOps RC` run. A missing connector fails these tests on legacy `MediaOps RT` and other legacy targets. If the connector is present, the tests run normally.

Local results are stored at the repository root unless `-ResultsRoot` overrides it:

```text
TestResults\<yyyyMMdd-HHmmss-fff>-<pid>[-<name>]\
```

Completed sessions contain `run.json`, a copy of the runsettings file (`test.runsettings`), `iterations.csv`, `test-results.csv`, `summary.csv`, and `class-summary.csv`. A build also produces `build.log`. Each `iteration-0001`-style subfolder contains `console.log` and `results.trx`; `-Diagnostics` adds `vstest.log`.

Summary durations are summed or averaged test durations, not parallel wall-clock time. Use `run.json` and `iterations.csv` for elapsed session and iteration times.

## Local test setup

### Prerequisites

- Windows with PowerShell 7+.
- A .NET SDK and .NET Framework 4.8 targeting support.
- Visual Studio or Visual Studio Build Tools with MSBuild support for `.slnx` solutions and `vstest.console.exe`. The runner finds these tools on `PATH` or through `vswhere`.
- Access to the repository's NuGet feeds.

Simulation does not require a running DataMiner System. Real-Agent runs require a reachable test System with MediaOps Plan and its prerequisites deployed, plus credentials with permission to create, modify, and remove test data. Use an isolated test environment, not production.

### Connection configuration

Tests load user secrets associated with `DevPack.Tests`, followed by environment variables. Environment variables override user secrets. Connection settings are used for real-Agent runs.

Run these commands from the repository root, replacing the placeholders:

```powershell
dotnet user-secrets set "CRED_PREFIX" "DATAMINER" --project .\DevPack.Tests
dotnet user-secrets set "DATAMINER_HOST" "<HOSTNAME>" --project .\DevPack.Tests
dotnet user-secrets set "DATAMINER_USERNAME" "<USERNAME>" --project .\DevPack.Tests
dotnet user-secrets set "DATAMINER_PASSWORD" "<PASSWORD>" --project .\DevPack.Tests
```

`DATAMINER_DOMAIN` is optional and defaults to an empty string. Without `CRED_PREFIX`, tests use the current Windows credentials. `DATAMINER_HOST` defaults to `localhost`.

A detected QAOps Bridge takes precedence over local settings, forces real-Agent mode, and connects to `localhost` using encrypted QAOps credentials.

## Running tests

Run the following commands from the repository root in PowerShell 7+.

### Simulated unit tests

```powershell
.\DevPack.Tests\Run-Tests.ps1
```

### Real-Agent integration tests

Configure the connection settings first, then run:

```powershell
.\DevPack.Tests\Run-Tests.ps1 -UseRealDma
```

The runner explicitly sets `MEDIAOPS_PLAN_USE_REAL_DMA` for the selected mode. When running outside the runner, for example in Test Explorer, set this user secret or environment variable to `true` to use a real Agent; otherwise simulation is the default. QAOps Bridge detection still takes precedence.

### Runner options

The [test runner](./DevPack.Tests/Run-Tests.ps1) supports:

| Option | Purpose |
| --- | --- |
| `-UseRealDma` | Run against a real DataMiner Agent instead of simulation. |
| `-Executions 5` | Run five iterations. The default is one. `-MaxIterations` is an alias. |
| `-TestFilter "FullyQualifiedName~Workflow"` | Select tests with a native VSTest filter expression. This is not folder or wildcard matching. |
| `-Name "workflow"` | Label the session and append the name to its results folder. |
| `-Hours 8` | Repeat for the specified duration. |
| `-Until (Get-Date).AddDays(1)` | Repeat until the specified local time. |
| `-NoBuild` | Skip restore/build and use existing binaries for the selected configuration. |
| `-Configuration Debug` | Select `Debug` instead of the default `Release`. |
| `-ResultsRoot ".\TestResults"` | Override the results directory; the default is `TestResults` at the repository root. |
| `-SettingsPath ".\DevPack.Tests.runsettings"` | Select a runsettings file; this repository-level file is the default. |
| `-Diagnostics` | Add VSTest runner diagnostics, not DataMiner API-call tracing. |

`-Hours` and `-Until` are mutually exclusive. A time limit repeats tests until the deadline unless an explicit `-Executions` limit is reached first. An active iteration finishes normally when the time limit is reached.

The runner builds once unless `-NoBuild` is supplied. Test failures are recorded without stopping subsequent iterations; the final exit code is nonzero if any iteration fails. See [Test results](#test-results) for the session files.

## Adding or maintaining tests

Use the [QAOps package reference](./QAOpsPackage/README.md) for package contents, CI execution, and cleanup expectations.

- Reuse existing test classes and the shared [test context](./DevPack.Tests/RegressionTests/TestContextManager.cs) and [object creator](./DevPack.Tests/RegressionTests/TestObjectCreator.cs).
- Keep test data isolated: the suite defaults to eight method-level workers, and legacy CI uses two.
- Dispose the object creator through the existing cleanup patterns so tracked objects are removed. Cleanup is best-effort: failed delete or deprecate operations can leave test data behind.
- Cover behavior in simulation where supported. Use the selected integration backend to validate behavior that requires a real DataMiner Agent.
- When adding or removing tests, verify discovery in the QAOps package.
