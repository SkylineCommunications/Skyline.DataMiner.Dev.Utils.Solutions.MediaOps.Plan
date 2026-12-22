# Packaging, compatibility and CI map

Load for public API compatibility, NuGet contents, DOM mappings, dependency versions, CI, runners and test discovery. Paths refer to this DevPack repository unless another repository is named.

## Build and artifact ownership

| Location | Purpose |
| --- | --- |
| [Core project](../../../../DevPack/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan.csproj) | Shared Plan API NuGet library, documentation and package assets |
| [Automation](../../../../DevPack.Automation/), [GQI](../../../../DevPack.GQI/), [Protocol](../../../../DevPack.Protocol/) | Context-adapter NuGet libraries referencing the local core project |
| [DevPack.UnitTesting](../../../../DevPack.UnitTesting/) | Simulation-support library; `GeneratePackageOnBuild` is false, and it is not itself a test suite |
| [DevPack.Tests](../../../../DevPack.Tests/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan.Tests.csproj) | MSTest suite and post-build harvesting of its output |
| [DevPack.ScaleTests](../../../../DevPack.ScaleTests/) | MSTest round-trip checks selected by the unit-test filter, not the QAOps package |
| [QAOpsPackage](../../../../QAOpsPackage/QAOpsPackage.csproj) | Builds a `.dmtest` for QAOps or a `.dmapp` for legacy deployment; both use the same installer and embedded Catalog prerequisites |
| [DevPack.Injector](../../../../DevPack.Injector/) | Manual executable/tool; inspect before use and do not run it during hosted review |
| [MediaOps Plan.slnx](../../../../MediaOps%20Plan.slnx), [Directory.Packages.props](../../../../Directory.Packages.props), [global.json](../../../../global.json) | Project selection, central package/transitive pinning and Skyline SDK version |

Projects target .NET Framework 4.8 (`net48`). The Windows unit job restores/builds [MediaOps Plan.UnitTests.slnf](../../../../MediaOps%20Plan.UnitTests.slnf) with MSBuild and runs the test assembly from each selected project with VSTest. The integration jobs set up .NET 10. The solution repository has different test projects and build settings.

