# Any model change re-runs the affected tasks

Date: 2027-01-01

`Regeneration.between` used to compare decisions only, so a changed timeout, contract or
acceptance criterion was carried as "already built".

- New `DesignChanges.fs` (Factory.Core, pure) diffs every `Handover` field into
  `DesignChange { Input; Id; Elements }`; `Elements = None` means it cannot be tied to elements
  and every task re-runs. A reflection test requires each `Handover` field to be listed as compared
  or ignored (with a reason).
- `Regeneration.between` maps changes to tasks (see the table in `docs/running.md`) and returns
  `Reasons`; `regeneration.json` gains `reasons`, and files without it still load.
- An added or removed in-scope element, a changed element no task covers, or a different work
  item, change or scope makes the run redraft instead of reusing the earlier plan.
- Each re-run prints one line naming the task and the change.
- Unchanged from before: repair runs, decision matching, carried tasks, briefs.
