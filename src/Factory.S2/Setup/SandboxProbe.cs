using System.Diagnostics;
using Factory.Harness;
using Factory.Harness.Sandbox;

namespace Factory.S2.Setup;

public sealed record ProbeStep(string Name, bool Ok, TimeSpan Took, string Output);

/// What `setup --section sandbox` runs on a scratch folder, through the real DockerSandbox code path (same args, same user, same mounts as a run),
/// stopping at the first step that fails. Output is returned for diagnosis and never shown raw.
public static class SandboxProbe
{
    private const string Package = """{"name":"factory-probe","version":"1.0.0","private":true,"dependencies":{"is-number":"7.0.0"}}""";

    /// The mount, user and delete steps. These alone decide which container user works; they do not touch npm, so a company that blocks the public registry still gets a user.
    public static Task<IReadOnlyList<ProbeStep>> RunAsync(string engine, string image, string? user, CancellationToken ct) =>
        WithEngine(engine, () => ProbeAsync(image, user, npm: false, ct));

    /// npm on its own, with the user already chosen: the bridge reaches the public registry, the restore runs, what it wrote can be deleted from the host.
    public static Task<IReadOnlyList<ProbeStep>> RunNpmAsync(string engine, string image, string? user, CancellationToken ct) =>
        WithEngine(engine, () => ProbeAsync(image, user, npm: true, ct));

