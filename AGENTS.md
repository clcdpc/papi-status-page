# papi-status-page — repository guidance

This .NET 10 application serves a Polaris API wallboard and a PRTG sensor.
Read the [operating guide](README.md), [request handler](src/papi-status-page/Controllers/HomeController.cs)
and [monitor](src/papi-status-page/Monitoring/ServerMonitor.cs) together.

## Three distinct results

- The dashboard reports a scan. Show failure for incomplete checks and bad
  configuration. Preserve indicator order, readable status and Eastern
  completion time. A scan that never started has no completion time.
- `/?format=prtg` returns XML. Keep stable channel names, display order and
  millisecond units. Successful scans report three timings per server.
  API key validation affects status without adding a timing channel.
  Exercise 16 and 17 servers, duplicate names, inconsistent record counts
  and partial failures. Errors must not emit success measurements.
- `/health/ready` identifies the deployed build and validates local readiness
  without scanning Polaris. Invalid settings must block readiness. A failed
  remote scan alone must not take a valid deployment out of service.
  Verify both directions through [hosting tests](src/StatusPage.Tests/HostingTests.cs).

Authorize custom server overrides before dispatch and keep their results
separate from normal health tracking. Test rejected keys and unavailable
validation with zero downstream scans. Use synthetic configurations and
stubbed responses. Never include credentials, request secrets or real server
details in logs, fixtures or screenshots. Do not probe live endpoints in tests.

## Build and release verification

From the root with the .NET 10 SDK run

    dotnet restore src/papi-status-page.sln --locked-mode
    dotnet build src/papi-status-page.sln -c Release --no-restore
    dotnet test src/papi-status-page.sln -c Release --no-build

Check [CI](.github/workflows/ci.yml) and [release configuration](.clc/release.json).
Preserve the conventional project and test paths. Update the toolkit revision,
workflow references, checkouts, companion ASP.NET Core package and locks as
one compatible change. Follow the pinned toolkit's contract. Keep deployment
validation read-only. Distinguish managed commissioning from manual IIS setup.

For routing changes use PowerShell 7 with the matching toolkit revision
checked out at the sibling path below. This offline check uses sample tags.

    ./tests/Test-ReleaseRouting.ps1 -ToolkitRoot ../clc-deployment

Report hosted checks, disposable IIS testing and live acceptance separately.
Verify release identity, dashboard behavior and sensor XML independently
during authorized acceptance.

## Implementation and delivery

- Read the request, linked decisions, affected code, tests and CI. For substantial
  work, map each requirement to evidence and identify behavior to preserve.
  Resolve consequential conflicts first. Trace shared callers, fix the cause
  and keep unrelated changes intact. Use braces even for single statements.
- Fetch the latest remote `master` and start a short-lived branch at its tip.
  Never implement directly on the integration branch. Use
  `codex/i<issue-number>-<short-description>` for the primary issue or
  `codex/<short-description>` for unnumbered work. Continue follow-ups on
  the existing branch and PR without renaming them.
- Handle batches sequentially in one checkout and one PR in the requested
  or dependency order. Check interactions as you go. Use parallel agents or
  separate implementation worktrees only on explicit request.
- For defects, reproduce where feasible and test the fix, failure paths and
  a passing control. Review the full diff, verify the combined result, commit
  and push. Open or update the PR against `master`. Leave it open. Merge,
  tag, publish, deploy or change external systems only with explicit authorization.
- For documentation changes, check links, commands and claims against the
  current tree. Report what ran, passed, failed or was skipped and why.
  Keep required CI gates intact. Separate simulated evidence from live results.

## PR closure audits

For a closure audit, follow-up audit or merge-readiness review, the PR number
is enough. Stay read-only and keep feedback private unless directed otherwise.

1. Fetch the published head and current target. Record both SHAs, the merge
   base and the tested revision. Read the PR, requirements, discussion and
   previous findings. Inspect every changed file against the agreed scope.
2. Trace affected callers, failures and side effects. Check fixture fidelity
   and weakened assertions. Repeat the full review on follow-ups, including
   prior findings, interactions and previously passing behavior. Reuse valid
   evidence and rerun missing or invalidated checks.
3. Give each material finding a severity, location, expected and observed
   behavior, baseline comparison, evidence, impact, cause and smallest fix.
   Separate pre-existing issues and optional suggestions.
4. Recheck both tips. Report functional approval (GRANTED or WITHHELD),
   hosted CI and applicable checks (PASS, FAIL, NOT REQUIRED or UNVERIFIED),
   limitations and one READY or NOT READY verdict. Require the agreed behavior,
   no material regressions and all mandatory verification for READY. Separate
   post-deployment acceptance. Never count an unrun check as a pass.
5. For required corrections, supply one follow-up Codex task in a single
   fenced text block. Require verification, commit and push on the same PR
   branch and leave the PR open.
