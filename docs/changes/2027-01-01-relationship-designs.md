# Relationship design values reach the task brief

Date: 2027-01-01

## What changed

- A handover may carry `relationships.json` (`designc.handover.relationships/1`): one `{from, to, label, properties}` entry per drawn arrow that has a coded end and declares a carried `d.*` property. A missing key means none.
- `RelationshipDesignsReader` refuses an unfrozen file, another schema, an end not in `elements.json` (all elements are checked, so an external end is fine), an entry with no properties, a property name not starting `d.`, or a null or object value. Unknown `d.*` names are carried. Numbers stay numbers.
- New field `Handover.RelationshipDesigns` (last). The frozen JSON writes `relationshipDesigns` only when not empty; older JSON reads as empty.
- `Core/RelationshipBrief.fs` renders "## Relationships the design has already decided" in the task brief, after the bound decisions, for arrows whose end equals or is a path ancestor/descendant (whole `/` segments) of a task element. Both directions are shown; `d.why` goes on its own line; with several elements the element is named.
- `prompts/implementer.md`: those values are settled; if the code cannot meet one, raise_needs_decision. `prompts/planner.md`: instructions must not contradict `relationshipDesigns`.
- Allowed edges (`Handover.Relationships`) are unchanged with or without the file. No model call is added.

## Compatibility

A handover without `relationships.json` reads as before and its task briefs are byte-identical. Tests that build a `Handover` positionally take the new last argument.
