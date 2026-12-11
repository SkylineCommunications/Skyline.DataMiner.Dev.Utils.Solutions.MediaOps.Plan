# Solution map

Read this for every review. Unqualified paths refer to `Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan`, not the Plan application solution. This is a search map, not a frozen API specification.

## Goal and execution model

MediaOps connects operational planning with execution against media infrastructure. Plan describes resources, reusable workflows, timed jobs and recurring series. Live can execute the resulting automation and connectivity. People & Organizations (PNO) and Categories supply related models used across the applications.

This repository owns the reusable Plan API. Direct consumers do not have to pass through the application's UI:

```text
Automation / connector / GQI / IConnection consumer
  -> context adapter / connection extension -> IMediaOpsPlanApi
  -> repositories -> handlers + validation + reference resolution
  -> DOM + core resources/reservations + optional Live configuration
```

DOM is the DataMiner object model used for persisted solution data. Core resource/reservation management, API objects, persisted DOM objects, query projections and Live events are related representations, not interchangeable objects. Trace the conversions and ownership at the changed boundary.

Plan and Live are independently usable. A referenced or deployed Live DLL does not establish that the Live solution is installed. Verify installation checks before reviewing optional functionality.

## Local ownership

| Project or location | Owns |
| --- | --- |
| [DevPack/API](../../../../DevPack/API/) | `IMediaOpsPlanApi`, objects, repositories, handlers, validators, configuration/reference resolution and querying |
| [DevPack/Storage](../../../../DevPack/Storage/) | Plan-owned DOM schema declarations, DOM models/mappings/helpers, and core resource/reservation storage helpers/caches |
| [DevPack/Tools](../../../../DevPack/Tools/), [logging](../../../../DevPack/Logging/), [exceptions](../../../../DevPack/Exceptions/) | Connection/runtime helpers, locking, logging and typed error/bulk-result contracts |
| [DevPack.Automation](../../../../DevPack.Automation/) | NuGet library adapting `Engine`/`IEngine` to the shared API |
| [DevPack.GQI](../../../../DevPack.GQI/) | NuGet library adapting `GQIDMS` to the shared API, not a standalone GQI data source |
| [DevPack.Protocol](../../../../DevPack.Protocol/) | NuGet library adapting `SLProtocol` to the shared API, not a connector/protocol definition |
| [DevPack.UnitTesting](../../../../DevPack.UnitTesting/) | Simulation, connection/message handling, in-memory stores and query support; not an executable test suite |
| [DevPack.Tests](../../../../DevPack.Tests/) | MSTest API/domain tests, simulation-specific tests and tests that can use a real DataMiner Agent |
| [DevPack.ScaleTests](../../../../DevPack.ScaleTests/) | Simulation tests counting round-trips for DevPack reads used by resource-pool routes; not HTTP endpoint tests |
| [QAOpsPackage](../../../../QAOpsPackage/) | QAOps `.dmtest`, test-output harvesting and execution pipeline; also builds the `.dmapp` used by legacy regression |
| [DevPack.Injector](../../../../DevPack.Injector/) | Manual executable/tool; not the test runner or the application installer |

The projects target `net48`. The core and adapter projects are libraries; `DevPack.Injector` is an executable. [MediaOps Plan.slnx](../../../../MediaOps%20Plan.slnx) selects the projects. The package ID prefix is `Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan`; the namespace is `Skyline.DataMiner.Solutions.MediaOps.Plan`.

There are no local application scripts, low-code app archives, Playwright projects or full Plan application installer. Do not apply those projects' review/runner instructions to these libraries merely because an adapter uses the same runtime API.

## Ownership across repositories

Choose the column that matches the development line being reviewed. Use each repository's `main` branch or its highest numeric `<major>.<minor>.X` branch; the RC links below identify the current lines. For a specific published dependency or installed application, use the [producing commit](github-source.md#resolve-the-version-before-reading-behavior).

