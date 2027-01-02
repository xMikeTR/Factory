using System.Diagnostics;
using Factory.Core;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Support;

/// What the "real compile" tests need from the machine: a working `dotnet` with the test packages already restored (no network), and the
/// pinned NSwag. A test that needs them is skipped with the reason when they are missing, so it shows as skipped, never as passed.
public static class RealToolchain
{
    /// Restore packages the generated test project uses; the versions are Directory.Packages.props's, read once.
    public static readonly (string Id, string Version)[] TestPackages = [("Microsoft.NET.Test.Sdk", "17.11.1"), ("xunit", "2.9.2"), ("xunit.runner.visualstudio", "2.8.2")];

    private static readonly Lazy<string?> DotnetReason = new(CheckDotnet);
    private static readonly Lazy<(string? Path, string? Reason)> Nswag = new(FindNswag);

    public static string? DotnetSkip => DotnetReason.Value;
    public static string? NswagSkip => DotnetReason.Value ?? Nswag.Value.Reason;
    public static string NswagPath => Nswag.Value.Path ?? throw new InvalidOperationException(Nswag.Value.Reason);

    public static string PackagesFolder =>
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } p ? p : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    private static string? CheckDotnet()
    {
        var (code, output) = Run("dotnet", ["--version"], Directory.GetCurrentDirectory(), TimeSpan.FromSeconds(60));
        if (code != 0) return "could not run: `dotnet` is not available (" + output.Trim() + ")";
        var missing = TestPackages.Where(p => !Directory.Exists(Path.Combine(PackagesFolder, p.Id.ToLowerInvariant(), p.Version))).Select(p => $"{p.Id} {p.Version}").ToList();
        return missing.Count == 0 ? null : $"could not run: packages not restored offline in {PackagesFolder}: {string.Join(", ", missing)}";
    }

    /// FACTORY_NSWAG (a path to `nswag`), then `nswag` on PATH, then the official npm package `nswag` at the pinned version, installed once
    /// into a cache folder (needs npm and the network). Anything that does not report the pinned version is not used.
    private static (string? Path, string? Reason) FindNswag()
    {
        var tried = new List<string>();
        foreach (var candidate in new[] { Environment.GetEnvironmentVariable("FACTORY_NSWAG"), "nswag" }.Where(c => !string.IsNullOrEmpty(c)))
            if (Reports(candidate!, tried)) return (candidate, null);
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", $"factory-nswag-{Codegen.nswagVersion}"); // user-owned, not shared temp
        var shim = OperatingSystem.IsWindows() ? ".cmd" : "";
        var cached = Path.Combine(cache, "node_modules", ".bin", "nswag" + shim);
        if (!File.Exists(cached))
        {
            Directory.CreateDirectory(cache);
            var (code, output) = Run("npm" + shim, ["install", $"nswag@{Codegen.nswagVersion}", "--no-audit", "--no-fund", "--prefix", cache], cache, TimeSpan.FromMinutes(3));
            if (code != 0) tried.Add("npm install nswag@" + Codegen.nswagVersion + " failed: " + Tail(output));
        }
        if (File.Exists(cached) && Reports(cached, tried)) return (cached, null);
        return (null, $"could not run: NSwag {Codegen.nswagVersion} is not available ({string.Join("; ", tried)}). Set FACTORY_NSWAG to an nswag {Codegen.nswagVersion}, or allow `npm install nswag@{Codegen.nswagVersion}`.");
    }

    private static bool Reports(string nswag, List<string> tried)
    {
        var (code, output) = Run(nswag, ["version"], Directory.GetCurrentDirectory(), TimeSpan.FromSeconds(60));
        if (code == 0 && output.Contains(Codegen.nswagVersion, StringComparison.Ordinal)) return true;
        tried.Add($"`{nswag} version` " + (code == 0 ? "did not report " + Codegen.nswagVersion : "exit " + code + " " + Tail(output)));
        return false;
    }

    private static string Tail(string s) => s.Trim().Length > 200 ? s.Trim()[^200..] : s.Trim();

    public static (int ExitCode, string Output) Run(string file, IEnumerable<string> args, string cwd, TimeSpan limit, IDictionary<string, string>? env = null)
    {
        var info = new ProcessStartInfo(file) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        info.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en"; // the tests read dotnet's English summary lines
        info.Environment["VSLANG"] = "1033";
        if (env is not null) foreach (var (k, v) in env) info.Environment[k] = v;
        try
        {
            using var p = Process.Start(info)!;
            var text = new System.Text.StringBuilder();
            void Add(object _, DataReceivedEventArgs e) { lock (text) text.AppendLine(e.Data); }
            p.OutputDataReceived += Add;
            p.ErrorDataReceived += Add;
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(limit)) { p.Kill(true); return (-1, "timed out"); }
            p.WaitForExit();
            lock (text) return (p.ExitCode, text.ToString());
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return (-1, e.Message); }
    }

    /// Runs the real `nswag` with the Factory's own command lines (`Codegen.commands`), nothing else.
    public sealed class RealNswagGenerator : ICodeGenerator
    {
        public async Task<CodegenRun> GenerateAsync(IReadOnlyList<Codegen.Target> targets, string workDir, CancellationToken ct)
        {
            var commands = targets.SelectMany(t => Codegen.commands(t)).ToList();
            foreach (var t in targets)
                foreach (var f in Codegen.toolFiles(t)) Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(workDir, Codegen.outPath(t.Repo, f)))!);
            foreach (var command in commands)
            {
                var args = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal("nswag", args[0]);
                var (code, output) = await Task.Run(() => Run(NswagPath, args.Skip(1), workDir, TimeSpan.FromMinutes(2)), ct);
                if (code != 0) return new CodegenRun("failed", $"{command}\nexit {code}\n{Tail(output)}", commands);
            }
            return new CodegenRun("generated", "", commands);
        }
    }

    /// `[Fact]` that is skipped, with the reason, when `dotnet` or its offline packages are missing.
    public sealed class DotnetFactAttribute : FactAttribute { public DotnetFactAttribute() { if (DotnetSkip is { } r) Skip = r; } }

    /// `[Fact]` that is skipped, with the reason, when the pinned NSwag cannot be found or installed.
    public sealed class NswagFactAttribute : FactAttribute { public NswagFactAttribute() { if (NswagSkip is { } r) Skip = r; } }
}
