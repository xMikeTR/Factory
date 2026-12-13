#pragma warning disable CA1416
using System.Text;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.Integration.Tests.Support;
using Xunit;

namespace Factory.Integration.Tests.Sandbox;

/// A private npm feed end to end, in the real runner image, against a tiny local https registry that demands a token (made up, like every name here).
/// Opt-in: FACTORY_TEST_DOCKER=1 (and FACTORY_CONTAINER_ENGINE=docker where podman is not installed).
[Trait("needs", "docker")]
public sealed class PrivateNpmFeedDockerTests : IAsyncLifetime
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("FACTORY_TEST_DOCKER") == "1";
    private const string Image = "factory-s2-runner:latest";
    private const string Token = "tok-invented-7c1d9e5a3b";
    private readonly string _root = Directory.CreateTempSubdirectory("s2-feeddocker-").FullName;
    private readonly string _registry = "s2-feedreg-" + Guid.NewGuid().ToString("N")[..10];
    private string _ip = "";
    private string Own => Path.Combine(_root, "own");
    private string Wt => Path.Combine(_root, "wt");

    private const string ServerJs = """
const https = require('https'), fs = require('fs'), cp = require('child_process'), crypto = require('crypto');
const TOKEN = process.env.REG_TOKEN;
cp.execSync('openssl req -x509 -newkey rsa:2048 -nodes -keyout /tmp/k.pem -out /tmp/c.pem -days 1 -subj /CN=localhost 2>/dev/null');
fs.mkdirSync('/tmp/pkg/package', { recursive: true });
fs.writeFileSync('/tmp/pkg/package/package.json', JSON.stringify({ name: '@acme-test/widgets', version: '1.0.0' }));
cp.execSync('tar -C /tmp/pkg -czf /tmp/w.tgz package');
const tgz = fs.readFileSync('/tmp/w.tgz');
const integrity = 'sha512-' + crypto.createHash('sha512').update(tgz).digest('base64');
const shasum = crypto.createHash('sha1').update(tgz).digest('hex');
https.createServer({ key: fs.readFileSync('/tmp/k.pem'), cert: fs.readFileSync('/tmp/c.pem') }, (req, res) => {
  fs.appendFileSync('/tmp/seen.log', req.method + ' ' + req.url + ' auth=' + (req.headers.authorization ? 'yes' : 'no') + ' hdr=' + req.headers.authorization + '\n');
  if (req.headers.authorization !== 'Bearer ' + TOKEN) { res.writeHead(401, { 'content-type': 'application/json' }); return res.end('{"error":"login needed"}'); }
  const base = 'https://' + req.headers.host;
  if (req.url.endsWith('.tgz')) { res.writeHead(200, { 'content-type': 'application/octet-stream' }); return res.end(tgz); }
  if (/^\/(@acme-test(%2f|\/)widgets)$/i.test(req.url)) {
    res.writeHead(200, { 'content-type': 'application/json' });
    return res.end(JSON.stringify({ name: '@acme-test/widgets', 'dist-tags': { latest: '1.0.0' },
      versions: { '1.0.0': { name: '@acme-test/widgets', version: '1.0.0', dist: { tarball: base + '/@acme-test/widgets/-/widgets-1.0.0.tgz', integrity, shasum } } } }));
  }
  res.writeHead(404); res.end('{}');
}).listen(8443, () => console.log('ready'));
""";

    private static Task<ProcessResult> Engine(params string[] args) => ProcessRunner.RunAsync(ContainerEngine.Name, args, Path.GetTempPath(), TimeSpan.FromMinutes(3));
    private static async Task<string> Id(string flag) => (await ProcessRunner.RunAsync("id", [flag], Path.GetTempPath(), TimeSpan.FromSeconds(10))).Output.Trim();
    private async Task Git(params string[] args) { var r = await ProcessRunner.RunAsync("git", args, Wt, TimeSpan.FromSeconds(30)); Assert.True(r.ExitCode == 0, r.Output); }

    public async Task InitializeAsync()
    {
        if (!Enabled) return;
        Directory.CreateDirectory(Own);
        Directory.CreateDirectory(Wt);
        File.WriteAllText(Path.Combine(_root, "server.js"), ServerJs);
        var up = await Engine("run", "-d", "--name", _registry, "-e", "REG_TOKEN=" + Token, "-v", $"{Path.Combine(_root, "server.js")}:/srv/server.js:ro", Image, "node", "/srv/server.js");
        Assert.True(up.ExitCode == 0, up.Output);
        for (var i = 0; i < 60 && !(await Engine("logs", _registry)).Output.Contains("ready"); i++) await Task.Delay(500);
        _ip = (await Engine("inspect", "-f", "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}", _registry)).Output.Trim();
        Assert.NotEmpty(_ip);
    }

    public async Task DisposeAsync()
    {
        if (Enabled) await Engine("rm", "-f", _registry);
        Directory.Delete(_root, true);
    }

    private string NpmrcWith(string token) => $"strict-ssl=false\n@acme-test:registry=https://{_ip}:8443/\n//{_ip}:8443/:_authToken={token}\n".Replace("\\n", "\n");

    private string WriteNpmrc(string token)
    {
        var p = Path.Combine(Own, "npmrc");
        File.WriteAllText(p, NpmrcWith(token));
        File.SetUnixFileMode(p, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return p;
    }

    /// The repo as a person would have it: package.json and a lockfile that resolves from the feed, committed.
    private async Task CommitWebAppAsync(string npmrc)
    {
        Directory.CreateDirectory(Path.Combine(Wt, "web"));
        File.WriteAllText(Path.Combine(Wt, "web", "package.json"), """{ "name": "web", "version": "1.0.0", "dependencies": { "@acme-test/widgets": "^1.0.0" } }""");
        await Git("init", "-q");
        var user = $"{await Id("-u")}:{await Id("-g")}";
        var lockfile = await Engine("run", "--rm", "--user", user, "-e", "HOME=/tmp/home", "-v", $"{Wt}:{Wt}", "-v", $"{npmrc}:/run/u:ro", "-w", Path.Combine(Wt, "web"),
            Image, "npm", "i", "--package-lock-only", "--ignore-scripts", "--globalconfig", "/etc/factory/npmrc", "--userconfig", "/run/u");
        Assert.True(lockfile.ExitCode == 0, lockfile.Output);
        Assert.Contains($"https://{_ip}:8443/", File.ReadAllText(Path.Combine(Wt, "web", "package-lock.json")));
        await Git("add", "-A");
        await Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init");
    }

    private async Task<(ProcessResult? Restore, string Ledger, string Container, string Inspect)> RestoreAsync(NpmFeed? feed)
    {
        var ledger = new MemoryLedger();
        var options = new DockerSandboxOptions(NpmFeed: feed, NuGetCache: Path.Combine(_root, "nuget"));
        var factory = new DockerSandboxFactory(options, ledger, "run1");
        await using var sandbox = (DockerSandbox)await factory.ForTeamAsync("team-a", Wt, default);
        var inspect = (await Engine("inspect", sandbox.Container)).Output;
        var rows = string.Join('\n', ledger.Events.Select(e => $"{e.Kind} {e.Outcome} {e.Payload}"));
        return (sandbox.Restore, rows, sandbox.Container, inspect);
    }

    private void AssertTokenNowhere(params string[] places)
    {
        foreach (var p in places) Assert.DoesNotContain(Token, p);
        foreach (var f in Directory.EnumerateFiles(Wt, "*", SearchOption.AllDirectories)) Assert.DoesNotContain(Token, File.ReadAllText(f));
    }

    [Fact]
    public async Task Without_the_setting_the_restore_fails_and_with_it_the_package_installs_and_the_token_is_nowhere()
    {
        if (!Enabled) return;
        var npmrc = WriteNpmrc(Token);
        await CommitWebAppAsync(npmrc);

        var without = await RestoreAsync(null);
        Assert.NotNull(without.Restore);
        Assert.False(without.Restore!.Succeeded);
        Assert.False(File.Exists(Path.Combine(Wt, "web", "node_modules", "@acme-test", "widgets", "package.json")));

        var with = await RestoreAsync(NpmFeed.FromSetting(npmrc, [("the repo", Wt + "-none")]));
        Assert.True(with.Restore!.Succeeded, with.Restore.Output);
        Assert.True(File.Exists(Path.Combine(Wt, "web", "node_modules", "@acme-test", "widgets", "package.json")));
        Assert.Contains("\"npm_login\":true", with.Ledger);
        Assert.Contains("auth=yes", (await Engine("exec", _registry, "cat", "/tmp/seen.log")).Output); // the login was really used
        AssertTokenNowhere(with.Restore.Output, with.Ledger, with.Inspect, without.Restore.Output, without.Ledger, without.Inspect);
        Assert.DoesNotContain(NpmFeed.MountPath, with.Inspect); // not in the team container, which never sees the file
        Assert.DoesNotContain(npmrc, with.Inspect);
        Assert.Contains("\"NetworkMode\": \"none\"", with.Inspect);
    }

    [Fact]
    public async Task A_wrong_token_fails_with_one_hint_line_and_never_prints_the_token()
    {
        if (!Enabled) return;
        await CommitWebAppAsync(WriteNpmrc(Token));
        const string wrong = "tok-invented-WRONG-0000";
        var feed = NpmFeed.FromSetting(WriteNpmrc(wrong), [("the repo", Wt + "-none")]);

        var r = await RestoreAsync(feed);

        Assert.False(r.Restore!.Succeeded);
        Assert.Single(r.Restore.Output.Split('\n'), l => l.StartsWith("hint: the private npm feed refused the login in FACTORY_NPMRC"));
        Assert.DoesNotContain(wrong, r.Restore.Output + r.Ledger + r.Inspect);
    }

    /// HEAD's .npmrc usually carries `//host/:_authToken=${NPM_TOKEN}`; the project file outranks the login's, so without the sanitised copy npm would send that literal text.
    [Fact]
    public async Task A_repo_npmrc_with_a_token_variable_does_not_hide_the_persons_login_and_is_left_untouched()
    {
        if (!Enabled) return;
        var npmrc = WriteNpmrc(Token);
        await CommitWebAppAsync(npmrc);
        var repoNpmrc = $"strict-ssl=false\n@acme-test:registry=https://{_ip}:8443/\n//{_ip}:8443/:_authToken=" + "${NPM_TOKEN}" + "\n";
        File.WriteAllText(Path.Combine(Wt, "web", ".npmrc"), repoNpmrc);
        await Git("add", "-A");
        await Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "repo npmrc");

        var r = await RestoreAsync(NpmFeed.FromSetting(npmrc, [("the repo", Wt + "-none")]));

        Assert.True(r.Restore!.Succeeded, r.Restore.Output);
        Assert.True(File.Exists(Path.Combine(Wt, "web", "node_modules", "@acme-test", "widgets", "package.json")));
        var seen = (await Engine("exec", _registry, "cat", "/tmp/seen.log")).Output;
        Assert.Contains("hdr=Bearer " + Token, seen);
        Assert.DoesNotContain("NPM_TOKEN", seen);
        Assert.Equal(repoNpmrc, File.ReadAllText(Path.Combine(Wt, "web", ".npmrc")));
        Assert.Equal("", (await ProcessRunner.RunAsync("git", ["status", "--porcelain", "--", "web/.npmrc", "web/package.json", "web/package-lock.json"], Wt, TimeSpan.FromSeconds(30))).Output.Trim());
        Assert.Empty(Directory.EnumerateDirectories(Path.GetTempPath(), "factory-npmrc-*"));
        AssertTokenNowhere(r.Restore.Output, r.Ledger, r.Inspect);
    }
}