| Repository and source entry point | Main-line reference | RC reference |
| --- | --- | --- |
| Plan DevPack (this repository): public API, handlers and validators | [main](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan/tree/main/DevPack/API) | [2.0.X](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan/tree/2.0.X/DevPack/API) |
| Plan solution: `MediaOpsCommon/`, shared scripts and GQI, `SolutionInstallerTools/`, `SLC-S-MediaOps/`, integration and Playwright tests | [main](https://github.com/SkylineCommunications/SLC-S-MediaOps.Plan/tree/main/MediaOpsCommon) | [2.0.X](https://github.com/SkylineCommunications/SLC-S-MediaOps.Plan/tree/2.0.X/MediaOpsCommon) |
| Live DevPack: core API, orchestration and mediation; `Skyline.DataMiner.MediaOps.Live.Plan/` and `Skyline.DataMiner.MediaOps.Live.Tests/` | [main](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Live/tree/main/Skyline.DataMiner.MediaOps.Live) | [1.2.X](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Live/tree/1.2.X/Skyline.DataMiner.MediaOps.Live) |
| Live solution: event execution, sliding-window scheduler, VSG apps and deployment | [main](https://github.com/SkylineCommunications/SLC-S-MediaOps.Live/tree/main/ORC-AS-EventOrchestration) | [1.2.X](https://github.com/SkylineCommunications/SLC-S-MediaOps.Live/tree/1.2.X/ORC-AS-EventOrchestration) |
| PNO DevPack: API, people/team mappings to Plan, `DevPack/Storage/` and `DevPack.Tests/` | [main](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.PeopleAndOrganizations/tree/main/DevPack/API) | [1.0.X](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.PeopleAndOrganizations/tree/1.0.X/DevPack/API) |
| Categories DevPack: scopes, hierarchy, membership, queries, cache and tests | [main](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.Categories/tree/main/Skyline.DataMiner.Utils.Categories/API) | [1.3.X](https://github.com/SkylineCommunications/Skyline.DataMiner.Dev.Utils.Solutions.Categories/tree/1.3.X/Skyline.DataMiner.Utils.Categories/API) |
| Categories solution: management script, `CAT-GQIDS-Categories/`, package and application tests | [main](https://github.com/SkylineCommunications/SLC-LCA-Categories/tree/main/CAT-AS-CategoriesManagement) | [1.3.X](https://github.com/SkylineCommunications/SLC-LCA-Categories/tree/1.3.X/CAT-AS-CategoriesManagement) |

The declared Live and Categories versions are in [Directory.Packages.props](../../../../Directory.Packages.props); inspect affected projects for actual references and overrides. Other DataMiner/SDM/DOM/locking dependencies matter only when the changed execution path reaches their contracts. Do not assume all related packages, applications or consumers use the same release number.

## Route a change

| Starting point | Next places to inspect |
| --- | --- |
| Resource/pool/capability/capacity/configuration API | [Resource Studio](plan.md#resource-studio), `API/{Objects,Repositories,Handlers}/ResourceStudio/`, relevant usage validators, `DevPack.Tests/RST/` |
| Workflows, node graphs, connections, clone/remap | [Workflows](plan.md#workflows-and-node-graphs), `API/Objects/Workflow/`, handlers/repositories, graph validators, `DevPack.Tests/Workflow/` |
| Jobs, timing, lifecycle, recurrence | [Scheduling](plan.md#scheduling), job DOM/core/Live handlers, validators and workflow tests; solution callbacks when reached |
| Configuration, references, properties or relationships | [Configuration and shared contracts](plan.md#configuration-and-shared-contracts), linking/storage code and matching `Generic/`, `Properties/`, `Relationships/` tests |
| Filters, paging, sorting, persisted/query conversions | [Queries and persistence](plan.md#queries-and-persistence), `API/Querying/`, `Storage/`, domain query/filter tests and simulation translators |
| Automation/GQI/Protocol extension | [API entry points and adapters](plan.md#api-entry-points-and-adapters), connection extension, actual runtime caller and package references |
| Orchestration, Live events or VSG references | [Live](live.md), both sides of the actual boundary, orchestration and job simulation tests |
| Externally managed resources/pools or PNO ownership | [PNO](people-and-organizations.md), consumer mappings and affected Plan contracts |
| Categories or scope membership | [Categories](categories.md), local category handlers and dependency implementation |
| Project/package/dependency/DOM mapping/CI changes | [Packaging and CI](packaging-and-ci.md), affected consumers and test enablement |
| Test-only or simulation changes | [Testing](testing.md), production behavior claimed by the test and other users of the simulation |

The routes above use paths below `DevPack/` unless a project is named explicitly. Follow current symbols and project references; an old-looking namespace alone does not prove a legacy package dependency.

## Source and version discipline

1. Review local source/tests at the PR base/head. Do not replace changed Plan code with this repository's previously released NuGet source.
2. Resolve external dependency versions at those revisions and read their implementation/tests at the producing commits. For external consumers, establish the supported/relevant consumer release and its Plan dependency; distinguish released compatibility from an explicitly coordinated future change.
3. Distinguish the NuGet dependency, packaged DLL and installed application version. This library does not own the complete application's installation/upgrade path.
4. Prefer PR intent, applicable API/product documentation, version-matched source and executable tests over historical notes. An implementation bug is not made correct just because existing code does it.
5. Do not treat roadmap features, draft designs or old examples as requirements. Missing external access/provenance means an unverified boundary, not a speculative defect.
6. Hosted review does not inherit local paths or private repository access. [Verify access in the hosted session](github-source.md#access-through-the-hosted-github-mcp-server) and respect the public repository's confidentiality boundary.

## Documentation and provenance

- Local [getting started](../../../../Documentation/Getting%20Started.md), [quick reference](../../../../Documentation/Quick%20Reference.md) and [advanced topics](../../../../Documentation/Advanced%20Topics.md) are navigation/contract context. Check examples against the PR's implementation.
- [Public MediaOps documentation source](https://github.com/SkylineCommunications/dataminer-docs/tree/main/solutions/standard_solutions/MediaOps) covers Plan/Live applications, development and tutorials. Pin a document revision when using its content as evidence.
- Internal Plan/Live/PNO documentation in `SkylineCommunications/internal-docs` is optional, permission-sensitive historical context. It is not automatically needed or safe to quote in this public repository.

The Plan solution has separate review guidance for [main](https://github.com/SkylineCommunications/SLC-S-MediaOps.Plan/blob/main/.github/skills/code-review/SKILL.md) and [2.0.X](https://github.com/SkylineCommunications/SLC-S-MediaOps.Plan/blob/2.0.X/.github/skills/code-review/SKILL.md). Its application tests and deployment jobs are not part of this DevPack's CI.