Core/adapter Debug packaging can copy NuGet output to `C:\Skyline_Data\MyNugets\`. Prefer the existing Release CI path when checking builds and do not mistake a developer-machine output path for a hosted prerequisite.

## Public API and persisted contracts

- Review changed signatures, interfaces, defaults, overload resolution, enum/result semantics and exception behavior against the intended compatibility/release contract and affected consumers. Public callers can exist outside this repository.
- Follow public objects through handlers, validation, serialization and storage. API-only, binary-only and data-compatible changes are different claims.
- [Storage/DOM/Model](../../../../DevPack/Storage/DOM/Model/) contains generated schema-facing code and mappings. Stable module/field/behavior IDs and existing persisted objects must agree with the installed application schema. A fresh simulation cannot establish every upgrade path.
- [`InstallDomModules()`](../../../../Documentation/Advanced%20Topics.md#installing-the-dom-schema) reconciles only the four Plan-owned modules. On the main line, the Plan solution calls the PNO DevPack first, then the Plan DevPack. On the `2.0.X` line the solution imports JSON from `SLC-S-MediaOps/SetupContent/DOM/`. Check the installer at the relevant application release, especially before reconciling a target with a different schema.
- Do not require a local low-code app archive, scripts-only application package or Playwright project: those artifacts belong to external application repositories. Trace actual affected consumers through [solution-map](solution-map.md).

## Dependency and deployment contracts

- Read central versions, affected `.csproj` references, overrides/imports and resolved metadata for the exact revision/configuration. `Directory.Packages.props` also enables central transitive pinning.
- Resolve consumed package releases to producing commits with [GitHub source retrieval](github-source.md). Compare both versions for upgrades; do not use a later dependency branch as either release's evidence.
- NuGet version, assembly/file version, packaged DLL version and installed application version are not interchangeable. This repository's dependency declaration alone does not establish the DLL or solution installed on an Agent.
- The Plan application installer owns Plan/PNO deployment and its prerequisites. Installed Live can own its own binaries independently of Plan's fallback dependencies. Inspect version-matched installer ownership before reviewing runtime compatibility or proposing an overwrite.
- Live is optional. Installed binaries are not proof of an installed application or registered schema. Check the actual installation/capability boundary reached by the change.
- Verify core/adapter dependency agreement and inclusion of runtime assets where changed. A project reference, a NuGet reference, harvested test output and a deployed application artifact have different effects.
- Source-reading access is not private-feed restore access. Missing feed credentials are an execution limitation, not evidence that the dependency/version is invalid.

## CI entry points

- [Plan CICD](../../../../.github/workflows/Plan-CICD.yml) owns NuGet consolidation, tag/branch validation, simulated Unit Tests, the two integration backends, and gated publishing. [Plan Weekly](../../../../.github/workflows/Plan-Weekly.yml) dispatches it once per required target and backend combination, waits for the exact runs, and reports their results.
- [Plan Regression](../../../../.github/workflows/Plan-Regression.yml) is the legacy backend: volatile `.dmapp` deployment followed by VSTest from a Windows runner against the same target. A partial rerun that reuses a previous deployment attempt is rejected; rerun all jobs to redeploy before testing.
- [Internal DataMiner CICD NuGet Solution](../../../../.github/workflows/private-dataminer-cicd-internalnugetsolution.yml) separately calls Skyline's reusable master workflow. Read actual trigger/gate behavior instead of assuming every green workflow ran the same checks.
- [DevPack.Tests.runsettings](../../../../DevPack.Tests.runsettings) and [MSTestSettings.cs](../../../../DevPack.Tests/MSTestSettings.cs) configure runner/method parallelism. Check fixture isolation rather than infer isolation from a concurrency setting.
- [TestDiscovery.ps1](../../../../QAOpsPackage/TestPackageContent/TestHarvesting/TestDiscovery.ps1) copies harvested output; it does not prove nonempty test discovery.
- [The QAOps execution pipeline](../../../../QAOpsPackage/TestPackageContent/TestPackagePipeline/2.TestPackageExecution.ps1) runs the harvested Plan test assembly and publishes TRX results through the QAOps pipeline library.

## CI contracts to verify when affected

1. **Revision agreement:** check that the package and results use the tested source SHA in the Plan CICD summary. A pinned dispatch can test an earlier commit on that branch. On an approval-triggered run, the selected backend revalidates the open, non-draft, same-repository PR, target branch, and current-head approval before submission or deployment.
2. **Eligibility and target:** check the [trigger table](../../../../README.md#triggers-and-job-order). Scheduled and manual Plan Weekly runs pin one source commit per target: `main` on `MediaOps RT` and the highest numeric release branch on `MediaOps RC`. A manual Plan CICD run uses `target_env`. An ordinary PR or branch push does not run live regression.
3. **Backend selection:** `USE_QAOPS=true` selects QAOps; `false` selects legacy. A dispatch can override the variable through `use_qaops`. An invalid or missing effective value fails an eligible integration gate before either backend runs. For both weekly triggers, QAOps runs first. RT then runs legacy at the pinned SHA regardless of the QAOps result. RC runs only QAOps.
4. **Shared environment:** both backends use the same per-target queue, including both legacy jobs. After a QAOps timeout, RT legacy still enters that queue; the lock covers active GitHub jobs. The suite defaults to eight method workers; legacy CI uses two. Tests still need isolated data and cleanup.
5. **Discovery and freshness:** the test project harvests into `postbuild.generated`, then the package copies it to `tests.generated`. Verify current DLLs/dependencies and actual discovered/executed cases. The presence of a DLL is not proof of a nonempty run.
6. **Runtime readiness:** follow the [QAOps setup order](../../../../QAOpsPackage/README.md#execution-and-package-contents). The test package deploys Standard Data Model Registration, Categories, then the full Plan solution, whose installer supplies the PNO schema. The source-built DevPack then reconciles the four Plan-owned modules and the test package seeds any missing fixtures. Keep the overlap until provisioning ownership is clarified. Check the exact Catalog release embedded in the test package and distinguish what it installs from what the QAOps environment supplies separately, such as Live where required.
7. **Publishing:** non-alpha tags require **Integration Tests** to succeed. A stable tag must also be contained in the matching `<major>.<minor>.X` branch. Scheduled and manual regression runs do not publish NuGets.
8. **Results:** the **Integration Tests** summary records the target, source SHA, package version and both backend outcomes. Inspect `qaops-results-<attempt>` (JSON) or `legacy-results-<attempt>` (TRX). Plan Weekly retries a confirmed test failure once, with a fresh deployment for legacy. An incomplete result must keep the weekly run red. Distinguish failed assertions, inconclusive cases, no discovery and no execution.

For a CI/test bug fix, explain why old checks missed it and close the exact discovery/filter/execution/assertion gap. Repair selection of a sufficient existing regression test instead of adding a duplicate. Apply [the testing gate and real-environment execution boundary](testing.md).
