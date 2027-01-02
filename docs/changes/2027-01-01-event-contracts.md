# Event contracts: generated C# records and TypeScript types (slice 4a)

designc now derives `events.json` (`designc.handover.events/1`), named in handover.yaml as `events:`. The Factory reads it into
`Handover.EventContracts` and generates, in the codegen phase, one C# record per event under
`generated/contracts/events/csharp/<Pack>/<Event>.g.cs` (explicit `JsonPropertyName` per field, `EventName`, `PackId` and `EventVersion`
constants), a round-trip test per event under `generated/contracts/event-tests/<Pack>/<Event>.RoundTrip.g.cs`, and, only in repos that
already get TypeScript contracts, `generated/contracts/events/ts/<pack>/<event>.ts`.

- Files are seeded, protected (`generated/contracts/**`) and drift-checked like the other contracts. The publisher's and consumer's
  planner and task briefs name the generated files.
- `GeneratedBoundary` reports a hand-written type with a generated event's name (mode `handWritten`).
- Policy override: `codegen: { events: { types: { id: Guid, money: string } } }`. C# allows only string, int, long, decimal, Guid.
- A type the Factory has no form for fails generation (`codegen_failed`, `EVENT_CONTRACT_CANNOT_BE_GENERATED` in `factory-s2 check`), naming the field.
- Constraints (min, max, pattern) are dropped by designc's `Domain.read`, so generated types do not enforce them.
- Before pointing a generated event at a real queue, compare a real message as a fixture in the round-trip test.
- Without `events:` the handover behaves as before. Transport, topics and envelopes are out of scope.
- The generated record and its round-trip test are built and run in a real temporary xunit project (`RealCompileTests`, offline, reusing the
  machine's restored packages; skipped with the reason when `dotnet` or those packages are missing). A second test removes a JSON name from the
  generated record and shows the round-trip test then fails. The round-trip test checks only the event's own top-level JSON names; the names inside
  value objects (e.g. `rate_on_line`) are read back equal but their spelling is not asserted.

