# .NET analyzers and the warning ratchet

Back to the [README](../README.md).

`Directory.Build.props` turns on the .NET analyzers for every C# project in the solution (not the sample projects under `tests/fixtures`): `AnalysisLevel` is `latest-recommended`, and `Microsoft.VisualStudio.Threading.Analyzers` (central version in `Directory.Packages.props`, lock files committed) adds the async rules (unobserved tasks, blocking waits, fire-and-forget). Findings are **warnings**; they never break `dotnet build` or `dotnet test`.

## The ratchet

`scripts/warnings-baseline.json` holds the warning count per rule id, and per project per rule. The rule is: no new warnings, and the counts only go down.

| Command | Does |
|---|---|
| `scripts/warnings-ratchet.sh` | Clean build, count warnings (de-duplicated), fail (exit 1) when any rule's or project's count is above the baseline. |
| `scripts/warnings-ratchet.sh --update` | After fixes: lower the baseline to the current counts. Refuses when any count would rise. |
| `scripts/warnings-ratchet.sh --update --allow-raise` | Rewrite the baseline as it is now (first run, or a raise you agreed). |
| `scripts/warnings-ratchet.sh --from <log>` | Count an existing `dotnet build` log instead of building. |

`scripts/selfcheck.sh` runs it as the `warnings` stage, after the build. The selfcheck `build` stage keeps `-warnaserror` but passes `-p:FactoryAnalyzers=false`, so it checks the compiler and the ratchet checks the analyzers. A count that rose names the rule and the numbers; fix the new warnings, do not raise the baseline. When another PR merges and raises counts, refresh the baseline once with `--update --allow-raise` and say so in that PR.

`tests/.editorconfig` turns CA1707 (underscores in names) off for the test projects, where `Method_condition_result` names are the convention.
