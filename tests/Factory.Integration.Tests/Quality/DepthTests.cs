using Factory.Core;
using Factory.S2.Quality;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Xunit;

namespace Factory.Integration.Tests.Quality;

/// The depth report: the C# adapter (pass-throughs, surface, body lines) and the pure ratchet.
public class DepthTests
{
    private static DepthMetrics Measure(string body) => CSharpDepth.Measure("A.cs", "class A {\n" + body + "\n}");

    private static IEnumerable<string> Passes(string body) => Measure(body).PassThroughs.Select(p => p.Name);

    [Theory]
    [InlineData("public int F(int a, int b) { return G(a, b); }")]
    [InlineData("public int F(int a, int b) => G(b, a);")]
    [InlineData("public void F(int a) { G(a); }")]
    [InlineData("public int F(int a) => _inner.F(a);")]
    [InlineData("public Task<int> F(int a) => G(a);")]
    [InlineData("public async Task<int> F(int a) { return await G(a); }")]
    [InlineData("public string F(string value) => @nameof(value);")]               // a method that is really named nameof, not the operator
    public void A_method_that_only_forwards_its_own_parameters_is_a_pass_through(string method) =>
        Assert.Equal(["F"], Passes(method));

    [Theory]
    [InlineData("public int F(int a) => G(a, 1);")]                               // a literal added
    [InlineData("public int F(int a) => G(a + 1);")]                              // a computed argument
    [InlineData("public int F(int a, int b) => G(a);")]                           // drops a parameter
    [InlineData("public int F(int a) => G(a, a);")]                               // not exactly the parameters
    [InlineData("public int F(int a) { Log(a); return G(a); }")]                  // two statements
    [InlineData("public int F(int a) { var x = G(a); return x; }")]               // two statements
    [InlineData("public Func<int> F(int a) => () => G(a);")]                      // a lambda, not an invocation
    [InlineData("public int F(int a) => G(a).Value;")]                            // not a plain call
    [InlineData("public int F(int a) => G(this, a);")]                            // this state
    [InlineData("public int F(int a) => G(_state);")]                             // not a parameter
    [InlineData("public int F(int a) => ResolveService().Execute(a);")]            // receiver is a call
    [InlineData("public int F(int a, int p, int n) => (a > 0 ? p : n).Execute(a);")] // receiver is an expression
    [InlineData("public int F(int a) => _items[0].Execute(a);")]                   // receiver is an indexer
    [InlineData("public string F(int value) => nameof(value);")]                     // a compile-time constant
    [InlineData("public Type F(int a) => typeof(int);")]                             // not a call, and forwards nothing
    [InlineData("public int F(int a) => default(int);")]
    [InlineData("public int F(int a) => sizeof(int);")]
    [InlineData("public int F(int a) => checked(G(a));")]                            // an operator around the call
    [InlineData("public object F(int a) => new Foo(a);")]                            // a constructor call, not a method forward
    [InlineData("public int F(int a) => G(a!);")]                                    // a suppression is an expression
    [InlineData("public int F() => G();")]                                        // nothing forwarded
    [InlineData("public int F(int a) { if (a > 0) return G(a); return 0; }")]     // logic
    public void Anything_else_is_not_a_pass_through(string method) => Assert.Empty(Passes(method));

    [Fact]
    public void Each_declarator_of_a_public_field_or_event_field_is_a_member()
    {
        Assert.Equal(5, Measure("public int A, B, C, D, E;").Surface);
        Assert.Equal(2, Measure("public event System.Action X, Y;").Surface);
        Assert.Equal(0, Measure("private int A, B;").Surface);
    }

    [Fact]
    public void Positional_record_parameters_are_public_properties_without_double_counting_an_explicit_one()
    {
        Assert.Equal(3, CSharpDepth.Measure("R.cs", "public record Customer(int Id, string Name, int Age);").Surface);
        Assert.Equal(3, CSharpDepth.Measure("R.cs", "public record Customer(int Id, string Name, int Age) { public string Name { get; init; } = Name; }").Surface);
        Assert.Equal(1, CSharpDepth.Measure("R.cs", "public class C(int a, int b);").Surface); // a public primary constructor, not two properties
        Assert.Equal(1, CSharpDepth.Measure("R.cs", "public struct S(int a);").Surface);
        Assert.Equal(0, CSharpDepth.Measure("R.cs", "internal class C(int a);").Surface);
        Assert.Equal(2, CSharpDepth.Measure("R.cs", "public class C(int a) { public C() : this(1) {} }").Surface); // primary plus explicit
    }

