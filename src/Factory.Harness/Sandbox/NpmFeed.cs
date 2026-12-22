using System.Text.RegularExpressions;
using Factory.Core;

namespace Factory.Harness.Sandbox;

/// FACTORY_NPMRC: the person's own npmrc, for a private npm feed. Only the path is configuration; the file is read here to be checked and to
/// know what must never be printed, and is mounted read-only into one short-lived container that runs only `npm i --ignore-scripts`
/// (DockerSandbox.RestoreWindowArgs). `KeepOut` are the places agent code can read (repo, worktree, registry): the file may not be in them.
public sealed record NpmFeed(string Path, IReadOnlyList<(string Label, string Dir)> KeepOut)
{
    /// Where the file appears in the npm container.
    public const string MountPath = "/run/factory/npmrc";

    /// The setting's value as a feed, null when unset or empty (today's behaviour). Throws ArgumentException (a plain message, exit 2) when refused.
    public static NpmFeed? FromSetting(string? value, IEnumerable<(string Label, string? Dir)> keepOut)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var feed = new NpmFeed(Expand(value.Trim()), [.. keepOut.Where(k => !string.IsNullOrEmpty(k.Dir)).Select(k => (k.Label, k.Dir!))]);
        if (feed.Problems() is { Count: > 0 } problems) throw new ArgumentException(string.Join("\n", problems));
        return feed;
    }

    /// `~/` is the home folder; anything else is made absolute.
    public static string Expand(string path) =>
        path == "~" || path.StartsWith("~/") ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.TrimStart('~').TrimStart('/'))
        : System.IO.Path.GetFullPath(path);

    /// Why this file may not be used; empty when it may. `more` are places to keep it out of beyond the ones given at construction (the worktree).
    public IReadOnlyList<string> Problems(params (string Label, string Dir)[] more)
    {
        var path = System.IO.Path.GetFullPath(Path);
        var problems = new List<string>();
        if (!File.Exists(path))
        {
            problems.Add($"FACTORY_NPMRC: {path} {(Directory.Exists(path) ? "is a folder" : "does not exist")}; set it to the path of your own npmrc file (factory-s2 config set FACTORY_NPMRC <path>)");
            return problems;
        }
        if (!OperatingSystem.IsWindows() && path.Contains(':'))
            problems.Add($"FACTORY_NPMRC: {path} has a ':' in its path, which the container mount cannot carry; move or link the file to a path without one");
        var real = RealPath(path);
        foreach (var (label, dir) in KeepOut.Concat(more))
        {
            var root = RealPath(System.IO.Path.GetFullPath(dir));
            if (IsInside(real, root))
                problems.Add($"FACTORY_NPMRC: {path} is inside {label} ({dir}{(real == path ? "" : $"; it resolves to {real}")}); keep the file outside anything an agent's code can read");
        }
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { problems.Add($"FACTORY_NPMRC: {path} cannot be read ({e.Message})"); return problems; }
        foreach (var name in NpmRc.variables(text))
            problems.Add($"FACTORY_NPMRC: {path} uses ${{{name}}}, which will not exist in the container; write the value into the file (a read-only token, chmod 600)");
        foreach (var (scope, url) in NpmRc.registries(text))
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
                problems.Add($"FACTORY_NPMRC: the {(scope.Length == 0 ? "registry" : scope + " registry")} {Redact(url, Secrets(text))} is not https; the login is only sent over https");
        return problems;
    }

    /// The file's text; the caller checks Problems first.
    public string Text() => File.ReadAllText(System.IO.Path.GetFullPath(Path));

    public static IReadOnlyList<string> Secrets(string npmrcText) => [.. NpmRc.secrets(npmrcText)];

    /// The registries the file names, scope ("" = default) first.
    public static IReadOnlyList<(string Scope, string Url)> Registries(string npmrcText) => [.. NpmRc.registries(npmrcText).Select(r => (r.Item1, r.Item2))];

    /// `text` with every secret (and its URL-encoded form) replaced by ***, longest first so a secret that contains another is covered whole.
    public static string Redact(string text, IEnumerable<string> secrets)
    {
        foreach (var s in secrets.SelectMany(s => new[] { s, Uri.EscapeDataString(s) }).Where(s => s.Length > 0).Distinct().OrderByDescending(s => s.Length))
            text = text.Replace(s, "***", StringComparison.Ordinal);
        return text;
    }

    private static readonly HashSet<string> LoginKeys = ["_authtoken", "_auth", "_password", "password", "username", "email", "always-auth", "certfile", "keyfile"];

    /// The npmrc text without any login line, host-keyed (`//host/:_authToken`) or not. Registry lines and everything else stay as they were.
    public static string StripLogin(string text) => string.Join("\n", text.Split('\n').Where(l => !IsLoginLine(l)));

    private static bool IsLoginLine(string line)
    {
        var t = line.Trim();
        if (t.Length == 0 || t[0] is ';' or '#') return false;
        var key = (t.IndexOf('=') is var i and >= 0 ? t[..i] : t).Trim();
        return LoginKeys.Contains((key[(key.LastIndexOf(':') + 1)..]).ToLowerInvariant());
    }

    /// Why a repo's own .npmrc cannot be used with a login: a registry line that needs an environment variable or is not https. Names the file.
    public static IReadOnlyList<string> RegistryProblems(string file, string text)
    {
        var problems = new List<string>();
        foreach (var (scope, url) in NpmRc.registries(text))
        {
            var what = scope.Length == 0 ? "registry" : scope + " registry";
            if (NpmRc.variables("registry=" + url) is { IsEmpty: false } vars)
                problems.Add($"{file}: the {what} line uses ${{{vars.Head}}}, which will not exist in the container; write the registry URL into the file");
            else if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
                problems.Add($"{file}: the {what} {Redact(url, Secrets(text))} is not https; the login is only sent over https");
        }
        return problems;
    }

    /// Secrets in a repo's .npmrc that are real values (a `${NAME}` reference is not one).
    public static IReadOnlyList<string> LiteralSecrets(string text) => [.. Secrets(text).Where(s => !s.Contains("${"))];

    /// Said by doctor and at the start of `run`: the local sandbox has no filesystem isolation.
    public const string LocalWarning = "FACTORY_NPMRC is set and FACTORY_SANDBOX includes local: code the agents write runs on this machine under the local sandbox and can read that file; use FACTORY_SANDBOX=docker only (local never uses the login itself)";

    public static string? LocalProblem(bool feedSet, IReadOnlyList<string> sandboxes) =>
        feedSet && sandboxes.Contains("local") ? LocalWarning : null;

    /// One line for a restore that failed with 401, 403 or E404 on a scoped package; null for anything else.
    public static string? LoginHint(string output, bool feedSet)
    {
        if (!Regex.IsMatch(output, @"\b(E401|E403|E404|401 Unauthorized|403 Forbidden|404 Not Found)\b") || !Regex.IsMatch(output, @"@[a-z0-9][a-z0-9._~-]*(/|%2[fF])[a-z0-9]")) return null;
        return feedSet
            ? "hint: the private npm feed refused the login in FACTORY_NPMRC (a wrong or expired token, or one without read access to the package)"
            : "hint: the private npm feed needs a login; set FACTORY_NPMRC to the path of your npmrc (factory-s2 config set FACTORY_NPMRC <path>; see docs/sandbox.md, Private npm feed)";
    }

    private static bool IsInside(string path, string root)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var r = root.TrimEnd('/', '\\');
        return path.Equals(r, cmp) || path.StartsWith(r + System.IO.Path.DirectorySeparatorChar, cmp) || path.StartsWith(r + System.IO.Path.AltDirectorySeparatorChar, cmp);
    }

    /// The path with every symlink on it (the file and each folder above it) resolved.
    public static string RealPath(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var parts = full[System.IO.Path.GetPathRoot(full)!.Length..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var current = System.IO.Path.GetPathRoot(full)!;
        var pending = new Stack<string>(parts.Reverse());
        for (var hops = 0; pending.Count > 0;)
        {
            var next = System.IO.Path.Combine(current, pending.Pop());
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (info.LinkTarget is { } target && ++hops < 40)
            {
                var resolved = System.IO.Path.GetFullPath(System.IO.Path.Combine(current, target));
                var rest = pending.ToArray();
                pending.Clear();
                current = System.IO.Path.GetPathRoot(resolved)!;
                foreach (var p in rest.Reverse()) pending.Push(p);
                foreach (var p in resolved[current.Length..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Reverse()) pending.Push(p);
            }
            else current = next;
        }
        return current;
    }
}
