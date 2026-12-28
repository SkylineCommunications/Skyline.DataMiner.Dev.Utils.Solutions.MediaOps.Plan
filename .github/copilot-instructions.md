# MediaOps Plan DevPack repository instructions

This repository delivers the reusable MediaOps Plan .NET Framework 4.8 API, Automation/GQI/Protocol adapters, simulation support, and API tests. The NuGet package prefix is `Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan`; the C# namespace is `Skyline.DataMiner.Solutions.MediaOps.Plan`. Application scripts, low-code apps, and solution installation belong to separate repositories.

## Pull request reviews

For every code review, use [the code-review skill](skills/code-review/SKILL.md), its [solution map](skills/code-review/references/solution-map.md) and [testing gate](skills/code-review/references/testing.md). Load domain references for the changed behavior.

- **Complete the entire PR in the first review.** Trace every semantic change through callers, contracts, dependencies and tests. Perform an omission sweep before publishing all substantiated findings together. No sampling, early stopping, finding caps or deferred checks; identify blocked scope as incomplete.
- Read the PR intent first. Review changes introduced by this PR; formatting and unchanged pre-existing behavior are context. Prioritize correctness, then consistency, then best practices.
- Apply the [skill-reference freshness check](skills/code-review/SKILL.md#skill-reference-freshness) on every PR. Verify links and factual guidance against source; distinguish drift introduced by the PR from pre-existing maintenance.
- Check public API, serialized/persisted data, query, and adapter compatibility at affected boundaries. Do not assume application UI restrictions protect direct API callers.
- Require meaningful automated coverage for every new or changed nontrivial/business behavior. Every bug fix must explain why existing tests missed it and close that exact gap.
- **Leave test remarks for all new tests and behavior coverage changes, even without findings.**
- **An immediate rerun of the same completed scope must produce zero new remarks.** Follow-ups verify fixes and review new semantic changes and their effects. New findings must be caused by those changes; do not reopen completed scope for previously missed issues.
- Retrieve prior findings, replies, resolutions and reviewed-head SHAs through GitHub MCP. Keep unresolved findings in their original threads. Never repeat findings explicitly declined or resolved without a relevant fix; deduplicate by root cause and behavior. Missing history means incomplete verification.
- Keep each finding to one short, actionable paragraph: location, trigger, consequence and smallest correction. Prefer existing helpers and root-cause fixes. Concision limits wording, never coverage or finding count.

Review this repository's implementation and tests at the PR base/head. For current cross-repository context, use each repository's `main` or latest numeric `<major>.<minor>.X` branch, as shown in the [ownership map](skills/code-review/references/solution-map.md#ownership-across-repositories). For claims about a published package or deployed solution, [resolve its producing commit](skills/code-review/references/github-source.md).

For live regression evidence, read the **Integration Tests** summary and the selected QAOps or legacy results for the tested SHA and environment. Scheduled and manual **Plan Weekly** runs pin one SHA per target (`main`/RT and the highest numeric release branch/RC) before starting QAOps. RT then runs legacy at the same SHA regardless of the QAOps result; RC runs QAOps only. The weekly summary links each attempt and fails if any of the three cases fails or is incomplete. Hosted review must not deploy or start real-Agent tests.

For weekly regression changes, run the [local orchestration tests](../README.md#triggers-and-job-order). Before treating a QAOps failure as retryable, check the [per-attempt results](../README.md#test-results) for `TESTSFAILED`, a failed MSTest case, and an unambiguous `Ok` from the execution marker.
