# Page rules in the brief, popup files checked in their own task, a fault in another task's file goes back to its owner

Date: 2026-12-24

## What changed

- The page rules (inline style, raw value, raw element, uncatalogued component, id and placement rules) are one closed list in `Core/UiPageRules.fs`. The brief of any task that builds a page or a popup prints a line for each (`Core/UiPageBrief.fs`). A test fails if a rule has no line, so text and check cannot drift.
- A ui entry may carry `modal: { components: [{ name, path, sha256, status? }] }`: copies of pack manifests that provide modal behaviour (`provides: ["modal"]`). The reader treats it as optional and hash-checks it like the other ui copies; older handovers are unchanged. The brief tells the agent to use that component as its manifest says instead of hand-writing a backdrop (with no provider at all: leave the backdrop out and report it). These manifests count as catalogued for the popup and its page, and are seeded into `ui-contract/manifests/`.
- After a task's green checks, the style, import, raw-element and uncatalogued rules run on each popup file that task wrote (`UiPopupFiles`). A popup file is recognised from the handover's popup specs; test files, mocks, kits and unrelated components are not judged. A file the page check also reaches is reported once, by the page task.
- Findings name the file (and the line where cheap), not only the page (`UiPageFindings`).
- When the last writer of a page fails the static page check with findings only in files it may not write, and a task that already passed wrote them, that task is reopened (`Passed + Reopened(feedback) -> Ready(implementer)`), fixes, is verified and reviewed as usual and merges again; the page task then continues with its own work kept (set aside with the factory's copy-aside stash, not `git stash`) and the fixed file merged in. No verify attempt or turn of the page task is spent. Mixed findings: the page task fixes its own first. At most one reopening per owner per run (`OwnerFix.MaxReopenings`); after that, or when no single task owns the file, the page task parks with a question naming the file, the owner and the rule.
- The reopened owner's stash check reuses the evidence of its first passing verify (with only the fix stashed the old passing code is back and every test would pass).
- A ledger row `task_reopened` records the reopening and `explain` says it in plain words. Replay, `ResumeContext` and the trace fold the new event; an old ledger replays as before. A run killed at any point resumes: an open owner continues without a second reopening, and an aside stash left by a kill is restored.

## Why

A popup task wrote a hand-made backdrop that passed its own checks and merged. The page task then failed the page check twice on a file it could not edit, nobody had been told the rules, and the run parked on a question. The rules are now told up front, checked where the file is written, and a fault that still reaches the page goes back to the task that wrote it.
