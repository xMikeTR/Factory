using System.Diagnostics;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Microsoft.Extensions.AI;

namespace Factory.S2.Setup;

/// What the setup, config and doctor commands look at, injected so tests never touch the real home, PATH, gcloud or a model.
public sealed record SetupContext(
    IReadOnlyDictionary<string, string> Env,
    string ConfigPath,
    string Home,
    Func<CancellationToken, Task<string?>> GcloudProject,
    Func<string, bool> OnPath,
    Func<IReadOnlyDictionary<string, string>, CancellationToken, Task<string>> TestConnection)
{
    /// The repo the commands step and doctor look at to judge FACTORY_COMMANDS; the current folder unless injected.
    public string RepoDir { get; init; } = Environment.CurrentDirectory;

    /// Injectable so the Windows paths are testable anywhere.
    public bool IsWindows { get; init; } = OperatingSystem.IsWindows();

    /// Asks the container engine something (injected; the real one runs the engine with the sandbox's own environment). Only called on Windows by the doctor.
    public Func<string, SandboxPreflight.EngineRun>? EngineFor { get; init; }
    public SandboxPreflight.EngineRun Engine(string engine) => (EngineFor ?? SandboxPreflight.RealEngine)(engine);

    /// What `setup --section sandbox` does outside this process. Null = the section only asks its questions (tests); FromProcess wires the real one.
    public SandboxSetupEnv? SandboxSetup { get; init; }

    /// Starts the browser in the runner image once, the way a task check does: null when it starts, else the problem. Null = not asked (tests); FromProcess wires the real one.
    public Func<string, string, CancellationToken, Task<SandboxProblem?>>? BrowserProbe { get; init; }

    /// Which python designc would run on, and whether it can import PyYAML (injected so Windows cases are testable anywhere).
    public Func<PythonCommand?> FindPython { get; init; } = PythonLookup.FindOnProcessPath;
    public Func<PythonCommand, CancellationToken, Task<bool>> PyYamlLoads { get; init; } = PyYamlLoadsForReal;

    private static async Task<bool> PyYamlLoadsForReal(PythonCommand py, CancellationToken ct) =>
        (await ProcessRunner.RunAsync(py.File, py.With(["-c", "import yaml"]), Environment.CurrentDirectory, TimeSpan.FromSeconds(20), ct: ct)).Succeeded;

    /// `az repos policy list --branch <branch> --detect true` for the current folder's repo, or null when origin is not Azure DevOps or az is missing.
    public Func<string, CancellationToken, Task<string?>> AzdoBranchPolicies { get; init; } = AzdoBranchPoliciesForReal;

    private static async Task<string?> AzdoBranchPoliciesForReal(string branch, CancellationToken ct)
    {
        var cwd = Environment.CurrentDirectory;
        var origin = await ProcessRunner.RunAsync("git", ["remote", "get-url", "origin"], cwd, TimeSpan.FromSeconds(10), ct: ct);
        if (!origin.Succeeded || !(origin.Output.Contains("dev.azure.com") || origin.Output.Contains(".visualstudio.com"))) return null;
        if (!AzCliLauncher.IsAvailable()) return null;
        var r = await ProcessRunner.RunAsync("az", ["repos", "policy", "list", "--branch", branch, "--detect", "true", "-o", "json"], cwd, TimeSpan.FromSeconds(60), ct: ct);
        return r.Succeeded ? r.Output : null;
    }

    public static SetupContext FromProcess()
    {
        var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new(env, ConfigPathFrom(env, home), home, GcloudProjectFromCliAsync, ExecutableOnPath, TestConnectionForReal) { SandboxSetup = new(), BrowserProbe = (engine, image, ct) => SandboxProbe.BrowserProblemAsync(engine, image, Environment.GetEnvironmentVariable("FACTORY_CONTAINER_USER") is { Length: > 0 } u ? u : null, ct) };
    }

    /// FACTORY_CONFIG, else $XDG_CONFIG_HOME/factory/factory.json (when absolute), else ~/.config/factory/factory.json.
    public static string ConfigPathFrom(IReadOnlyDictionary<string, string> env, string home) =>
        env.TryGetValue("FACTORY_CONFIG", out var p) && p.Length > 0 ? Path.GetFullPath(p)
        : Path.Combine(env.TryGetValue("XDG_CONFIG_HOME", out var x) && Path.IsPathRooted(x) ? x : Path.Combine(home, ".config"), "factory", "factory.json");

    /// Application Default Credentials: GOOGLE_APPLICATION_CREDENTIALS pointing at a file, or gcloud's default ADC file.
    public bool AdcFound() =>
        (Env.TryGetValue("GOOGLE_APPLICATION_CREDENTIALS", out var f) && f.Length > 0 && File.Exists(f))
        || File.Exists(DefaultAdcPath());

    /// gcloud's default ADC file: %APPDATA%\gcloud\... on Windows, ~/.config/gcloud/... elsewhere.
    public string DefaultAdcPath() => IsWindows
        ? Path.Combine(Env.TryGetValue("APPDATA", out var a) && a.Length > 0 ? a : Path.Combine(Home, "AppData", "Roaming"), "gcloud", "application_default_credentials.json")
        : Path.Combine(Home, ".config", "gcloud", "application_default_credentials.json");

    public Dictionary<string, string> Effective(FactoryConfigFile file) => file.Overlay(Env);

    private static bool ExecutableOnPath(string name) => ExecutableLookup.FindOnProcessPath(name) is not null;

    /// `gcloud config get-value project`, only when gcloud is on the PATH, with a 5-second limit. Reads local config; no login, no network.
    private static async Task<string?> GcloudProjectFromCliAsync(CancellationToken ct)
    {
        if (ExecutableLookup.FindOnProcessPath("gcloud") is not { } gcloud) return null;
        try
        {
            var (file, args) = ExecutableLookup.Launch(gcloud, ["config", "get-value", "project"], OperatingSystem.IsWindows());
            var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            p.StandardInput.Close();
            var output = p.StandardOutput.ReadToEndAsync(ct);
            _ = p.StandardError.ReadToEndAsync(ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            try { await p.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch (InvalidOperationException) { }
                if (ct.IsCancellationRequested) throw; // the caller stopped waiting; only the lookup's own 5s limit means "no project"
                return null;
            }
            var value = (await output).Trim();
            return value.Length == 0 || value.Contains("(unset)") ? null : value;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }

    /// One small paid call on the small tier of the implementer; only ever called after an explicit yes.
    private static async Task<string> TestConnectionForReal(IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var gateways = ModelGateways.FromEnvironment(env, mergesAreDryRun: true);
        using var client = gateways.Implementer.ChatClientFor(ModelTier.Small);
        var reply = await client.GetResponseAsync("Reply with the single word ok.", new() { MaxOutputTokens = 8 }, ct);
        return reply.Text.Trim();
    }
}
