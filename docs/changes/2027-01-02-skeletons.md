# Skeletons with marked gaps: the handler class is started, only the logic is open (slice 4b)

For a new element the agent chose structure as well as logic. With `codegen: { skeletons: on }` in `.factory/policy.yaml` (default
`off`, and then nothing changes and briefs are byte-identical) the Factory starts the class behind the generated interface and leaves
only the bodies open. C# only. No model is called.

- **HTTP.** `Codegen.commands` already makes `I<Stem>Controller` (NSwag, partial controller). The Factory reads its members from the
  generated `<Stem>.Server.g.cs` (never writes a signature by hand) and creates `<folder>/<Stem>Handler.cs`: a sealed class implementing
  it, each member `=> throw new NotImplementedException("GAP <operationId>")`, with a `// GAP <operationId>: REQ-.., AC-..` comment.
- **Events.** A small generated `IEventHandler<in TEvent>` (`generated/contracts/handlers/IEventHandler.g.cs`, namespace
  `Contracts.Events`), and a gap class `<Event>Handler : IEventHandler<Event>` per event the element consumes. Transport stays the agent's work.
- **Registration.** One generated `AddGeneratedHandlers()` (`generated/contracts/handlers/GeneratedHandlers.g.cs`) registers the handlers
  the Factory made, scoped. The agent adds the single call to `Program.cs`. It does not register handlers that already existed.
- **Where.** The file goes in the element's production code area, in a run-level seed step after the contracts are seeded, committed as the
  Factory's own, and the codegen baseline is updated so the new generated files are not drift.
- **Rules.** A gap file is created only when no class in the element's code areas implements the interface, and never over an existing
  file. Two elements serving operations from one OpenAPI file get none (reported). A code area that is not one production folder (after
  dropping test areas) is reported, not guessed. An element with no project yet gets a note in its brief: the first task creates one and
  must compile `generated/`. A project that exists but does not include `generated/` stops the run and names the `<Compile Include>` lines to add.
- **Template.** `.factory/templates/handler.cs.txt` replaces the default shape. It must contain `{{Namespace}}`, `{{Class}}`,
  `{{Interface}}` and `{{Members}}` (`{{Usings}}` is optional); otherwise the run stops and says which is missing.
- **Gate `skeleton_gaps`.** The task that owns a gap file (of the plan tasks writing it for the element, the last in plan order) fails
  verify while any `"GAP <id>"` marker is still thrown, and the message names each open gap. Gaps carry the requirement and acceptance
  criteria ids of the element's units and criteria; the task brief lists them.
- Reported reasons (not created, and why) are in `skeletons.json` in the run folder and the `skeletons` ledger row.
- The planner runs before the seed, so its brief does not list the gap files; task briefs do.
- Proved against real NSwag (`RealCompileTests`, later change): the pinned NSwag 14.2.0 (`FACTORY_NSWAG`, or `nswag` on PATH, or the official
  npm package `nswag@14.2.0` installed once into a temp cache) runs with the Factory's own `Codegen.commands`; the gap file is compiled with
  the generated partial `FaresController` and an unfilled method throws its `GAP` message. If NSwag or `dotnet` cannot be found or installed,
  the test is reported as skipped with the reason ("could not run"), never as passed. The `skeleton_gaps` gate is also proved end to end in
  `SkeletonSeedTests` (a scripted task leaves the gap open, verify fails as `skeleton_gaps`, passes once it is filled).
- Still not proved: a real HTTP request through the compiled controller, and the ASP.NET host wiring (`AddGeneratedHandlers()` in `Program.cs`).