    /// What a task check does first when it needs a browser: start Chromium in the runner image, with the environment the image gives a command
    /// and nothing added (no CHROME_PATH of ours). Null when it starts; else the plain reason and the fix. Takes seconds, so a run that binds UI pages
    /// asks it once before any model call instead of finding out inside a task.
    public static async Task<SandboxProblem?> BrowserProblemAsync(string engine, string image, string? user, CancellationToken ct)
    {
        const string launch = "test -n \"$CHROME_PATH\" && \"$CHROME_PATH\" --headless --no-sandbox --disable-gpu --dump-dom about:blank";
        return await WithEngine(engine, async () =>
        {
            var dir = Directory.CreateTempSubdirectory("factory-browser-probe-").FullName;
            DockerSandbox? sandbox = null;
            try
            {
                sandbox = await DockerSandbox.StartAsync("browser-probe", dir, new DockerSandboxOptions(Image: image, ContainerUser: user), ct);
                var r = await sandbox.RunAsync(launch, dir, TimeSpan.FromSeconds(60), new Dictionary<string, string>(), ct);
                return r.Succeeded ? null : BrowserFailure(image, r.Output);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return BrowserFailure(image, e.Message);
            }
            finally
            {
                if (sandbox is not null) await sandbox.DisposeAsync();
                try { Directory.Delete(dir, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        });
    }

    public static SandboxProblem BrowserFailure(string image, string output) =>
        new("the sandbox could not run: the browser does not start in the runner image " + image + ", so page checks and browser tests cannot run" + (string.IsNullOrWhiteSpace(output) ? " (no CHROME_PATH in its environment: the image is older than the browser setting)" : ""),
            ["rebuild the image: factory-s2 setup --section sandbox   (or: sh docker/runner/build.sh, with FACTORY_CONTAINER_ENGINE=" + ContainerEngine.Name + ")"]);

    private static async Task<T> WithEngine<T>(string engine, Func<Task<T>> body)
    {
        // DockerSandbox reads the engine from the environment: the one setup is working with, for the length of the probe.
        var before = Environment.GetEnvironmentVariable("FACTORY_CONTAINER_ENGINE");
        Environment.SetEnvironmentVariable("FACTORY_CONTAINER_ENGINE", engine);
        try { return await body(); }
        finally { Environment.SetEnvironmentVariable("FACTORY_CONTAINER_ENGINE", before); }
    }

    private static async Task<IReadOnlyList<ProbeStep>> ProbeAsync(string image, string? user, bool npm, CancellationToken ct)
    {
        var steps = new List<ProbeStep>();
        var dir = Directory.CreateTempSubdirectory("factory-probe-").FullName;
        var opts = new DockerSandboxOptions(Image: image, ContainerUser: user, RestoreOnStart: npm);
        DockerSandbox? sandbox = null;

        async Task<bool> Step(string name, Func<Task<(bool Ok, string Output)>> body)
        {
            var sw = Stopwatch.StartNew();
            (bool Ok, string Output) r;
            try { r = await body(); }
            catch (Exception e) when (e is not OperationCanceledException) { r = (false, e.Message); }
            steps.Add(new(name, r.Ok, sw.Elapsed, r.Output));
            return r.Ok;
        }
        async Task<(bool, string)> InBox(string command)
        {
            var r = await sandbox!.RunAsync(command, dir, TimeSpan.FromMinutes(2), new Dictionary<string, string>(), ct);
            return (r.Succeeded, r.Output);
        }

        try
        {
            if (npm)
            {
                await File.WriteAllTextAsync(Path.Combine(dir, "package.json"), Package, ct);
                if (!await Step("npm reaches the public registry from the bridge network", async () =>
                {
                    Directory.CreateDirectory(opts.NuGetCacheDir);
                    var name = $"s2-probe-{Guid.NewGuid():N}";
                    var resolved = user ?? (OperatingSystem.IsWindows() ? "0:0" : await ContainerUsers.ResolveAsync(null, false, async f => (await ProcessRunner.RunAsync("id", [f], dir, TimeSpan.FromSeconds(30), ct: ct)).Output.Trim()));
                    var args = DockerSandbox.RestoreWindowArgs(name, dir, resolved, opts, "npm install --package-lock-only --ignore-scripts --no-audit --no-fund", withLogin: false);
                    try
                    {
                        var r = await ProcessRunner.RunAsync(ContainerEngine.Name, args, dir, TimeSpan.FromMinutes(5), DockerSandbox.DockerCliEnv(), ct, inheritEnvironment: false);
                        return (r.Succeeded && File.Exists(Path.Combine(dir, "package-lock.json")), r.Output);
                    }
                    finally { await ProcessRunner.RunAsync(ContainerEngine.Name, ["rm", "-f", name], dir, TimeSpan.FromSeconds(60), DockerSandbox.DockerCliEnv(), CancellationToken.None, inheritEnvironment: false); }
                })) return steps;
            }

            if (!await Step(npm ? "restore npm packages in the sandbox" : "start the sandbox without network", async () =>
            {
                sandbox = await DockerSandbox.StartAsync("probe", dir, opts, ct);
                if (!npm) return (true, "");
                var restored = sandbox.Restore;
                return (restored is { Succeeded: true } && Directory.Exists(Path.Combine(dir, "node_modules", "is-number")), restored?.Output ?? "the restore did not run");
            })) return steps;

            if (npm)
            {
                if (!await Step("run offline with the restored package", () => InBox("node -e \"if (require('is-number')(5) !== true) process.exit(1)\""))) return steps;
            }
            else
            {
                if (!await Step("write and chmod inside the sandbox", () => InBox("echo hello > w.txt && chmod 640 w.txt && chmod 644 w.txt && mkdir -p d/e && echo x > d/e/f"))) return steps;
                if (!await Step("read the file back on the host", async () =>
                    (File.Exists(Path.Combine(dir, "w.txt")) && (await File.ReadAllTextAsync(Path.Combine(dir, "w.txt"), ct)).Trim() == "hello", ""))) return steps;
                if (!await Step("symlink", () => InBox("ln -s w.txt link && test \"$(readlink link)\" = w.txt"))) return steps;
                if (!await Step("run offline (node, PyYAML)", () => InBox("node -e \"process.exit(0)\" && python3 -c 'import yaml'"))) return steps;
            }

            await sandbox!.DisposeAsync();
            sandbox = null;
            await Step(npm ? "delete what npm wrote from the host" : "delete everything from the host", () =>
            {
                Directory.Delete(dir, recursive: true);
                return Task.FromResult((!Directory.Exists(dir), ""));
            });
            return steps;
        }
        finally
        {
            if (sandbox is not null) await sandbox.DisposeAsync();
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
