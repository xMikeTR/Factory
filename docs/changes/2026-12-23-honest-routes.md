# UI tests take a route that has data to write

Date: 2026-12-23

## What changed

- A control that stages a write but supplies nothing to write (a menu item that only says "stage") no longer decides how the generated UI tests reach a failing-write state. When the handover's scenarios declare a write, the page test, the holdout and the path tests take another route of the handover's own paths whose staging click has data (preferring one an approved scenario clicks).
- A path with no such route stops before the write, so it still proves the control and the staging state without asking the page for a request it cannot send.
- `check` refuses (`UI_WRITE_HAS_NO_DATA`) when a state needs a write, the declared operation's body has required fields and no route supplies them. A run refuses the same way before any model call.
- `check` warns (`UI_CONTROL_STAGES_NO_DATA`) when a data-less control is covered by another route. A run records it as a `ui_route_note` row and `explain` prints it.
- A handover with no scenarios that declare a write is generated exactly as before.

## Why

A live build parked because the first route to `failed` went through a data-less control, and the test then required a write request no honest page could send.
