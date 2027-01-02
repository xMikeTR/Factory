using Factory.Core;
using Factory.Harness;
using Factory.Harness.Telemetry;
using Factory.S2.Quality;
using static Factory.S2.CliOptions;
using static Factory.S2.ServiceWiring;

namespace Factory.S2;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// factory-s2 ux-review: freeze-time screenshots for one human review; --judge also scores them with the model (a paid call,
/// a gradient, never a gate). With --judge --item <id> --registry <path> [--judge-name ux] [--threshold 3.5] the mean is also
/// written as that item's `item_judge` row.
public static class UxReviewCommand
{
    private const string NoScreenshotCommand =
        "FACTORY_SCREENSHOT_CMD is not set: the command that writes <element>__<state>__<breakpoint>.png files to $FACTORY_SCREENSHOT_DIR";

    public static async Task<int> RunAsync(CommandInput i)
    {
        var settings = FactorySettings.FromEnvironment(Required(i.Opts, "repo"), i.Opts.GetValueOrDefault("registry"), i.Opts.GetValueOrDefault("base"));
        if (settings.Ui.ScreenshotCommand is not { } shotCommand)
        {
            await i.Error.WriteLineAsync(NoScreenshotCommand);
            return 1;
        }
        var runId = i.Opts.GetValueOrDefault("run-id") ?? $"ux-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        Directory.CreateDirectory(settings.Workspace.StateDir);
        using var cts = RunCommands.CancelOnCtrlC();
        var handover = await ReadHandoverAsync(i, settings, cts.Token);
        var env = RunCommands.ProcessEnvironment();
        using var tracing = FactoryTelemetry.CreateTracerProvider(env);
        using var services = Services(settings, runId, env, new DryRunPullRequests(Path.Combine(settings.Workspace.StateDir, "runs", runId)));
        var result = await UxReviewRunner.RunAsync(services, handover, runId, shotCommand, settings.Workspace.RepoPath, i.Opts.ContainsKey("judge"), cts.Token);
        await i.Out.WriteAsync(UxReviewRunner.Render(result));
        if (WantsItemJudgement(i.Opts, result))
            await i.Out.WriteLineAsync(await RecordItemJudgementAsync(i.Opts, services, settings, result, cts.Token));
        await i.Out.WriteLineAsync($"screenshots kept in {Path.Combine(settings.Workspace.RunDir(runId), "ux-screenshots")}");
        return result.Shots.Count > 0 ? 0 : 1;
    }

    private static async Task<Handover> ReadHandoverAsync(CommandInput i, FactorySettings settings, CancellationToken ct) =>
        Core.ParseHandover(await File.ReadAllTextAsync(await HandoverInput.ResolveAsync(Required(i.Opts, "handover"), settings.Workspace.StateDir, ct), ct));

    /// --item and --registry both given, and the judge scored something.
    public static bool WantsItemJudgement(Dictionary<string, string> opts, UxReviewResult result) =>
        opts.ContainsKey("item") && opts.ContainsKey("registry") && result.Scores.Count > 0;

    public static double Threshold(Dictionary<string, string> opts) =>
        double.Parse(opts.GetValueOrDefault("threshold") ?? "3.5", System.Globalization.CultureInfo.InvariantCulture);

    /// The judge's mean score for the item at HEAD, as an `item_judge` row (a gradient: never decides Done). Returns the line to print.
    private static async Task<string> RecordItemJudgementAsync(Dictionary<string, string> opts, FactoryServices services,
        FactorySettings settings, UxReviewResult result, CancellationToken ct)
    {
        var threshold = Threshold(opts);
        var (score, pass) = UxReview.itemJudgement(threshold, Microsoft.FSharp.Collections.ListModule.OfSeq(result.Scores.Select(x => Tuple.Create(x.Shot, x.Score)))).Value;
        var commit = await services.Git.HeadAsync(settings.Workspace.RepoPath, ct);
        var rubricHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(UxReview.rubric)))[..16];
        var item = opts["item"];
        await Factory.Harness.Registry.ItemJudgeReport.WriteAsync(opts["registry"],
            new Factory.Harness.Registry.ItemJudgement(item, opts.GetValueOrDefault("judge-name") ?? "ux", score, threshold, commit, Roles.UxJudge, rubricHash),
            DateTimeOffset.UtcNow, ct);
        return JudgementLine(item, score, threshold, pass, commit);
    }

    public static string JudgementLine(string item, double score, double threshold, bool pass, string commit) =>
        $"item_judge {item}: {score:0.0} vs {threshold:0.0} ({(pass ? "pass" : "fail")}) at {commit[..Math.Min(8, commit.Length)]}";
}
