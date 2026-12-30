using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Harness;
using Factory.Harness.Sandbox;

namespace Factory.S2.Setup;

/// Everything the sandbox section touches outside this process, injected: finding programs, running them, the image inputs, the probe. Tests
/// replace each, so every branch (Windows included) runs on any OS; nothing here is installed or started without being asked.
public sealed record SandboxSetupEnv
{
    public Func<string, string?> Find { get; init; } = ExecutableLookup.FindOnProcessPath;
    /// file, args, working directory, timeout, a line callback (progress), token.
    public Func<string, IReadOnlyList<string>, string, TimeSpan, Action<string>?, CancellationToken, Task<ProcessResult>> Run { get; init; } = RunForReal;
    public Func<string?> RepoRoot { get; init; } = FindRepoRoot;
    public Func<IReadOnlyList<string>, string> InputsHash { get; init; } = HashInputs;
    public Func<string, string, string?, CancellationToken, Task<IReadOnlyList<ProbeStep>>> Probe { get; init; } = SandboxProbe.RunAsync;
    /// npm on its own, run once with the chosen user; its failure is a warning, never a failure of the sandbox.
    public Func<string, string, string?, CancellationToken, Task<IReadOnlyList<ProbeStep>>> NpmProbe { get; init; } = SandboxProbe.RunNpmAsync;
    public Func<string, bool> DirExists { get; init; } = Directory.Exists;
    /// True when docker/runner/certs holds a corporate proxy CA (*.crt): an image without the inputs label cannot be trusted to include it.
    public Func<string, bool> HasCerts { get; init; } = runner => Directory.Exists(Path.Combine(runner, "certs")) && Directory.EnumerateFiles(Path.Combine(runner, "certs"), "*.crt").Any();

    private static Task<ProcessResult> RunForReal(string file, IReadOnlyList<string> args, string cwd, TimeSpan timeout, Action<string>? onLine, CancellationToken ct) =>
        ProcessRunner.RunAsync(file, args, cwd, timeout, ct: ct, onLine: onLine);

    /// The factory clone this binary runs from (it is installed as `dotnet run` of the clone): the folder holding docker/runner/Dockerfile.
    public static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "docker", "runner", "Dockerfile"))) return d.FullName;
        return null;
    }

    /// A hash over the files that go into the image. Line endings are normalised so a CRLF checkout hashes like an LF one.
    public static string HashInputs(IReadOnlyList<string> dirs)
    {
        using var sha = SHA256.Create();
        foreach (var dir in dirs)
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var rel = Path.GetRelativePath(dir, f).Replace('\\', '/');
                // docker/runner/.dockerignore lets only certs/*.crt into the image, so only those count as inputs.
                if (rel.StartsWith("certs/", StringComparison.Ordinal) && !rel.EndsWith(".crt", StringComparison.Ordinal)) continue;
                if (rel.Split('/').Any(p => p is "node_modules" or "__pycache__" or ".venv" or ".git" or "bin" or "obj" or ".pytest_cache")) continue;
                var bytes = File.ReadAllBytes(f).Where(b => b != (byte)'\r').ToArray();
                var head = Encoding.UTF8.GetBytes(rel + "\0");
                sha.TransformBlock(head, 0, head.Length, null, 0);
                sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
            }
        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }
}

public sealed record SandboxSetupResult(bool Ok, string? ContainerUser, string? DesigncDir);

/// `factory-s2 setup --section sandbox`: finds or starts the container engine, builds the runner image when it is missing or its inputs changed, then
/// tests the sandbox for real on a scratch folder. Safe to re-run; one line per step with its time. A failure prints a cause and a fix and nothing
/// that came from the machine (no paths, names or tokens), so it can be pasted into a chat.
public static class SandboxSetup
{
    public const string InputsLabel = "factory.inputs";