    [Fact]
    public void The_wrapper_share_counts_only_methods_so_a_constructor_does_not_dilute_it()
    {
        var m = Measure("public A(int a) { _a = a; }\npublic int F(int a) => G(a);");
        Assert.Equal(1, m.Functions);
        Assert.Contains(Depth.reasons(new DepthThresholds(8.0, 5), m), r => r.IsWrapperFile);
    }

    [Theory]
    [InlineData("public int F(int a) => (G(a));")]
    [InlineData("public int F(int a) => G((a));")]
    [InlineData("public int F(int a) { return ((G((a)))); }")]
    public void Parentheses_do_not_hide_a_pass_through(string method) => Assert.Equal(["F"], Passes(method));

    [Fact]
    public void A_verbatim_identifier_matches_its_plain_use()
    {
        Assert.Equal(["F"], Passes("public int F(int @value) => G(value);"));
        Assert.Equal(["F"], Passes("public int F(int value) => G(@value);"));
    }

    [Fact]
    public void Conversion_operators_are_public_surface()
    {
        Assert.Equal(2, Measure("public static implicit operator int(A a) => 1;\npublic static explicit operator long(A a) => 2;").Surface);
    }

    [Fact]
    public void An_interface_member_is_public_only_without_an_accessibility_modifier()
    {
        var m = CSharpDepth.Measure("I.cs", "public interface I { void A(); internal void B() {} protected void C() {} protected internal void D() {} private void E() {} public void F(); }");
        Assert.Equal(2, m.Surface); // A (implicit) and F
    }

    [Fact]
    public void A_trailing_newline_adds_no_body_line()
    {
        var text = "class A\n{\n    public int P { get; set; }\n}";
        Assert.Equal(CSharpDepth.Measure("A.cs", text).BodyLines, CSharpDepth.Measure("A.cs", text + "\n").BodyLines);
        Assert.Equal(4, CSharpDepth.Measure("A.cs", text + "\n\n").BodyLines);
    }

    [Fact]
    public void Surface_counts_public_members_and_body_lines_skip_blanks_comments_and_usings()
    {
        var m = CSharpDepth.Measure("A.cs", """
            using System;

            // a comment
            public class A
            {
                /* block
                   comment */
                public int P { get; set; }
                private int _x;
                public void M()
                {
                    var s = @"a
            b";
                }
            }
            """);

        Assert.Equal(2, m.Surface);   // P and M (the class itself and the private field are not members of the surface)
        Assert.Equal(1, m.Functions);
        Assert.Equal(10, m.BodyLines); // class, {, P, _x, M, {, var s, b";, }, }
    }

    private static readonly DepthThresholds T = new(8.0, 5);

    private static DepthMetrics M(string file, int surface, int body, int functions = 0, int passes = 0, int contract = 0, int contractLines = 0) =>
        new(file, surface, contract, body, contractLines, functions, ListModule.OfSeq(Enumerable.Range(1, passes).Select(i => new PassThrough("F" + i, i))));

    private static DepthReport Check(params (DepthMetrics Now, DepthMetrics? Before)[] files) =>
        Depth.check(T, ListModule.OfSeq(files.Select(f => Tuple.Create(f.Now, f.Before is null ? FSharpOption<DepthMetrics>.None : FSharpOption<DepthMetrics>.Some(f.Before)))));

    [Fact]
    public void Few_body_lines_per_public_member_flags_a_file_but_only_with_enough_surface()
    {
        Assert.Equal(1, Check((M("Thin.cs", 6, 40), null)).New.Length);    // 6.7 per member, under 8
        Assert.True(Check((M("Deep.cs", 6, 48), null)).New.IsEmpty);       // exactly 8: fine
        Assert.True(Check((M("Small.cs", 4, 4), null)).New.IsEmpty);       // surface under S: not judged
        Assert.True(Depth.reasons(T, M("Zero.cs", 0, 3)).IsEmpty);         // no surface, no ratio
    }

