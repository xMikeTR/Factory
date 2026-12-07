using Factory.Core;

namespace Factory.Integration.Tests.Support;

using Core = Factory.Core.Core;

public static class Plans
{
    public static PathPattern Pattern(string raw) => PathPatternModule.create(raw).ResultValue;

    public static VerifyEntry Auto(string name, string run, string? cleanup = null, int timeoutSeconds = 30) =>
        VerifyEntry.NewAutomated(new AutomatedVerify(name, cleanup is null ? AutoVerifyKind.Invariant : AutoVerifyKind.SelfSeeded,
            run, cleanup is null ? null : Microsoft.FSharp.Core.FSharpOption<string>.Some(cleanup), timeoutSeconds));

    public static VerifyEntry Manual(string name) => VerifyEntry.NewManual(new ManualVerify(name, "look at it"));

    public static PlannedTask Task(string id, params VerifyEntry[] verify) => Covering(id, [], verify);

    public static PlannedTask Covering(string id, string[] decisions, params VerifyEntry[] verify) =>
        new(TaskId.NewTaskId(id), "title", "instructions", Core.ToList([ElementId.NewElementId("Fares Platform/Bookings DB")]),
            Core.ToList([Pattern("src/Fares.Data/**")]), Core.ToList([Pattern("tests/Fares.Data.Tests/**")]), Core.ToList<TaskId>([]),
            Core.ToList(decisions.Select(DecisionId.NewDecisionId)), Core.ToList(verify), Microsoft.FSharp.Core.FSharpOption<string>.None);
}
