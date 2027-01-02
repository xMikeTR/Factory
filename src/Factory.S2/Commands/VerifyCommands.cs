using Factory.Harness.Sandbox;
using static Factory.S2.CliOptions;
using static Factory.S2.ServiceWiring;

namespace Factory.S2;

/// parity, preview and replay: check the new app against the legacy one or the spec. Not agent runs, no model call.
public static class VerifyCommands
{
    private static string DesigncDir(Dictionary<string, string> opts) =>
        opts.GetValueOrDefault("designc") ?? Environment.GetEnvironmentVariable("FACTORY_DESIGNC_DIR")
            ?? throw new ArgumentException("--designc <designc app dir> (or FACTORY_DESIGNC_DIR) is required");

    private static ISandboxFactory Sandboxes(string image, params (string Label, string? Dir)[] keepOut) =>
        FallbackSandboxFactory.Parse(Environment.GetEnvironmentVariable("FACTORY_SANDBOX")).Contains("docker")
            ? new DockerSandboxFactory(new DockerSandboxOptions(Image: image, NpmFeed: NpmFeedFromEnvironment(keepOut)))
            : new LocalSandboxFactory();

    /// designc's recorder replays every parity scenario on the new app, labelled with the repo's HEAD, and appends the parity_result
    /// rows itself; then uncovered failures become needs_decision rows. Work VM only. 0 pass, 1 fail, 3 could not run, 2 error.
    public static async Task<int> ParityAsync(CommandInput i)
    {
        var repo = Path.GetFullPath(i.Opts.GetValueOrDefault("repo") ?? ".");
        var designc = DesigncDir(i.Opts);
        var git = new Factory.S2.Git.GitWorkspace(repo, Path.Combine(repo, ".factory"));
        var registry = Path.GetFullPath(Required(i.Opts, "registry"));
        var dirty = await Factory.S2.Git.CommitGuard.BlockingPathsAsync(git, repo, registry, i.Ct);
        if (dirty.Count > 0)
        {
            await i.Error.WriteLineAsync(Factory.S2.Git.CommitGuard.Describe("the repo has uncommitted changes", dirty) + ": parity is recorded against a commit, so commit first");
            return 2;
        }
        var check = new Factory.Harness.Registry.ParityCheck(registry, await git.HeadAsync(repo, i.Ct),
            Required(i.Opts, "item"), i.Opts.GetValueOrDefault("base-url"), i.Opts.GetValueOrDefault("adapter"));
        var (recorded, output) = await Factory.Harness.Registry.ParityRecorder.RecordAsync(designc, check, i.Ct);
        await i.Out.WriteAsync(output);
        if (recorded == Factory.Harness.Registry.ParityRecording.Error)
        {
            await i.Error.WriteLineAsync("parity recorder error (no baseline, bad scenario or the app did not open): nothing judged");
            return 2;
        }
        var raised = await Factory.Harness.Registry.ParityDecisionReport.RaiseAsync(registry, DateTimeOffset.UtcNow, i.Ct);
        await i.Out.WriteLineAsync($"parity {recorded} at {check.Commit[..Math.Min(8, check.Commit.Length)]}; {raised} needs_decision raised");
        return recorded switch { Factory.Harness.Registry.ParityRecording.Pass => 0, Factory.Harness.Registry.ParityRecording.Fail => 1, _ => 3 };
    }

    /// Not an agent run: the preview test is generated from the spec. Only the runner image can render an approvable baseline.
    public static async Task<int> PreviewAsync(CommandInput i)
    {
        var designc = DesigncDir(i.Opts);
        var image = Environment.GetEnvironmentVariable("FACTORY_RUNNER_IMAGE") ?? "factory-s2-runner:latest";
        var sandboxes = Sandboxes(image, ("the repo", i.Opts.GetValueOrDefault("repo") ?? "."), ("the registry", Required(i.Opts, "registry")), ("the designc folder", designc));
        var result = await new Factory.S2.Verify.UiPreviewRunner(sandboxes).RunAsync(new Factory.S2.Verify.UiPreviewRequest(
            Required(i.Opts, "registry"), Required(i.Opts, "screen"), i.Opts.GetValueOrDefault("repo") ?? ".", Path.GetFullPath(designc), image,
            Environment.GetEnvironmentVariable("FACTORY_UI_PREVIEW_CMD")), i.Ct);
        await (result.ExitCode == 0 ? i.Out : i.Error).WriteLineAsync(result.Message);
        return result.ExitCode;
    }

    /// Not an agent run, no ledger row: the page against the legacy HAR in a scratch copy of the repo's HEAD (docs/ui-contract-verify.md section 7).
    public static async Task<int> ReplayAsync(CommandInput i)
    {
        var image = Environment.GetEnvironmentVariable("FACTORY_RUNNER_IMAGE") ?? "factory-s2-runner:latest";
        var sandboxes = Sandboxes(image, ("the repo", i.Opts.GetValueOrDefault("repo") ?? "."), ("the registry", Required(i.Opts, "registry")));
        var result = await new Factory.S2.Verify.UiReplayRunner(sandboxes).RunAsync(new Factory.S2.Verify.UiReplayRequest(
            Required(i.Opts, "registry"), Required(i.Opts, "scenario"), i.Opts.GetValueOrDefault("repo") ?? ".",
            Environment.GetEnvironmentVariable("FACTORY_UI_CMD") ?? Factory.S2.UiPageCheck.DefaultCommand), i.Ct);
        await (result.ExitCode == 0 ? i.Out : i.Error).WriteLineAsync(result.Message);
        return result.ExitCode;
    }
}