    [Fact]
    public void Interfaces_and_records_are_never_shallow_on_the_ratio_alone_but_their_members_still_count()
    {
        var iface = CSharpDepth.Measure("I.cs", "public interface I { void A(); void B(); void C(); void D(); void E(); void F(); }");
        Assert.Equal((6, 6), (iface.Surface, iface.ContractSurface));
        Assert.Empty(Depth.reasons(T, iface));

        var rec = CSharpDepth.Measure("R.cs", "public record R(int A, int B, int C, int D, int E, int F);");
        Assert.Equal((6, 6), (rec.Surface, rec.ContractSurface));
        Assert.Empty(Depth.reasons(T, rec));
        var recStruct = CSharpDepth.Measure("R.cs", "public readonly record struct P(int A, int B, int C, int D, int E, int F);");
        Assert.Empty(Depth.reasons(T, recStruct));

        // a class beside them is still judged on its own members
        var mixed = CSharpDepth.Measure("M.cs", "public interface I { void A(); }\npublic class C { public int P1 {get;set;} public int P2 {get;set;} public int P3 {get;set;} public int P4 {get;set;} public int P5 {get;set;} }");
        Assert.Equal((6, 1), (mixed.Surface, mixed.ContractSurface));
        Assert.Contains(Depth.reasons(T, mixed), r => r.IsLowRatio);
    }

    [Fact]
    public void A_long_interface_in_the_same_file_does_not_hide_a_shallow_class()
    {
        var iface = string.Join("\n", Enumerable.Range(1, 60).Select(i => $"    void M{i}();"));
        var cls = "public class C { " + string.Join(" ", Enumerable.Range(1, 6).Select(i => $"public int P{i} {{ get; set; }}")) + " }";
        var alone = CSharpDepth.Measure("C.cs", cls);
        var shared = CSharpDepth.Measure("C.cs", "public interface I\n{\n" + iface + "\n}\n" + cls);

        Assert.True(shared.ContractBodyLines >= 60);
        Assert.Contains(Depth.reasons(T, alone), r => r.IsLowRatio);
        Assert.Contains(Depth.reasons(T, shared), r => r.IsLowRatio); // before: 60 interface lines inflated the numerator past the limit
    }

    [Fact]
    public void A_class_nested_in_a_record_keeps_its_lines_in_the_ratio()
    {
        var members = string.Join("\n", Enumerable.Range(1, 6).Select(i => $"        public int P{i} {{ get; set; }}"));
        var body = string.Join("\n", Enumerable.Range(1, 80).Select(i => $"        public int G{i}(int a) {{\n            var x = a;\n            return x;\n        }}"));
        var m = CSharpDepth.Measure("R.cs", "public record R(int A)\n{\n    public class Impl\n    {\n" + members + "\n" + body + "\n    }\n}\n");
        Assert.True(m.BodyLines - m.ContractBodyLines >= 300);
    }

    [Fact]
    public void One_pass_through_flags_a_file_only_when_it_is_also_shallow_and_two_always_do()
    {
        Assert.Empty(Depth.reasons(T, M("Deep.cs", 6, 100, functions: 10, passes: 1)));
        var shallow = Depth.reasons(T, M("Thin.cs", 6, 20, functions: 10, passes: 1));
        Assert.Contains(shallow, r => r.IsHasPassThroughs);
        Assert.Contains(shallow, r => r.IsLowRatio);
        Assert.Contains(Depth.reasons(T, M("Two.cs", 6, 100, functions: 10, passes: 2)), r => r.IsHasPassThroughs);
    }

    [Fact]
    public void A_file_whose_functions_are_mostly_pass_throughs_is_a_wrapper_file_and_one_pass_through_is_flagged_alone()
    {
        var reasons = Depth.reasons(T, M("W.cs", 3, 100, functions: 5, passes: 3));
        Assert.Contains(reasons, r => r.IsWrapperFile);
        Assert.Contains(reasons, r => r.IsHasPassThroughs);

        var two = Depth.reasons(T, M("Two.cs", 3, 100, functions: 10, passes: 2));
        Assert.Single(two);
        Assert.True(two.Single().IsHasPassThroughs);
    }

