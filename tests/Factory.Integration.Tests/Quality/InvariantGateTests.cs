using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.Harness.Registry;
using Factory.S2.Quality;
using Xunit;

namespace Factory.Integration.Tests.Quality;

/// The invariant gate's judge (IC3): the ratchet on made-up files, and the per-file hook a later check plugs into.
public class InvariantGateTests
{
    private const string Built = "class A { void M(string id) { _log.Info(\"Shipped \" + id); } }";
    private const string Fixed = "class A { void M(string id) { _log.Info(\"Shipped {Id}\", id); } }";

    private static readonly Handover Base = new Factory.Harness.Registry.DesigncHandoverReader()
        .LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), S2Config.Default, CancellationToken.None).GetAwaiter().GetResult();

    private static Handover With(params (string Id, string Severity, string[] Scope)[] inv) => Base.WithInvariants(inv);

    [Fact]
    public void A_handover_without_invariants_judges_nothing()
    {
        var j = InvariantGate.Judge(Base, null, [], [("src/A.cs", Built)]);
        Assert.Empty(j.New);
        Assert.Empty(j.Debt);
    }

    [Fact]
    public void A_finding_present_before_is_debt_a_new_one_is_new_and_a_fixed_one_is_gone()
    {
        var h = With(("INV-1", "hard", []), ("INV-2", "soft", []));
        var debt = InvariantGate.Judge(h, null, [("src/A.cs", Built)], [("src/A.cs", "// moved\n" + Built)]);
        Assert.Empty(debt.New);
        Assert.Equal(2, debt.Debt.Count);

        var added = InvariantGate.Judge(h, null, [("src/A.cs", Built)], [("src/A.cs", Built), ("src/B.cs", Built)]);
        Assert.Equal(2, added.New.Count);
        Assert.Equal(["INV-1"], added.Hard.Select(f => f.Invariant.Id));
        Assert.Equal(["INV-2"], added.Soft.Select(f => f.Invariant.Id));

        var fixedUp = InvariantGate.Judge(h, null, [("src/A.cs", Built)], [("src/A.cs", Fixed)]);
        Assert.Empty(fixedUp.New);
        Assert.Empty(fixedUp.Debt);
    }

    [Fact]
    public void ForFile_returns_every_finding_in_one_file_for_the_invariants_that_apply()
    {
        var h = With(("INV-1", "hard", []));
        var found = InvariantGate.ForFile(h, null, "src/A.cs", Built);
        Assert.Single(found);
        Assert.Equal(1, found[0].Line);
        Assert.Empty(InvariantGate.ForFile(h, null, "src/A.cs", Fixed));
        Assert.Empty(InvariantGate.ForFile(h, null, "README.md", Built));
    }
}
