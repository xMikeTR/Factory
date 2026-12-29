namespace Factory.Harness.Sandbox;

/// What is wrong with the docker sandbox on this machine, before anything starts: a plain line and the fixes, instead of a crash.
/// The OS and the PATH lookup are injected (as ExecutableLookup does), so both are testable anywhere.
public sealed record SandboxProblem(string What, IReadOnlyList<string> Fixes)
{
    public override string ToString() => What + string.Concat(Fixes.Select(f => "\n  fix: " + f));
}

public static class SandboxPreflight
{
    private const string UseLocal = "or run without containers: factory-s2 config set FACTORY_SANDBOX local   (see docs/sandbox.md)";

    /// null when the named sandboxes can start. Only the docker sandbox has a precondition here: a container engine on the PATH. On native Windows
    /// the sandbox runs in the podman machine's VM, which ProblemAsync asks about. `localFallbackOk`: a `local` entry follows, so
    /// a docker that cannot start is skipped (and ledgered) instead of stopping the command.
    public static SandboxProblem? Problem(IReadOnlyList<string> sandboxes, bool localFallbackOk, bool isWindows, Func<string, bool> onPath, string engine)
    {
        if (!sandboxes.Contains("docker") || localFallbackOk) return null;
        if (onPath(engine)) return null;
        return new($"the sandbox needs a container engine and {engine} is not on the PATH",
            [engine == "podman" ? "factory-s2 config set FACTORY_CONTAINER_ENGINE docker   (if you use docker), or install podman" : $"install {engine}", UseLocal]);
    }

    /// Runs the container engine with these arguments: exit code and its output. Injected, so tests answer for a machine that is not there.
    public delegate Task<(int Exit, string Output)> EngineRun(IReadOnlyList<string> args, CancellationToken ct);

    /// What crun says when the cgroup controllers behind --memory, --cpus or --pids-limit are not delegated (rootless podman in WSL).
    public const string CgroupLimitPattern = @"controller\W{0,3}(cpu|pids|memory)\W{0,3}\s*is not available|open [^\n]*memory\.max[^\n]*no such file";

