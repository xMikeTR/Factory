using Xunit;
using Factory.Core;
using Factory.Harness.Registry;
using Factory.S2;

namespace Factory.Integration.Tests.Registry;

public sealed class StaleHandoverTests : IDisposable
{
    private readonly string _registry = Path.Combine(Path.GetTempPath(), "s2-stale-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_registry, recursive: true);

    private string Freeze(string id, string created, string? workItem, string? change = null)
    {
        var dir = Path.Combine(_registry, "handovers", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "handover.yaml"),
            $"id: {id}\ncreated: \"{created}\"\n{(workItem is null ? "" : $"work_item: \"{workItem}\"\n")}{(change is null ? "" : $"change: {change}\n")}files:\n");
        return dir;
    }

    [Fact]
    public void An_older_handover_of_the_item_is_refused_naming_the_newer_one()
    {
        var old = Freeze("20261211-164cd2d6", "2026-12-11T16:00:00.000Z", "PP-1");
        Freeze("20261211-939a661a", "2026-12-11T17:30:00.000Z", "PP-1");

        var e = Assert.Throws<FactoryRejectedException>(() => CliOptions.RequireNewestHandover(old, _registry, false, false, TextWriter.Null));

        Assert.Contains("a newer handover 20261211-939a661a exists for PP-1; run that one, or pass --allow-stale-handover", e.Errors);
    }

    [Fact]
    public void The_newest_handover_another_items_and_a_resume_are_allowed()
    {
        var old = Freeze("20261211-aaaa0000", "2026-12-11T16:00:00.000Z", "PP-1");
        var newest = Freeze("20261211-bbbb0000", "2026-12-11T17:00:00.000Z", "PP-1");
        Freeze("20261211-cccc0000", "2026-12-11T18:00:00.000Z", "PP-2");

        CliOptions.RequireNewestHandover(newest, _registry, false, false, TextWriter.Null);
        CliOptions.RequireNewestHandover(old, _registry, false, resuming: true, TextWriter.Null);
        Assert.Null(StaleHandover.NewerThan(newest, _registry));
    }

    [Fact]
    public void The_flag_runs_the_older_handover_with_a_warning()
    {
        var old = Freeze("20261211-aaaa0000", "2026-12-11T16:00:00.000Z", "PP-1");
        Freeze("20261211-bbbb0000", "2026-12-11T17:00:00.000Z", "PP-1");
        var log = new StringWriter();

        CliOptions.RequireNewestHandover(old, _registry, true, false, log);

        Assert.Contains("20261211-bbbb0000", log.ToString());
    }

    [Fact]
    public void A_change_handover_is_compared_with_the_same_change_only()
    {
        var old = Freeze("20261211-aaaa0000", "2026-12-11T16:00:00.000Z", null, "mod-a");
        Freeze("20261211-bbbb0000", "2026-12-11T17:00:00.000Z", null, "mod-b");
        Assert.Null(StaleHandover.NewerThan(old, _registry));
        Freeze("20261211-cccc0000", "2026-12-11T18:00:00.000Z", null, "mod-a");
        Assert.Equal("20261211-cccc0000", StaleHandover.NewerThan(old, _registry));
    }
}
