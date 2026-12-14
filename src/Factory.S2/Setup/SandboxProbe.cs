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

    public static async Task<IReadOnlyList<ProbeStep>> RunAsync(string engine, string image, string? user, CancellationToken ct)
    {
        // DockerSandbox reads the engine from the environment: the one setup is working with, for the length of the probe.
        var before = Environment.GetEnvironmentVariable("FACTORY_CONTAINER_ENGINE");
        Environment.SetEnvironmentVariable("FACTORY_CONTAINER_ENGINE", engine);
        try { return await ProbeAsync(image, user, ct); }
        finally { Environment.SetEnvironmentVariable("FACTORY_CONTAINER_ENGINE", before); }
    }

    private static async Task<IReadOnlyList<ProbeStep>> ProbeAsync(string image, string? user, CancellationToken ct)
    {
        var steps = new List<ProbeStep>();
        var dir = Directory.CreateTempSubdirectory("factory-probe-").FullName;
        var opts = new DockerSandboxOptions(Image: image, ContainerUser: user);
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
            await File.WriteAllTextAsync(Path.Combine(dir, "package.json"), Package, ct);
            if (!await Step("npm reaches its registry from the bridge network", async () =>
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

            if (!await Step("start the sandbox without network and restore npm packages", async () =>
            {
                sandbox = await DockerSandbox.StartAsync("probe", dir, opts, ct);
                var restored = sandbox.Restore;
                return (restored is { Succeeded: true } && Directory.Exists(Path.Combine(dir, "node_modules", "is-number")), restored?.Output ?? "the restore did not run");
            })) return steps;

            if (!await Step("write and chmod inside the sandbox", () => InBox("echo hello > w.txt && chmod 640 w.txt && chmod 644 w.txt && mkdir -p d/e && echo x > d/e/f"))) return steps;
            if (!await Step("read the file back on the host", async () =>
                (File.Exists(Path.Combine(dir, "w.txt")) && (await File.ReadAllTextAsync(Path.Combine(dir, "w.txt"), ct)).Trim() == "hello", ""))) return steps;
            if (!await Step("symlink", () => InBox("ln -s w.txt link && test \"$(readlink link)\" = w.txt"))) return steps;
            if (!await Step("run offline (node, the restored package, PyYAML)", () =>
                InBox("node -e \"if (require('is-number')(5) !== true) process.exit(1)\" && python3 -c 'import yaml'"))) return steps;

            await sandbox!.DisposeAsync();
            sandbox = null;
            await Step("delete everything from the host", () =>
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
