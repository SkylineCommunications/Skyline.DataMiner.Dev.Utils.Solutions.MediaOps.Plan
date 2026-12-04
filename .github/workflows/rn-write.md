---
description: |
  Proposes a plain-language release note from the PR diff and linked issues.
  It runs when a PR from the same owner is marked ready for review, is merged,
  or receives the rn-request label after merging. The PR comment includes a
  machine-readable anchor for downstream publication.

on:
  pull_request_target:
    types: [closed, labeled, ready_for_review]
  skip-bots: ["dependabot[bot]", "github-actions[bot]"]
  reaction: eyes

checkout: false

if: >
    github.event.pull_request.head.repo.owner.login == github.repository_owner &&
    (
      (github.event.action == 'closed' && github.event.pull_request.merged == true) ||
      (github.event.action == 'labeled' && github.event.label.name == 'rn-request' && github.event.pull_request.merged == true) ||
      github.event.action == 'ready_for_review'
    )

permissions:
  copilot-requests: write
  contents: read
  issues: read
  pull-requests: read

network: defaults

safe-outputs:
  add-comment:
    max: 5
  add-labels:
    allowed: [rn-proposal]
    max: 1
  remove-labels:
    allowed: [rn-request]
    max: 1
  noop:
    max: 1

tools:
  web-fetch:
  github:
    toolsets: [pull_requests, issues]

timeout-minutes: 10
---

# Agentic Release Notes Writer
{{#runtime-import https://raw.githubusercontent.com/SkylineCommunications/_ReusableAgenticWorkflows/main/agents/rn-write.agent.md}}