    [Fact]
    public void An_unchanged_bad_file_is_debt_and_a_file_the_task_made_worse_or_added_is_new()
    {
        var bad = M("Bad.cs", 6, 40, functions: 6, passes: 2);
        var report = Check(
            (bad, bad),                                        // flagged at base, the same now: debt
            (M("Worse.cs", 6, 40, 6, 3), M("Worse.cs", 6, 40, 6, 2)), // one more pass-through
            (M("Shallower.cs", 6, 30), M("Shallower.cs", 6, 40)),     // ratio fell
            (M("Born.cs", 6, 10), null),                              // new file
            (M("Fixed.cs", 6, 100), M("Fixed.cs", 6, 10)));           // better now: not listed

        Assert.Equal(["Bad.cs"], report.Debt.Select(f => f.Metrics.File));
        Assert.Equal(["Born.cs", "Shallower.cs", "Worse.cs"], report.New.Select(f => f.Metrics.File).Order());
    }

    [Fact]
    public void A_file_that_got_better_but_is_still_flagged_is_debt()
    {
        var report = Check((M("Better.cs", 6, 45), M("Better.cs", 6, 30)));
        Assert.Equal(["Better.cs"], report.Debt.Select(f => f.Metrics.File));
        Assert.Empty(report.New);
    }

    [Fact]
    public void The_message_names_the_file_the_reasons_and_each_pass_through()
    {
        var text = Depth.message(Check((M("W.cs", 6, 20, 2, 2), null)).New.Single());
        Assert.Contains("W.cs", text);
        Assert.Contains("2 pass-through", text);
        Assert.Contains("F1:1", text);
        Assert.Contains("shallow", text);
    }
}

/// The gate against a real git baseline: an unchanged bad file is debt, a worse or new one is a finding.
public class DepthGateTests
{
    private const string Dir = "src/Fares.Data/";
    private static readonly DepthThresholds T = new(8.0, 5);

    private static string Wrapper(int passes, int real = 0) =>
        "public class W {\n"
        + string.Concat(Enumerable.Range(1, passes).Select(i => $"public int P{i}(int a) => Inner{i}(a);\n"))
        + string.Concat(Enumerable.Range(1, real).Select(i => $"public int R{i}(int a) {{ var b = a * {i}; return b + 1; }}\n"))
        + "}\n";

    [Fact]
    public async Task A_file_flagged_at_base_and_untouched_is_debt_and_one_the_task_made_worse_or_added_is_new()
    {
        var h = await Support.TeamHarness.CreateAsync(new Support.ScriptedChatClient(), new Factory.Core.Limits(3, 2));
        using var _ = h;
        var wt = await h.Services.Git.EnsureTeamAsync(Support.TeamHarness.RunId, "team-x", CancellationToken.None);
        foreach (var (name, text) in new[] { ("Same.cs", Wrapper(2, 4)), ("Grows.cs", Wrapper(2, 4)) })
            await File.WriteAllTextAsync(Path.Combine(wt, Dir + name), text);
        await h.Services.Git.CommitAllAsync(wt, "base", CancellationToken.None);
        await h.GitIn(h.Services.Git.IntegrationPath(Support.TeamHarness.RunId), "merge", "--ff-only", Factory.S2.Git.GitWorkspace.TeamBranch(Support.TeamHarness.RunId, "team-x"));

        await File.WriteAllTextAsync(Path.Combine(wt, Dir + "Same.cs"), Wrapper(2, 4) + "// touched\n"); // changed, no worse
        await File.WriteAllTextAsync(Path.Combine(wt, Dir + "Grows.cs"), Wrapper(3, 4));              // one more pass-through
        await File.WriteAllTextAsync(Path.Combine(wt, Dir + "Born.cs"), Wrapper(2, 4));
        await File.WriteAllTextAsync(Path.Combine(wt, Dir + "Clean.cs"), Wrapper(0, 4));
        await File.WriteAllTextAsync(Path.Combine(wt, Dir + "BornTests.cs"), Wrapper(3));              // test files are not judged

        var report = await DepthGate.EvaluateAsync(h.Services.Git, wt, Support.TeamHarness.RunId, T, [], [], CancellationToken.None);

        Assert.Equal([Dir + "Born.cs", Dir + "Grows.cs"], report.New.Select(f => f.Metrics.File).Order());
        Assert.Equal([Dir + "Same.cs"], report.Debt.Select(f => f.Metrics.File));
    }

