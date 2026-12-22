# Refuse a registry PR that is already merged, closed or on auto-merge

Date: 2026-12-22

## What changed

- `RegistryApproval.StartAsync` asks the registry PR host for the PR's life before it checks the approval, at run start and on a `--run-id` resume. New refusal codes: `registry_pr_merged`, `registry_pr_closed`, `registry_pr_auto_merge`, each with what to do next.
- New `IPullRequestLifecycle` (`PullRequestLifecycle(State, AutoMerge)`), implemented by `GhCliPullRequests` (`gh pr view --json state,autoMergeRequest`) and `AzCliPullRequests` (`az repos pr show`: `status`, `autoCompleteSetBy`). A host without it is not asked, so existing fakes are unchanged.
- `Program.cs` passes the run ledger and run id to `StartAsync`.

## The Factory's own merge

After a successful build the Factory merges the registry PR itself, so a merged PR is not always a person's doing. A merged PR is let through only when the run's ledger has a `merged` row whose `registry.pr` is this PR, or a `code_merged` row (the run is past the code merge and `PairedMerge.FinishAsync` owns the registry PR: it accepts a PR completed at S and refuses one completed elsewhere). Auto-merge and closed are refused in every case; the Factory never sets auto-merge on a registry PR.

Limit: a person who merges the registry PR between `code_merged` and the re-run looks the same as the Factory's merge until `FinishAsync` compares the commit; at the approved commit it is accepted, as before.

No setting, wizard step or doctor line was added.