    public static async Task<SandboxSetupResult> RunAsync(SandboxSetupEnv env, SetupContext ctx, string engine, string image, string designcDir,
        Func<string, bool, bool> confirm, Func<string, string, string> askPath, TextWriter o, CancellationToken ct)
    {
        void Ok(string what, TimeSpan took) => o.WriteLine($"ok    {what} ({took.TotalSeconds:0.0}s)");
        SandboxSetupResult Fail(string what, TimeSpan took, params string[] fixes)
        {
            o.WriteLine($"FAIL  {what} ({took.TotalSeconds:0.0}s)");
            // Diagnose's lines carry their own "cause:" / "fix:" label; a bare line is a fix. Each label is printed once.
            foreach (var f in fixes) o.WriteLine(f.StartsWith("cause:") || f.StartsWith("fix:") ? $"  {f}" : $"  fix: {f}");
            return new(false, null, null);
        }
        SandboxSetupResult Stop(string what, params string[] fixes) => Fail(what, TimeSpan.Zero, fixes);
        string Info() => engine == "podman" ? "{{.Host.MemTotal}}" : "{{.MemTotal}}";
        Task<ProcessResult> Engine(IReadOnlyList<string> args, TimeSpan t, Action<string>? line = null, string? cwd = null) =>
            env.Run(engine, args, cwd ?? Environment.CurrentDirectory, t, line, ct);
        Action<string> Stream(Func<string, bool>? keep = null) => line =>
        {
            if (keep is not null && !keep(line)) return;
            var clean = new string(line.Where(c => c >= ' ' && c < 127).ToArray()).Trim();
            if (clean.Length > 0) o.WriteLine("      " + (clean.Length > 110 ? clean[..110] + "..." : clean));
        };

        // the name of a machine that podman lists as running (null when none, or the list cannot be read)
        async Task<string?> RunningMachineAsync()
        {
            var json = await Engine(["machine", "list", "--format", "json"], TimeSpan.FromSeconds(60));
            if (!json.Succeeded) return null;
            try
            {
                using var doc = JsonDocument.Parse(json.Output);
                foreach (var m in doc.RootElement.EnumerateArray())
                    if (m.TryGetProperty("Running", out var r) && r.ValueKind == JsonValueKind.True)
                        return m.TryGetProperty("Name", out var n) ? n.GetString()?.TrimEnd('*') ?? "" : "";
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { }
            return null;
        }

        // another tool (a Langfuse stack, say) left a different machine running: true when podman's default connection is not the running machine's
        async Task<bool> OtherMachineIsDefaultAsync(string running)
        {
            var json = await Engine(["system", "connection", "list", "--format", "json"], TimeSpan.FromSeconds(60));
            if (!json.Succeeded) return false;
            try
            {
                using var doc = JsonDocument.Parse(json.Output);
                string? def = null; var hasRunning = false;
                foreach (var c in doc.RootElement.EnumerateArray())
                {
                    var name = c.TryGetProperty("Name", out var n) ? n.GetString() : null;
                    if (name == running) hasRunning = true;
                    if (c.TryGetProperty("Default", out var d) && d.ValueKind == JsonValueKind.True) def = name;
                }
                return hasRunning && def is not null && def != running && def != running + "-root";
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { return false; }
        }

        // null when podman answers again; otherwise the failed result. `running` is null when the name is not known.
        async Task<SandboxSetupResult?> RecoverStaleAsync(string? running)
        {
            var sw2 = Stopwatch.StartNew();
            const string cause = "podman reports the machine as running, but its socket does not answer";
            if (running is { Length: > 0 } && await OtherMachineIsDefaultAsync(running)
                && confirm($"Podman's default connection is a different machine than the one running ({running}). Make {running} the default (podman system connection default {running})?", true))
            {
                await o.WriteLineAsync($"      switching the default connection to {running}");
                await Engine(["system", "connection", "default", running], TimeSpan.FromSeconds(60));
                if ((await Engine(["info", "--format", Info()], TimeSpan.FromSeconds(60))).Succeeded) return null;
            }
            if (!confirm("The podman machine is running but not answering (often after sleep or a VPN change). Restart it now (podman machine stop, then start)? This stops every container running in it, Langfuse included.", true))
                return Fail("the podman machine was not restarted", sw2.Elapsed, $"cause: {cause}", "fix: podman machine stop, then podman machine start, then this setup again",
                    "fix: if stop hangs: wsl --shutdown (stops every WSL distro), then podman machine start");
            await o.WriteLineAsync("      restarting the machine (podman machine stop, then podman machine start)");
            var stop = await Engine(["machine", "stop"], TimeSpan.FromMinutes(2));
            var start2 = stop.TimedOut ? stop : await Engine(["machine", "start"], TimeSpan.FromMinutes(10));
            if ((await Engine(["info", "--format", Info()], TimeSpan.FromSeconds(60))).Succeeded) return null;
            return Fail("the podman machine did not come back after a restart", sw2.Elapsed, $"cause: {cause}", "fix: podman machine stop, then podman machine start, then this setup again",
                "fix: if stop hangs: wsl --shutdown (stops every WSL distro), then podman machine start");
        }

        o.WriteLine($"Sandbox setup for {engine}. Safe to run again; nothing is installed.");

        // 1. the engine
        var sw = Stopwatch.StartNew();
        if (env.Find(engine) is null)
            return Fail($"{engine} is not on the PATH", sw.Elapsed, engine == "podman"
                ? ["install podman (on Windows: winget install RedHat.Podman, or the installer from podman.io), open a new PowerShell, run this again", "or: factory-s2 config set FACTORY_CONTAINER_ENGINE docker   (if you use docker)"]
                : [$"install {engine}, open a new terminal, run this again"]);

        var info = await Engine(["info", "--format", Info()], TimeSpan.FromSeconds(60));
        if (!info.Succeeded)
        {
            if (engine != "podman" || !ctx.IsWindows)
                return Fail($"{engine} is installed but its engine is not reachable", sw.Elapsed,
                    engine == "podman" ? ["start the podman service (systemctl --user start podman.socket)"] : ["start Docker (Docker Desktop, or the docker service)"]);

            var list = await Engine(["machine", "list", "--format", "{{.Name}}"], TimeSpan.FromSeconds(60));
            var machines = list.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => !l.StartsWith("Error", StringComparison.OrdinalIgnoreCase)).ToList();
            if (machines.Count == 0)
            {
                o.WriteLine("      no podman machine exists (on Windows podman runs containers in a small Linux VM)");
                var wsl = env.Find("wsl") is not null && (await env.Run("wsl", ["--status"], Environment.CurrentDirectory, TimeSpan.FromSeconds(30), null, ct)).Succeeded;
                if (!wsl)
                {
                    var hv = env.Find("powershell") is not null
                        && (await env.Run("powershell", ["-NoProfile", "-Command", "(Get-CimInstance Win32_ComputerSystem).HypervisorPresent"], Environment.CurrentDirectory, TimeSpan.FromSeconds(30), null, ct)).Output.Contains("True");
                    return hv
                        ? Fail("WSL2 is not available; Hyper-V is, but this setup does not drive podman's Hyper-V mode", sw.Elapsed,
                            "enable WSL2 (an administrator runs: wsl --install --no-distribution, then restart), or create the machine yourself with CONTAINERS_MACHINE_PROVIDER=hyperv", "or run without containers: factory-s2 config set FACTORY_SANDBOX local")
                        : Fail("neither WSL2 nor Hyper-V is available, so podman cannot run containers on this machine", sw.Elapsed,
                            "ask IT to enable WSL2 (virtualization in the BIOS, then: wsl --install --no-distribution), or run without containers: factory-s2 config set FACTORY_SANDBOX local");
                }
                if (!confirm("Create a podman machine now (podman machine init, downloads a Linux image of a few hundred MB) and start it?", false))
                    return Stop("no podman machine and none was created", "run: podman machine init   then: podman machine start   then this setup again");
                o.WriteLine("      creating the machine (podman machine init)");
                var init = await Engine(["machine", "init"], TimeSpan.FromMinutes(30), Stream());
                if (!init.Succeeded) return Fail("podman machine init failed", sw.Elapsed, Diagnose(init.Output, null, engineStage: true, machineInit: true).ToArray());
            }
            else
            {
                // a machine that is running while podman cannot reach it: its socket or ssh forward went stale (sleep, VPN change, WSL restart)
                var running = await RunningMachineAsync();
                if (running is not null)
                {
                    var stale = await RecoverStaleAsync(running);
                    if (stale is not null) return stale;
                    info = new ProcessResult(0, "", TimeSpan.Zero, false);
                }
                else if (!confirm("The podman machine is not running. Start it now (podman machine start)?", true))
                    return Stop("the podman machine was not started", "run: podman machine start   then this setup again");
            }
            if (!info.Succeeded)
            {
            o.WriteLine("      starting the machine (podman machine start)");
            // podman prints a page of progress and WSL noise while it starts: it is captured and shown only when the machine does not come up.
            var start = await Engine(["machine", "start"], TimeSpan.FromMinutes(10));
            // podman says "already running" when the machine is up but its socket is stale; the info call below is what decides.
            info = await Engine(["info", "--format", Info()], TimeSpan.FromSeconds(60));
            if (!info.Succeeded && start.Output.Contains("already running", StringComparison.OrdinalIgnoreCase))
            {
                var stale = await RecoverStaleAsync(null);
                if (stale is not null) return stale;
                info = await Engine(["info", "--format", Info()], TimeSpan.FromSeconds(60));
            }
            if (!info.Succeeded)
            {
                foreach (var l in start.Output.Split('\n').Select(l => new string(l.Where(c => c >= ' ' && c < 127).ToArray()).Trim()).Where(l => l.Length > 0).TakeLast(15))
                    await o.WriteLineAsync("      " + (l.Length > 110 ? l[..110] + "..." : l));
                return Fail("the podman machine did not start", sw.Elapsed, Diagnose(start.Output, null, engineStage: true).ToArray());
            }
            }
        }
        Ok($"{engine} is running", sw.Elapsed);

        // 2. the image
        sw.Restart();
        if (env.RepoRoot() is not { } repo)
            return Fail("cannot find docker/runner: this setup must run from the factory clone", sw.Elapsed, "run factory-s2 from the clone you installed it from (git pull there first)");
        var pythonDir = designcDir.Length > 0 ? Path.Combine(designcDir, "python") : "";
        if (pythonDir.Length == 0 || !env.DirExists(pythonDir))
        {
            designcDir = askPath("Path of designc's app folder (the one that holds python/)", designcDir);
            pythonDir = Path.Combine(designcDir, "python");
        }
        if (!env.DirExists(pythonDir))
            return Fail("designc's python folder was not found in the folder given", sw.Elapsed, "point at designc's app folder (the one holding python/): factory-s2 setup --section sandbox", "or: factory-s2 config set FACTORY_DESIGNC_DIR <that folder>");

        var runner = Path.Combine(repo, "docker", "runner");
        var pobserve = Path.Combine(repo, "tools", "pobserve-parser");
        var hash = env.InputsHash([runner, pobserve, pythonDir]);
        var label = await Engine(["image", "inspect", "--format", "{{index .Config.Labels \"" + InputsLabel + "\"}}", image], TimeSpan.FromSeconds(60));
        var have = label.Succeeded ? label.Output.Trim() : null;
        if (have == hash) Ok($"runner image {image} is current", sw.Elapsed);
        else if (have is "" or "<no value>" && !env.HasCerts(runner))
            Ok($"runner image {image} exists (built outside this setup, so its inputs are unknown; to rebuild: {engine} rmi {image}, then run this again)", sw.Elapsed);
        else
        {
            o.WriteLine($"      {(have is null ? "the runner image is missing" : have is "" or "<no value>" ? "the runner image has no inputs label (built with an older build.sh) and docker/runner/certs holds a CA" : "the runner image's inputs changed")}: building it. This is about 5 GB and takes several minutes; progress follows.");
            var build = await env.Run(engine,
                ["build", "-t", image, "--label", $"{InputsLabel}={hash}", "--build-context", $"pobserve-parser={pobserve}", "--build-context", $"designc-python={pythonDir}", "."],
                runner, TimeSpan.FromMinutes(90), Stream(l => Regex.IsMatch(l, @"^(STEP \d+/\d+|\[\d+/\d+\]|#\d+ \[|COMMIT|Successfully)")), ct);
            if (!build.Succeeded) return Fail(build.TimedOut ? "the image build ran out of time (90 minutes)" : "the image build failed", sw.Elapsed, Diagnose(build.Output).ToArray());
            Ok($"built runner image {image}", sw.Elapsed);
        }

        // 3. the engine's own limits (Windows: the VM's memory)
        sw.Restart();
        string? limits = null;
        var problem = await SandboxPreflight.ProblemAsync(["docker"], false, ctx.IsWindows, _ => true, engine,
            async (args, c) => { var r = await env.Run(engine, args, Environment.CurrentDirectory, TimeSpan.FromSeconds(60), null, c); return (r.TimedOut ? 124 : r.ExitCode, r.Output); }, image, ct, limitsStatus: v => limits = v);
        if (problem is not null) return Fail(problem.What, sw.Elapsed, [.. problem.Fixes]);
        Ok("the engine has the image and the memory the sandbox asks for", sw.Elapsed);
        if (limits is not null) o.WriteLine(limits.StartsWith("cgroup limits verified") ? $"ok    {limits}" : $"WARN  {limits}. This does not stop setup.");

        // The npm check runs once, after a user is chosen, and only ever warns: a company can block the public registry and use a private feed.
        async Task NpmCheck(string? user)
        {
            o.WriteLine("      checking npm (one run, with that user)");
            var steps = await env.NpmProbe(engine, image, user, ct);
            foreach (var s in steps.Where(s => s.Ok)) Ok(s.Name, s.Took);
            var failed = steps.FirstOrDefault(s => !s.Ok);
            if (failed is null) return;
            o.WriteLine($"WARN  npm check failed at: {failed.Name} ({failed.Took.TotalSeconds:0.0}s). The sandbox itself works; this does not stop setup.");
            foreach (var l in Diagnose(failed.Output, failed.Name)) o.WriteLine($"  {l}");
            o.WriteLine("      a repo with a private npm feed uses its own .npmrc and login, which this check does not use, so that is not tested here");
        }

        // 4. the sandbox itself, as a run would use it
        var candidates = ctx.IsWindows ? new string?[] { "0:0", "1000:1000", ContainerUsers.KeepId } : [null];
        var configured = ctx.Env.GetValueOrDefault("FACTORY_CONTAINER_USER");
        if (!string.IsNullOrEmpty(configured)) candidates = [configured];
        IReadOnlyList<ProbeStep>? last = null;
        foreach (var user in candidates)
        {
            o.WriteLine($"      testing the sandbox{(user is null ? "" : $" as user {user}")}");
            last = await env.Probe(engine, image, user, ct);
            foreach (var s in last.Where(s => s.Ok)) Ok(s.Name, s.Took);
            if (last.All(s => s.Ok))
            {
                o.WriteLine(user is null ? "      the sandbox works" : $"      the sandbox works as user {user}; FACTORY_CONTAINER_USER={user} will be saved when you confirm the write below");
                await NpmCheck(user);
                return new(true, ctx.IsWindows ? user : null, designcDir.Length > 0 ? designcDir : null);
            }
            var failed = last.First(s => !s.Ok);
            o.WriteLine($"      step failed as user {user ?? "default"}: {failed.Name}");
            o.WriteLine($"      engine said: {ErrorDetail(failed.Output)}");
            if (user == "0:0" && Regex.IsMatch(failed.Output, @"permission denied|operation not permitted|cannot access", RegexOptions.IgnoreCase))
                o.WriteLine("      expected for 0:0: the sandbox drops all capabilities (--cap-drop ALL), including the ones root needs to chmod or enter a folder it does not own; the next user is tried");
        }
        var bad = last!.First(s => !s.Ok);
        return Fail($"the sandbox test failed at: {bad.Name}", bad.Took, Diagnose(bad.Output, bad.Name).ToArray());
    }

    /// Why a candidate user failed, as fixed text only: a known phrase found in the engine's output, else "details not shown". The output itself is
    /// never repeated (it can hold tokens, user names or paths), and there is no verbose path.
    internal static string ErrorDetail(string output) => SandboxPreflight.KnownPhrase(output) ?? "engine error (details not shown)";

    /// The likely cause and the fix, from the engine's output. Only fixed text comes back: nothing from the output is repeated.
    /// Only the tail of the output is judged (a normal build log is full of "openssl" and "ca-certificates"), and only real error phrases count.
    public static IReadOnlyList<string> Diagnose(string output, string? step = null, bool engineStage = false, bool machineInit = false)
    {
        var tail = string.Join("\n", output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(30)).ToLowerInvariant();
        // crun: the limits cannot apply (rootless podman, no delegated cgroup controllers). Checked first: its text also mentions "no such file".
        if (SandboxPreflight.IsCgroupLimitError(tail))
            return [$"cause: {SandboxPreflight.CgroupCause}", .. SandboxPreflight.CgroupFixes.Select(f => "fix: " + f)];
        const string CertFix = "fix: build the image with your company's root certificate: put it in docker/runner/certs and see docs/sandbox.md, \"Behind a corporate proxy\". Adding it to the podman machine does not help a RUN step in a container build, because the build does not read the machine's trust store";
        const string EngineCertFix = "fix: add your company's root certificate to the podman machine (podman machine ssh, then update the CA store), or ask IT how the proxy is meant to be trusted. This is the engine's own download (machine image or base image), which uses the machine's trust, not the docker/runner/certs folder";
        const string InitCertFix = "fix: the podman machine does not exist yet, so the machine image was downloaded by this computer, which uses the host's trust: install your company's root certificate in the operating system trust store (Windows: Trusted Root Certification Authorities), or point podman at it with a host CA config (a .crt in %USERPROFILE%\\.config\\containers\\certs.d\\<registry>), or ask IT how the proxy is meant to be trusted. podman machine ssh will not work until the machine exists";
        // Where the failure happened: the engine itself (machine init/start, or pulling a base image) or a RUN step inside the build.
        // The failing stage is the one named by the LAST FROM/RUN header before the error: a RUN that succeeded earlier does not make a later FROM pull a RUN failure.
        var header = new Regex(@"^(?:\[\d+/\d+\]\s*)?(?:step \d+/\d+\s*:\s*|#\d+ \[[^\]]*\]\s*)?(from|run)\b");
        string? lastStage = null;
        foreach (var line in tail.Split('\n'))
            if (header.Match(line) is { Success: true } hm) lastStage = hm.Groups[1].Value;
        // BuildKit stages report in parallel, so the last header can belong to another stage: its own failed-step summary
        // (`> [stage n/m] RUN ...` under the dashes, or `failed to solve: process "..." did not complete`) names the step that failed, and wins.
        var failedStep = Regex.Match(tail, @"^>\s*\[[^\]]*\]\s*(from|run)\b", RegexOptions.Multiline);
        if (failedStep.Success) lastStage = failedStep.Groups[1].Value;
        else if (Regex.IsMatch(tail, @"failed to solve: process ""[^""]*"" did not complete")) lastStage = "run";
        var inRunStep = lastStage == "run";
        var engineSide = engineStage || lastStage == "from" || (!inRunStep && Regex.IsMatch(tail, @"pulling|trying to pull|getting image source|copying blob|manifest|registry|load metadata"));
        if (Regex.IsMatch(tail, @"server certificate verification failed|certificate verification failed") && !engineSide)
            return ["cause: git inside the build does not trust the certificate it was given. This is usually a company proxy that re-signs TLS traffic", CertFix];
        if (Regex.IsMatch(tail, @"x509:|certificate verify failed|certificate verification failed|unable to get local issuer certificate|unable to verify the first certificate|self.signed certificate|self_signed_cert_in_chain|cert_untrusted|unknown authority|ssl certificate problem|tls: failed to verify|tls: bad certificate"))
            return ["cause: a certificate error. This is usually a company proxy that re-signs TLS traffic, so the machine does not trust the certificate it sees", machineInit ? InitCertFix : engineSide ? EngineCertFix : CertFix];
        if (Regex.IsMatch(tail, @"was not found in any of the following sources"))
            return ["cause: gradle could not find a dependency in any repository. Behind a company proxy this is often a hidden TLS error (gradle reports the failed download as a missing artifact), not a missing package", CertFix];
        if (Regex.IsMatch(tail, @"no space left on device|disk quota exceeded|enospc"))
            return ["cause: the podman machine's disk is full",
                "fix: podman system prune --all   (removes unused images). A WSL machine's disk grows inside the Windows drive, so also check the free space on C:. On a Hyper-V machine only: podman machine set --disk-size 120"];
        if (Regex.IsMatch(tail, @"short.name mode|short-name resolution|unqualified.search registries"))
            return ["cause: podman could not choose a registry for a short image name", "fix: update the factory clone (git pull); the Dockerfile names docker.io explicitly"];
        if (Regex.IsMatch(tail, @"unauthorized: |requested access to the resource is denied|pull access denied|toomanyrequests|too many requests|rate limit"))
            return ["cause: the registry refused the download (login or rate limit)", "fix: podman login docker.io, or wait and retry"];
        if (Regex.IsMatch(tail, @"eacces|permission denied|operation not permitted|read-only file system"))
            return ["cause: the container user cannot write to the folder, or you cannot delete what it wrote", "fix: set another user: factory-s2 config set FACTORY_CONTAINER_USER keep-id   (or 0:0)"];
        if (Regex.IsMatch(tail, @"no such host|dial tcp|connection refused|i/o timeout|timed out|temporary failure in name resolution|network is unreachable|enotfound|econnreset|etimedout|econnrefused|proxyconnect"))
            return ["cause: no route to the internet from the container, often a proxy or VPN", "fix: check the proxy settings of the podman machine and retry; on a VPN, try with it off"];
        return [$"cause: not recognised{(step is null ? "" : " (" + step + ")")}", "fix: run the same step by hand with the engine to see its message, and send that along with this output"];
    }
}