    [Fact]
    public async Task Declared_test_writes_are_not_judged_even_with_a_non_conventional_name()
    {
        var h = await Support.TeamHarness.CreateAsync(new Support.ScriptedChatClient(), new Factory.Core.Limits(3, 2));
        using var _ = h;
        var wt = await h.Services.Git.EnsureTeamAsync(Support.TeamHarness.RunId, "team-x", CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(wt, Dir + "Checks.cs"), Wrapper(2, 4));
        await File.WriteAllTextAsync(Path.Combine(wt, Dir + "Prod.cs"), Wrapper(2, 4));
        var testWrites = new[] { PathPatternModule.create(Dir + "Checks.cs").ResultValue };

        var report = await DepthGate.EvaluateAsync(h.Services.Git, wt, Support.TeamHarness.RunId, T, testWrites, [], CancellationToken.None);

        Assert.Equal([Dir + "Prod.cs"], report.New.Select(f => f.Metrics.File));
    }

    [Fact]
    public async Task A_failure_reading_the_task_is_returned_not_thrown_so_the_other_gates_carry_on()
    {
        var h = await Support.TeamHarness.CreateAsync(new Support.ScriptedChatClient(), new Factory.Core.Limits(3, 2));
        using var _ = h;
        var missing = Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N"));

        var (report, error) = await DepthGate.TryEvaluateAsync(h.Services.Git, missing, Support.TeamHarness.RunId, T, [], [], CancellationToken.None);

        Assert.Null(report);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public async Task A_name_exempts_only_a_file_that_was_already_there_under_it()
    {
        var h = await Support.TeamHarness.CreateAsync(new Support.ScriptedChatClient(), new Factory.Core.Limits(3, 2));
        using var _ = h;
        var wt = await h.Services.Git.EnsureTeamAsync(Support.TeamHarness.RunId, "team-x", CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(wt, Dir, "vendor"));
        await File.WriteAllTextAsync(Path.Combine(wt, Dir, "vendor", "Old.cs"), Wrapper(2, 4));
        await File.WriteAllTextAsync(Path.Combine(wt, Dir + "Plain.cs"), Wrapper(2, 4));
        await h.Services.Git.CommitAllAsync(wt, "base", CancellationToken.None);
        await h.GitIn(h.Services.Git.IntegrationPath(Support.TeamHarness.RunId), "merge", "--ff-only", Factory.S2.Git.GitWorkspace.TeamBranch(Support.TeamHarness.RunId, "team-x"));

        await File.WriteAllTextAsync(Path.Combine(wt, Dir, "vendor", "Old.cs"), Wrapper(3, 4)); // was already under vendor/: exempt
        await File.WriteAllTextAsync(Path.Combine(wt, Dir, "vendor", "New.cs"), Wrapper(2, 6));  // born under vendor/: measured
        await File.WriteAllTextAsync(Path.Combine(wt, Dir + "Gen.g.cs"), Wrapper(2, 5));         // a new .g.cs: measured
        File.Move(Path.Combine(wt, Dir + "Plain.cs"), Path.Combine(wt, Dir, "vendor", "Moved.cs")); // moved into vendor/: measured
        await File.WriteAllTextAsync(Path.Combine(wt, Dir, "vendor", "Moved.cs"), Wrapper(2, 7)); // distinct text, so git sees no rename

        var report = await DepthGate.EvaluateAsync(h.Services.Git, wt, Support.TeamHarness.RunId, T, [], [], CancellationToken.None);

        Assert.Equal([Dir + "Gen.g.cs", Dir + "vendor/Moved.cs", Dir + "vendor/New.cs"], report.New.Select(f => f.Metrics.File).Order());
    }
}