    public static bool IsCgroupLimitError(string output) => System.Text.RegularExpressions.Regex.IsMatch(output, CgroupLimitPattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public const string CgroupCause = "the rootless podman cgroup subtree has no delegated controllers (cpu, pids, memory), so the sandbox's --memory, --cpus and --pids-limit cannot apply. The limits are part of the sandbox and are not dropped";
    /// Two ways out, both the owner's choice: neither is done by this tool.
    public static readonly IReadOnlyList<string> CgroupFixes =
    [
        "option (a), you choose: podman machine set --rootful (restarts the machine). Rootful has SEPARATE storage: images and containers made rootless (for example a Langfuse stack) are not visible until you switch back with podman machine set --rootful=false, and the runner image must be rebuilt (factory-s2 setup --section sandbox)",
        "option (b), you choose: inside the machine (podman machine ssh) delegate the controllers: a drop-in for user@.service with Delegate=cpu cpuset io memory pids (systemctl edit user@.service), then restart the machine. See docs/sandbox.md, cgroup limits on rootless podman",
    ];

    /// A reason that can be printed: only fixed text, chosen by a known phrase in the engine's output. Nothing of the output itself is repeated,
    /// because it can hold tokens, user names or paths. null when no known phrase is there.
    public static string? KnownPhrase(string output)
    {
        foreach (var (pattern, text) in KnownPhrases)
            if (System.Text.RegularExpressions.Regex.IsMatch(output, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return text;
        return null;
    }

    private static readonly (string Pattern, string Text)[] KnownPhrases =
    [
        (CgroupLimitPattern, "cgroup controller not available"),
        (@"permission denied", "permission denied"),
        (@"operation not permitted", "operation not permitted"),
        (@"read-only file system", "read-only file system"),
        (@"no space left on device", "no space left on device"),
        (@"certificate verification failed|certificate verify failed", "certificate verification failed"),
    ];

    public static string SafeReason(string output) => KnownPhrase(output) ?? "unknown engine error, details not shown";

    public const long SandboxMemoryBytes = 4L * 1024 * 1024 * 1024;

    /// The same checks as Problem, then on native Windows what only the engine can tell: the podman machine (a VM) is running, the runner image is in it,
    /// and the VM has the memory the sandbox asks for. Each answer is a fix to paste. Nothing from the engine's own output is repeated (it can hold paths or names).
    public static async Task<SandboxProblem?> ProblemAsync(IReadOnlyList<string> sandboxes, bool localFallbackOk, bool isWindows, Func<string, bool> onPath,
        string engine, EngineRun run, string image, CancellationToken ct, Action<string>? limitsStatus = null)
    {
        if (Problem(sandboxes, localFallbackOk, isWindows, onPath, engine) is { } basic) return basic;
        if (!isWindows || !sandboxes.Contains("docker") || localFallbackOk)
        {
            limitsStatus?.Invoke("cgroup limits not verified (skipped: the probe runs only for the docker sandbox on native Windows)");
            return null;
        }

        var podman = engine == "podman";
        var (exit, memText) = await run(podman ? ["info", "--format", "{{.Host.MemTotal}}"] : ["info", "--format", "{{.MemTotal}}"], ct);
        if (exit != 0)
            return podman
                ? new("the podman machine is not running (podman cannot reach its VM)",
                    ["podman machine start", "no machine yet: factory-s2 setup --section sandbox   (it offers to create and start one)", UseLocal])
                : new($"{engine} cannot reach its engine", ["start Docker Desktop (or the engine's service) and try again", UseLocal]);

        var (imageExit, _) = await run(["image", "inspect", "--format", "{{.Id}}", image], ct);
        if (imageExit != 0)
            return new($"the runner image {image} is not in {engine}", ["factory-s2 setup --section sandbox   (builds it; about 5 GB, takes several minutes)", UseLocal]);

        if (long.TryParse(memText.Trim(), out var bytes) && bytes > 0 && bytes < SandboxMemoryBytes)
            return new($"the {engine} VM has {bytes / (1024.0 * 1024 * 1024):0.#} GB of memory and the sandbox asks for 4 GB",
                podman
                    ? ["a WSL machine (the usual one) takes its memory from WSL: in %UserProfile%\\.wslconfig under [wsl2] set memory=6GB, then run: wsl --shutdown (this stops every running WSL distro), then: podman machine start",
                        "a Hyper-V machine only: podman machine stop, then podman machine set --memory 6144, then podman machine start"]
                    : ["raise the memory limit in Docker Desktop (Settings, Resources) to at least 6 GB"]);

        // The same limit flags a run uses, on a container that does nothing: the memory above says what the VM has, this says whether cgroups can apply it.
        var limits = DockerSandbox.ResourceLimitArgs(new DockerSandboxOptions(Image: image));
        var (limitExit, limitOut) = await run(["run", "--rm", .. limits, image, "true"], ct);
        if (limitExit != 0 && IsCgroupLimitError(limitOut))
            return new($"the {engine} machine cannot apply the sandbox's resource limits: {CgroupCause}", CgroupFixes);
        // Only a probe that ran and succeeded proves the limits; any other failure is inconclusive and never stops a run.
        limitsStatus?.Invoke(limitExit == 0 ? "cgroup limits verified" : $"cgroup limits not verified (inconclusive: {SafeReason(limitOut)})");
        return null;
    }

    /// The environment variables an image must declare for commands run in it to find what the image carries (today the browser: CHROME_PATH).
    /// An image built before one was added lacks it, and a UI check then looks for a browser that is not there.
    public static readonly IReadOnlyList<string> ImageEnv = ["CHROME_PATH"];

    /// A runner image that exists but predates what the Factory now expects of it: a plain line and the rebuild. null when the image is current,
    /// or when it is not there to read (a missing image or engine is reported elsewhere, and a probe that cannot run must not stop a run).
    public static async Task<SandboxProblem?> StaleImageProblemAsync(IReadOnlyList<string> sandboxes, string engine, EngineRun run, string image, CancellationToken ct)
    {
        if (!sandboxes.Contains("docker")) return null;
        int exit; string env;
        try { (exit, env) = await run(["image", "inspect", "--format", "{{range .Config.Env}}{{println .}}{{end}}", image], ct); }
        catch (System.ComponentModel.Win32Exception) { return null; } // no engine to ask: ProblemAsync says that
        if (exit != 0 || string.IsNullOrWhiteSpace(env)) return null; // no answer to read (an image always declares PATH)
        var declared = env.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split('=')[0]).ToHashSet();
        var missing = ImageEnv.Where(v => !declared.Contains(v)).ToList();
        if (missing.Count == 0) return null;
        return new($"the runner image {image} is out of date: it does not declare {string.Join(", ", missing)}, so task checks and agent commands cannot find the browser it carries",
            ["rebuild the image: factory-s2 setup --section sandbox   (or: sh docker/runner/build.sh, with FACTORY_CONTAINER_ENGINE=" + engine + ")"]);
    }

    /// The real engine, with the environment the sandbox itself uses to reach it.
    public static EngineRun RealEngine(string engine) => async (args, ct) =>
    {
        var r = await ProcessRunner.RunAsync(engine, args, Environment.CurrentDirectory, TimeSpan.FromSeconds(30), DockerSandbox.DockerCliEnv(), ct, inheritEnvironment: false);
        return (r.TimedOut ? 124 : r.ExitCode, r.Output);
    };
}
