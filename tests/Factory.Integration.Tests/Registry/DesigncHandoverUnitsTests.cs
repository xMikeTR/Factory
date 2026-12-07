using Factory.Core;
using Factory.Harness.Registry;
using Xunit;
using Xunit;

namespace Factory.Integration.Tests.Registry;

/// F1: a change handover carries `change` and `units`; one with only `work_item` reads exactly as before.
public sealed class DesigncHandoverUnitsTests
{
    private static readonly S2Config Config = new(["registry/**", ".github/**", "scripts/verify/**"]);

    private static string Copy(string fixture)
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-units-" + Guid.NewGuid().ToString("N"));
        CopyDir(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture), dir);
        return dir;
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }

    private static Task<Handover> Load(string dir) => new DesigncHandoverReader().LoadAsync(dir, Config, CancellationToken.None);

    private static async Task<string> Edited(Func<string, string> edit)
    {
        var dir = Copy("handover-units");
        var path = Path.Combine(dir, "handover.yaml");
        await File.WriteAllTextAsync(path, edit(await File.ReadAllTextAsync(path)));
        return dir;
    }

    [Fact]
    public async Task A_three_unit_change_handover_is_read_in_build_order()
    {
        var h = await Load(Copy("handover-units"));
        Assert.Equal("orders-module", h.Change.Value);
        var ordered = h.Units.OrderBy(u => u.Order).ToList();
        Assert.Equal(["wi-order-table", "RE-ORD-1", "wi-order-escalation"], ordered.Select(u => u.Id));
        Assert.Equal(["item", "requirement", "item"], ordered.Select(u => u.Kind));
        Assert.Equal(["ORD-101", "ORD-102", null], ordered.Select(u => u.Jira is { } j ? j.Value : null));
        Assert.Equal(["DEMO-1234"], ordered[1].Requirements);
        Assert.Equal(["Fares Platform/Bookings DB"], ordered[0].Touches);
        Assert.Equal("wi-order-table", h.WorkItem.Value);

        var back = Core.Core.ParseHandover(Core.Core.HandoverJson(h));
        Assert.Equal(h.Change, back.Change);
        Assert.Equal(h.Units, back.Units);
    }

    [Fact]
    public async Task The_old_one_item_handover_reads_with_no_change_and_no_units()
    {
        var dir = Copy("handover");
        var h = await Load(dir);
        Assert.True(Microsoft.FSharp.Core.FSharpOption<string>.get_IsNone(h.Change));
        Assert.Empty(h.Units);
        Assert.True(Microsoft.FSharp.Core.FSharpOption<string>.get_IsNone(h.WorkItem));

        var manifest = Path.Combine(dir, "handover.yaml");
        await File.WriteAllTextAsync(manifest, (await File.ReadAllTextAsync(manifest)).Replace("evals: {}\n", "evals: {}\nwork_item: \"wi-7\"\n"));
        var one = await Load(dir);
        Assert.Equal("wi-7", one.WorkItem.Value);
        Assert.Empty(one.Units);
        Assert.DoesNotContain("\"units\"", Core.Core.HandoverJson(one));
    }

    [Theory]
    [InlineData("change: orders-module", "change: Orders Module", "is not [a-z0-9-]+")]
    [InlineData("kind: item\n    order: 1", "kind: epic\n    order: 1", "is not requirement or item")]
    [InlineData("order: 1\n", "order: 2\n", "share order 2")]
    [InlineData("order: 3\n", "order: 0\n", "order must be a whole number from 1")]
    [InlineData("id: wi-order-table", "id: RE-ORD-1", "listed more than once")]
    public async Task A_malformed_change_is_refused_and_says_why(string from, string to, string message)
    {
        var dir = await Edited(t => t.Replace(from, to));
        var ex = await Assert.ThrowsAsync<FactoryRejectedException>(async () => await Load(dir));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public async Task A_change_without_units_is_refused()
    {
        var dir = await Edited(t => t[..t.IndexOf("units:", StringComparison.Ordinal)]);
        var ex = await Assert.ThrowsAsync<FactoryRejectedException>(async () => await Load(dir));
        Assert.Contains("change needs units", ex.Message);
    }
}
