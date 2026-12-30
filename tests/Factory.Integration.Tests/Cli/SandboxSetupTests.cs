using System.Diagnostics;
using Factory.Harness;
using Factory.S2.Setup;
using Xunit;

namespace Factory.Integration.Tests.Cli;

/// The sandbox section with every outside call faked: the engine's answers, the clone, designc's folder and the probe. Nothing starts, builds or installs.
public class SandboxSetupTests : SetupTestBase
{
    private readonly List<string> _calls = [];
    private readonly HashSet<string> _present = ["podman", "wsl", "powershell"];
    private Func<string, ProcessResult> _engine = _ => Ok("");
    private Func<string, IReadOnlyList<ProbeStep>> _probe = _ => [new("write", true, TimeSpan.FromSeconds(1), "")];
    private Func<string, IReadOnlyList<ProbeStep>> _npm = _ => [new("restore npm packages in the sandbox", true, TimeSpan.FromSeconds(1), "")];
    private readonly List<string> _npmUsers = [];
    private string? _repo = "/repo";
    private bool _hasCerts;
    private readonly HashSet<string> _dirs = ["/dc/python"];

    /// The fake file system compares full paths with either separator, so a path built with Path.Combine matches on Windows and Linux alike.
    public static bool SamePath(string a, string b) => Path.GetFullPath(a.Replace('\\', '/')) == Path.GetFullPath(b.Replace('\\', '/'));

    private static ProcessResult Ok(string output) => new(0, output, TimeSpan.FromSeconds(1), false);
    private static ProcessResult Bad(string output, int code = 1) => new(code, output, TimeSpan.FromSeconds(1), false);

    private SetupContext Wired(bool windows = true)
    {
        var env = new SandboxSetupEnv
        {
            Find = n => _present.Contains(n) ? "/bin/" + n : null,
            Run = (file, args, _, _, line, _) =>
            {
                var key = file + " " + string.Join(" ", args);
                _calls.Add(key);
                line?.Invoke("STEP 1/2: FROM docker.io/library/node");
                return Task.FromResult(_engine(key));
            },
            RepoRoot = () => _repo,
            InputsHash = _ => "H1",
            DirExists = p => _dirs.Any(d => SamePath(d, p)),
            HasCerts = _ => _hasCerts,
            Probe = (_, _, user, _) => Task.FromResult(_probe(user ?? "default")),
            NpmProbe = (_, _, user, _) => { _npmUsers.Add(user ?? "default"); return Task.FromResult(_npm(user ?? "default")); },
        };
        var c = Ctx();
        return new SetupContext(c.Env, c.ConfigPath, c.Home, c.GcloudProject, c.OnPath, c.TestConnection) { IsWindows = windows, SandboxSetup = env };
    }

    private async Task<(int Exit, string Out)> SectionAsync(SetupContext ctx, string stdin = "", params string[] extra)
    {
        var o = new StringWriter();
        var err = new StringWriter();
        var exit = await SetupCommands.RunAsync("setup", ["--section", "sandbox", "--sandbox", "docker", "--designc-dir", "/dc", .. extra], ctx, new StringReader(stdin + "y\n"), o, err, CancellationToken.None);
        return (exit, o.ToString() + err);
    }

    private ProcessResult Healthy(string call) => call switch
    {
        var c when c.Contains("info") => Ok("8589934592"),
        var c when c.Contains("image inspect") && c.Contains("factory.inputs") => Ok("H1"),
        _ => Ok(""),
    };

    [Fact]
    public async Task An_unlabelled_image_is_rebuilt_when_a_proxy_CA_is_present_and_kept_otherwise()
    {
        _engine = c => c.Contains("factory.inputs") ? Ok("<no value>") : Healthy(c);
        _hasCerts = true;
        var (_, o) = await SectionAsync(Wired());
        Assert.Contains("no inputs label", o);
        Assert.Contains(_calls, c => c.StartsWith("podman build", StringComparison.Ordinal));

        _calls.Clear();
        _hasCerts = false;
        (_, o) = await SectionAsync(Wired());
        Assert.Contains("built outside this setup", o);
        Assert.DoesNotContain(_calls, c => c.StartsWith("podman build", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_healthy_machine_with_a_current_image_runs_the_probe_without_starting_or_building()
    {
        _engine = Healthy;
        var (exit, o) = await SectionAsync(Wired());
        Assert.True(exit == 0, o);
        Assert.Contains("ok    podman is running", o);
        Assert.Contains("is current", o);
        Assert.Contains("the sandbox works as user 0:0; FACTORY_CONTAINER_USER=0:0 will be saved when you confirm the write below", o);
        Assert.DoesNotContain(_calls, c => c.Contains("machine") || c.Contains("build"));
        Assert.Equal("0:0", Saved().Env["FACTORY_CONTAINER_USER"]);
        Assert.Equal("/dc", Saved().Env["FACTORY_DESIGNC_DIR"]);
    }

    [Fact]
    public async Task A_stopped_machine_is_started_only_after_a_yes_and_never_when_the_answer_is_no()
    {
        var started = false;
        ProcessResult Started() { started = true; return Ok(""); }
        _engine = c => c.Contains("machine list") ? Ok("podman-machine-default*\n") : c.Contains("machine start") ? Started()
            : c.Contains("info") ? (started ? Ok("8589934592") : Bad("cannot connect")) : Healthy(c);
        var (exit, o) = await SectionAsync(Wired(), "n\n");
        Assert.Equal(1, exit);
        Assert.Contains("the podman machine was not started", o);
        Assert.DoesNotContain(_calls, c => c.Contains("machine start"));

        _calls.Clear();
        (exit, o) = await SectionAsync(Wired(), "y\n\n");
        Assert.Equal(0, exit);
        Assert.Contains(_calls, c => c.Contains("machine start"));
    }

    [Theory]
    [InlineData("a/b", "a/b")]
    [InlineData("a\\b", "a/b")]
    [InlineData("C:\\dc\\python", "C:/dc/python")]
    [InlineData("C:\\dc", "C:/dc")]
    public void The_fake_file_system_ignores_which_separator_a_path_was_built_with(string a, string b) => Assert.True(SamePath(a, b));

    [Fact]
    public async Task A_designc_folder_given_with_a_drive_letter_and_backslashes_finds_its_python_folder()
    {
        _dirs.Clear();
        _dirs.Add("C:/dc/python");
        _engine = Healthy;
        var o = new StringWriter();
        var exit = await SetupCommands.RunAsync("setup", ["--section", "sandbox", "--sandbox", "docker", "--designc-dir", "C:\\dc"], Wired(), new StringReader("y\n"), o, new StringWriter(), CancellationToken.None);
        Assert.True(exit == 0, o.ToString());
        Assert.DoesNotContain("python folder was not found", o.ToString());
    }

    [Fact]
    public async Task A_machine_that_starts_prints_none_of_podmans_start_output_and_one_that_does_not_prints_its_tail()
    {
        var started = false;
        ProcessResult Started() { started = true; return Ok("Starting machine\nWSL noise line\nMachine started"); }
        _engine = c => c.Contains("machine list") ? Ok("m\n") : c.Contains("machine start") ? Started()
            : c.Contains("info") ? (started ? Ok("8589934592") : Bad("x")) : Healthy(c);
        var (exit, o) = await SectionAsync(Wired(), "", "--yes");
        Assert.Equal(0, exit);
        Assert.DoesNotContain("WSL noise line", o);

        _engine = c => c.Contains("machine list") ? Ok("m\n") : c.Contains("machine start") ? Bad("Starting machine\nWSL noise line\nError: boom") : c.Contains("info") ? Bad("x") : Healthy(c);
        (exit, o) = await SectionAsync(Wired(), "", "--yes");
        Assert.Equal(1, exit);
        Assert.Contains("WSL noise line", o);
        Assert.Contains("the podman machine did not start", o);
    }

    private const string RunningJson = "[{\"Name\":\"podman-machine-default\",\"Running\":true}]";
    private bool _restarted;

    /// A machine that is running while `podman info` fails until it has been stopped and started again.
    private void StaleMachine(bool restartWorks = true)
    {
        _restarted = false;
        _engine = c => c.Contains("machine list") ? (c.Contains("json") ? Ok(RunningJson) : Ok("podman-machine-default*\n"))
            : c.Contains("machine stop") ? Ok("")
            : c.Contains("machine start") ? (restartWorks ? Do(() => _restarted = true) : Bad("Error: boom"))
            : c.Contains("info") ? (_restarted ? Ok("8589934592") : Bad("cannot connect")) : Healthy(c);
    }

    private static ProcessResult Do(Action a) { a(); return Ok(""); }

    [Fact]
    public async Task A_running_machine_that_does_not_answer_is_stopped_then_started_after_a_yes()
    {
        StaleMachine();
        var (exit, o) = await SectionAsync(Wired(), "y\n\n");
        Assert.Equal(0, exit);
        var machine = _calls.Where(c => c.Contains("machine stop") || c.Contains("machine start")).ToList();
        Assert.Equal(["podman machine stop", "podman machine start"], machine);
        Assert.True(_calls.FindLastIndex(c => c.Contains("info")) > _calls.IndexOf("podman machine start"));
        Assert.Contains("Restart it now (podman machine stop, then start)? This stops every container running in it, Langfuse included.", o);
    }

    [Fact]
    public async Task Under_yes_a_stale_machine_is_restarted_by_the_default_and_the_output_says_so()
    {
        StaleMachine();
        var (exit, o) = await SectionAsync(Wired(), "", "--yes");
        Assert.Equal(0, exit);
        Assert.Contains("--yes: The podman machine is running but not answering (often after sleep or a VPN change). Restart it now", o);
        Assert.Contains("-> yes (the default)", o);
    }

    [Fact]
    public async Task A_stale_machine_is_left_alone_after_a_no_and_the_fix_is_printed()
    {
        StaleMachine();
        var (exit, o) = await SectionAsync(Wired(), "n\n");
        Assert.Equal(1, exit);
        Assert.DoesNotContain(_calls, c => c.Contains("machine stop"));
        Assert.Contains("podman reports the machine as running, but its socket does not answer", o);
        Assert.Contains("podman machine stop, then podman machine start, then this setup again", o);
        Assert.Contains("wsl --shutdown (stops every WSL distro), then podman machine start", o);
    }

    [Fact]
    public async Task A_restart_that_does_not_help_keeps_the_cause_and_the_fixes()
    {
        StaleMachine(restartWorks: false);
        var (exit, o) = await SectionAsync(Wired(), "y\n\n");
        Assert.Equal(1, exit);
        Assert.Contains("cause: podman reports the machine as running, but its socket does not answer", o);
        Assert.Contains("fix: if stop hangs: wsl --shutdown", o);
    }

    [Fact]
    public async Task A_start_that_says_already_running_is_treated_as_a_stale_machine()
    {
        // the json list is unreadable, so only the start's own message reveals the stale case
        var stops = 0;
        _engine = c => c.Contains("machine list") ? Ok("m\n") : c.Contains("machine stop") ? Do(() => stops++)
            : c.Contains("machine start") ? (stops == 0 ? Bad("Error: unable to start \"m\": already running") : Do(() => _restarted = true))
            : c.Contains("info") ? (_restarted ? Ok("8589934592") : Bad("x")) : Healthy(c);
        _restarted = false;
        var (exit, _) = await SectionAsync(Wired(), "y\n\ny\n");
        Assert.Equal(0, exit);
        Assert.Equal(1, stops);
    }

    [Fact]
    public async Task A_running_machine_that_is_not_the_default_connection_is_made_the_default_instead_of_restarted()
    {
        var switched = false;
        _engine = c => c.Contains("machine list") ? (c.Contains("json") ? Ok("[{\"Name\":\"b\",\"Running\":true},{\"Name\":\"a\",\"Running\":false}]") : Ok("a\nb*\n"))
            : c.Contains("connection list") ? Ok("[{\"Name\":\"a\",\"Default\":true},{\"Name\":\"b\",\"Default\":false}]")
            : c.Contains("connection default b") ? Do(() => switched = true)
            : c.Contains("info") ? (switched ? Ok("8589934592") : Bad("x")) : Healthy(c);
        var (exit, o) = await SectionAsync(Wired(), "y\n\n");
        Assert.Equal(0, exit);
        Assert.Contains("podman system connection default b", o);
        Assert.Contains(_calls, c => c == "podman system connection default b");
        Assert.DoesNotContain(_calls, c => c.Contains("machine stop"));
    }

    [Fact]
    public async Task A_failed_sandbox_section_does_not_say_the_file_already_says_this()
    {
        StaleMachine();
        var (exit, o) = await SectionAsync(Wired(), "n\n");
        Assert.Equal(1, exit);
        Assert.DoesNotContain("No changes: the file already says this.", o);
        Assert.Contains("Nothing saved: the sandbox section did not finish.", o);
    }

    [Fact]
    public async Task Under_yes_a_stopped_machine_is_started_by_the_default_and_the_output_says_so()
    {
        var started = false;
        ProcessResult Started() { started = true; return Ok(""); }
        _engine = c => c.Contains("machine list") ? Ok("m\n") : c.Contains("machine start") ? Started()
            : c.Contains("info") ? (started ? Ok("8589934592") : Bad("x")) : Healthy(c);
        var (exit, o) = await SectionAsync(Wired(), "", "--yes");
        Assert.Equal(0, exit);
        Assert.Contains("--yes: The podman machine is not running. Start it now (podman machine start)? -> yes (the default)", o);
    }

    [Fact]
    public async Task No_machine_is_created_under_yes_and_the_output_says_what_to_run()
    {
        _engine = c => c.Contains("info") ? Bad("x") : c.Contains("machine list") ? Ok("") : Ok("");
        var (exit, o) = await SectionAsync(Wired(), "", "--yes");
        Assert.Equal(1, exit);
        Assert.Contains("-> no (the default)", o);
        Assert.Contains("run: podman machine init   then: podman machine start", o);
        Assert.DoesNotContain("--memory", o);
        Assert.DoesNotContain(_calls, c => c.Contains("machine init"));
    }

    [Fact]
    public async Task No_machine_and_neither_WSL_nor_Hyper_V_says_so_plainly_and_stops()
    {
        _present.Remove("wsl");
        _engine = c => c.Contains("info") ? Bad("x") : c.Contains("HypervisorPresent") || c.StartsWith("powershell", StringComparison.Ordinal) ? Ok("False") : Ok("");
        var (exit, o) = await SectionAsync(Wired(), "y\n");
        Assert.Equal(1, exit);
        Assert.Contains("neither WSL2 nor Hyper-V is available", o);
        Assert.DoesNotContain(_calls, c => c.Contains("machine init"));
    }

    [Fact]
    public async Task A_missing_image_is_announced_then_built_with_streamed_progress_and_the_build_context_folders()
    {
        var built = false;
        ProcessResult Built() { built = true; return Ok(""); }
        _engine = c => c.Contains("image inspect") && c.Contains("factory.inputs") ? (built ? Ok("H1") : Bad("no such image")) : c.Contains(" build ") || c.StartsWith("podman build", StringComparison.Ordinal) ? Built() : Healthy(c);
        var (exit, o) = await SectionAsync(Wired());
        Assert.Equal(0, exit);
        Assert.Contains("the runner image is missing: building it. This is about 5 GB", o);
        Assert.Contains("STEP 1/2: FROM docker.io/library/node", o);
        Assert.Contains("built runner image factory-s2-runner:latest", o);
        Assert.Contains(_calls, c => c.StartsWith("podman build", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_changed_input_rebuilds_but_an_image_without_a_label_is_kept()
    {
        _engine = c => c.Contains("factory.inputs") ? Ok("OLD") : Healthy(c);
        var (_, o) = await SectionAsync(Wired());
        Assert.Contains("inputs changed", o);
        Assert.Contains(_calls, c => c.StartsWith("podman build", StringComparison.Ordinal));

        _calls.Clear();
        _engine = c => c.Contains("factory.inputs") ? Ok("<no value>") : Healthy(c);
        (_, o) = await SectionAsync(Wired());
        Assert.Contains("built outside this setup", o);
        Assert.DoesNotContain(_calls, c => c.StartsWith("podman build", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_certificate_error_in_the_build_names_the_company_proxy_and_repeats_none_of_the_output()
    {
        _engine = c => c.StartsWith("podman build", StringComparison.Ordinal) ? Bad(@"x509: certificate signed by unknown authority at C:\Users\someone\proj token=abc123") : c.Contains("factory.inputs") ? Bad("none") : c.StartsWith("podman build", StringComparison.Ordinal) ? Bad(@"x509: certificate signed by unknown authority at C:\Users\someone\proj token=abc123") : Healthy(c);
        var (exit, o) = await SectionAsync(Wired());
        Assert.Equal(1, exit);
        Assert.Contains("a certificate error", o);
        Assert.Contains("company proxy", o);
        Assert.DoesNotContain("someone", o);
        Assert.DoesNotContain("abc123", o);
    }

    [Fact]
    public async Task Users_are_tried_in_order_and_the_first_that_passes_is_stored()
    {
        _engine = Healthy;
        _probe = u => u == "keep-id" ? [new("write", true, TimeSpan.Zero, "")] : [new("write", true, TimeSpan.Zero, ""), new("delete everything from the host", false, TimeSpan.Zero, "permission denied")];
        var (exit, o) = await SectionAsync(Wired());
        Assert.Equal(0, exit);
        Assert.Equal("keep-id", Saved().Env["FACTORY_CONTAINER_USER"]);
        Assert.Contains("step failed as user 0:0: delete everything from the host", o);
        Assert.Contains("step failed as user 1000:1000", o);
    }

    [Fact]
    public async Task When_no_user_passes_the_failing_step_gets_a_cause_and_a_fix_and_no_user_is_stored()
    {
        _engine = Healthy;
        _probe = _ => [new("symlink", false, TimeSpan.Zero, "ln: failed C:\\Users\\someone\\x: Operation not permitted")];
        var (exit, o) = await SectionAsync(Wired());
        Assert.Equal(1, exit);
        Assert.Contains("the sandbox test failed at: symlink", o);
        Assert.Contains("FACTORY_CONTAINER_USER keep-id", o);
        Assert.DoesNotContain("someone", o);
        Assert.False(Saved().Env.ContainsKey("FACTORY_CONTAINER_USER"));
    }

    [Fact]
    public async Task On_Linux_the_default_user_is_probed_once_and_nothing_is_stored()
    {
        _engine = Healthy;
        var users = new List<string>();
        _probe = u => { users.Add(u); return [new("write", true, TimeSpan.Zero, "")]; };
        var (exit, _) = await SectionAsync(Wired(windows: false));
        Assert.Equal(0, exit);
        Assert.Equal(["default"], users);
        Assert.False(Saved().Env.ContainsKey("FACTORY_CONTAINER_USER"));
    }

    [Fact]
    public async Task A_missing_podman_is_not_installed_for_you()
    {
        _present.Remove("podman");
        var (exit, o) = await SectionAsync(Wired());
        Assert.Equal(1, exit);
        Assert.Contains("podman is not on the PATH", o);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task A_missing_designc_python_folder_stops_with_the_fix()
    {
        _engine = Healthy;
        _dirs.Clear();
        var (exit, o) = await SectionAsync(Wired());
        Assert.Equal(1, exit);
        Assert.Contains("designc's python folder was not found", o);
    }

    [Fact]
    public void Diagnose_names_each_cause_without_echoing_the_output()
    {
        Assert.Contains("company proxy", string.Join(' ', SandboxSetup.Diagnose("tls: failed to verify certificate")));
        Assert.Contains("disk is full", string.Join(' ', SandboxSetup.Diagnose("no space left on device")));
        Assert.Contains("not recognised", string.Join(' ', SandboxSetup.Diagnose("C:\\secret\\thing exploded")));
        Assert.DoesNotContain("secret", string.Join(' ', SandboxSetup.Diagnose("C:\\secret\\thing exploded")));
    }

    [Fact]
    public void The_inputs_hash_follows_certs_crt_files_only_and_counts_utf8_bytes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hash-certs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "certs"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "Dockerfile"), "FROM x\n");
            var h0 = SandboxSetupEnv.HashInputs([dir]);
            File.WriteAllText(Path.Combine(dir, "certs", "k.key"), "secret");
            File.WriteAllText(Path.Combine(dir, "certs", ".gitkeep"), "");
            Assert.Equal(h0, SandboxSetupEnv.HashInputs([dir]));
            File.WriteAllText(Path.Combine(dir, "certs", "k.key"), "other");
            Assert.Equal(h0, SandboxSetupEnv.HashInputs([dir]));
            File.WriteAllText(Path.Combine(dir, "certs", "soci\u00e9t\u00e9.crt"), "A");
            var h1 = SandboxSetupEnv.HashInputs([dir]);
            Assert.NotEqual(h0, h1);
            File.WriteAllText(Path.Combine(dir, "certs", "soci\u00e9t\u00e9.crt"), "B");
            Assert.NotEqual(h1, SandboxSetupEnv.HashInputs([dir]));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void The_inputs_hash_ignores_line_endings_and_build_folders()
    {
        var a = Directory.CreateTempSubdirectory("h").FullName;
        var b = Directory.CreateTempSubdirectory("h").FullName;
        try
        {
            File.WriteAllText(Path.Combine(a, "f.txt"), "one\ntwo\n");
            File.WriteAllText(Path.Combine(b, "f.txt"), "one\r\ntwo\r\n");
            Directory.CreateDirectory(Path.Combine(b, "node_modules"));
            File.WriteAllText(Path.Combine(b, "node_modules", "x"), "junk");
            Assert.Equal(SandboxSetupEnv.HashInputs([a]), SandboxSetupEnv.HashInputs([b]));
            File.WriteAllText(Path.Combine(b, "f.txt"), "one\r\nthree\r\n");
            Assert.NotEqual(SandboxSetupEnv.HashInputs([a]), SandboxSetupEnv.HashInputs([b]));
        }
        finally { Directory.Delete(a, true); Directory.Delete(b, true); }
    }

    [Fact]
    public void Diagnose_prefers_the_failed_buildkit_step_over_a_later_parallel_FROM_header()
    {
        var log = "#5 [stage-1 2/4] RUN git clone https://example.test/x.git\n#5 0.4 fatal: server certificate verification failed\n" +
                  "#6 [stage-0 1/2] FROM docker.io/library/debian:12\n#6 CANCELED\n------\n > [stage-1 2/4] RUN git clone https://example.test/x.git:\n" +
                  "#5 0.4 fatal: server certificate verification failed\n------\nERROR: failed to solve: process \"/bin/sh -c git clone https://example.test/x.git\" did not complete successfully: exit code: 128";
        var text = string.Join(' ', SandboxSetup.Diagnose(log));
        Assert.Contains("docker/runner/certs", text);
        Assert.DoesNotContain("podman machine ssh", text);
        // Without the summary lines the process-failure line alone also names a RUN step.
        var bare = "#6 [stage-0 1/2] FROM docker.io/library/debian:12\nfatal: server certificate verification failed\nERROR: failed to solve: process \"/bin/sh -c git clone x\" did not complete successfully: exit code: 128";
        Assert.Contains("docker/runner/certs", string.Join(' ', SandboxSetup.Diagnose(bare)));
    }

    [Fact]
    public void A_swap_only_warning_does_not_make_matching_limits_inconclusive()
    {
        var o = new Factory.Harness.Sandbox.DockerSandboxOptions();
        var mem = Factory.Harness.Sandbox.DockerSandbox.ResourceLimitArgs(o);
        Assert.NotEmpty(mem);
        string Read(string extra) => extra + $"mem={ParseMem(o.Memory)}\ncpu={(long)(o.Cpus * 100000)} 100000\npids={o.Pids}\n";
        static long ParseMem(string s) { var t = s.ToLowerInvariant().TrimEnd('b'); return t[^1] switch { 'g' => long.Parse(t[..^1], System.Globalization.CultureInfo.InvariantCulture) << 30, 'm' => long.Parse(t[..^1], System.Globalization.CultureInfo.InvariantCulture) << 20, 'k' => long.Parse(t[..^1], System.Globalization.CultureInfo.InvariantCulture) << 10, _ => long.Parse(t, System.Globalization.CultureInfo.InvariantCulture) }; }
        Assert.Equal("cgroup limits verified", Factory.Harness.Sandbox.SandboxPreflight.JudgeLimits(Read("WARNING: Your kernel does not support swap limit capabilities or the cgroup is not mounted. Memory limited without swap.\n"), o));
        Assert.Contains("inconclusive", Factory.Harness.Sandbox.SandboxPreflight.JudgeLimits(Read("WARNING: Your kernel does not support cgroup cpu limit.\n"), o));
        // A combined warning names a requested limit too, so matching readback must not hide it.
        Assert.Contains("inconclusive", Factory.Harness.Sandbox.SandboxPreflight.JudgeLimits(Read("WARNING: memory and swap limits are not supported\n"), o));
    }

    [Fact]
    public void Diagnose_judges_the_tail_so_package_names_in_a_build_log_are_not_a_certificate_error()
    {
        var log = string.Join("\n", Enumerable.Range(0, 80).Select(i => $"Setting up openssl ({i}) ... ca-certificates libssl3 proxy timeout denied"))
            + "\nE: Unable to locate package nonsense-pkg\nerror building at STEP 9";
        Assert.Contains("not recognised", string.Join(' ', SandboxSetup.Diagnose(log)));
        Assert.Contains("a certificate error", string.Join(' ', SandboxSetup.Diagnose("Get \"https://x\": tls: failed to verify certificate: x509: certificate signed by unknown authority")));
        Assert.Contains("a certificate error", string.Join(' ', SandboxSetup.Diagnose(string.Join("\n", Enumerable.Repeat("fine", 100)) + "\ncurl: (60) SSL certificate problem: self-signed certificate in certificate chain")));
        Assert.Contains("a certificate error", string.Join(' ', SandboxSetup.Diagnose("npm ERR! code SELF_SIGNED_CERT_IN_CHAIN")));
        Assert.Contains("a certificate error", string.Join(' ', SandboxSetup.Diagnose("unable to get local issuer certificate")));
        // an old certificate line far above the tail does not count
        Assert.Contains("not recognised", string.Join(' ', SandboxSetup.Diagnose("x509: old\n" + string.Join("\n", Enumerable.Repeat("line", 40)) + "\nboom")));
    }

    [Fact]
    public void Diagnose_tells_a_permission_error_from_a_registry_refusal()
    {
        var perm = string.Join(' ', SandboxSetup.Diagnose("npm ERR! Error: EACCES: permission denied, mkdir '/work/node_modules'"));
        Assert.Contains("container user", perm);
        Assert.DoesNotContain("registry refused", perm);
        Assert.Contains("registry refused", string.Join(' ', SandboxSetup.Diagnose("denied: requested access to the resource is denied")));
        Assert.Contains("registry refused", string.Join(' ', SandboxSetup.Diagnose("toomanyrequests: You have reached your pull rate limit")));
    }

    [Fact]
    public void Diagnose_disk_advice_does_not_offer_disk_size_as_a_general_fix()
    {
        var d = SandboxSetup.Diagnose("no space left on device");
        Assert.Contains("Hyper-V machine only: podman machine set --disk-size", d[1]);
        Assert.Contains("WSL", d[1]);
    }

    [Fact]
    public void Diagnose_names_a_git_certificate_failure_and_points_at_the_certs_folder()
    {
        var d = string.Join(' ', SandboxSetup.Diagnose("fatal: unable to access 'https://x/': server certificate verification failed. CAfile: none"));
        Assert.Contains("git", d);
        Assert.Contains("docker/runner/certs", d);
        Assert.Contains("Behind a corporate proxy", d);
        Assert.DoesNotContain("add your company's root certificate to the podman machine", d);
        Assert.DoesNotContain("not recognised", d);
    }

    [Fact]
    public void Diagnose_names_a_gradle_missing_dependency_as_a_possible_hidden_TLS_error()
    {
        var d = string.Join(' ', SandboxSetup.Diagnose("Could not resolve org.x:y:1.0.\n  Searched in the following locations\n  was not found in any of the following sources"));
        Assert.Contains("hidden TLS error", d);
        Assert.Contains("docker/runner/certs", d);
    }

    [Theory]
    [InlineData("crun: the requested cgroup controller `cpu` is not available: OCI runtime error")]
    [InlineData("Error: crun: controller pids is not available")]
    [InlineData("crun: open /sys/fs/cgroup/user.slice/x/memory.max: No such file or directory: OCI runtime attempted to invoke")]
    public void Diagnose_names_the_missing_cgroup_controllers_with_both_options_for_the_owner(string output)
    {
        var d = string.Join(' ', SandboxSetup.Diagnose(output));
        Assert.Contains("no delegated controllers", d);
        Assert.Contains("podman machine set --rootful", d);
        Assert.Contains("SEPARATE storage", d);
        Assert.Contains("rebuilt", d);
        Assert.Contains("Delegate=cpu cpuset io memory pids", d);
        Assert.DoesNotContain("not recognised", d);
    }

    [Fact]
    public async Task A_probe_failure_prints_the_engines_message_for_that_user_and_explains_a_root_failure()
    {
        _probe = u => u == "0:0"
            ? [new("write and chmod inside the sandbox", false, TimeSpan.FromSeconds(1), "chmod: changing permissions of 'w.txt': Operation not permitted")]
            : [new("write", true, TimeSpan.FromSeconds(1), "")];
        _engine = Healthy;
        var (exit, o) = await SectionAsync(Wired(), "", "--yes");
        Assert.Equal(0, exit);
        Assert.Contains("step failed as user 0:0: write and chmod inside the sandbox", o);
        Assert.Contains("engine said: operation not permitted", o);
        Assert.DoesNotContain("w.txt", o);
        Assert.Contains("--cap-drop ALL", o);
    }

    [Fact]
    public async Task Setup_reports_unavailable_cgroup_limits_before_the_sandbox_test()
    {
        _engine = c => c.Contains(" run ") && c.Contains("--memory") ? Bad("Error: crun: the requested cgroup controller `memory` is not available") : Healthy(c);
        var (exit, o) = await SectionAsync(Wired(), "", "--yes");
        Assert.Equal(1, exit);
        Assert.Contains("cannot apply the sandbox's resource limits", o);
        Assert.Contains("podman machine set --rootful", o);
        Assert.Contains("Delegate=cpu cpuset io memory pids", o);
        Assert.DoesNotContain("testing the sandbox", o);
    }

    [Fact]
    public async Task A_probe_failure_never_prints_free_text_from_the_engine()
    {
        const string secret = "Authorization: Bearer abc123SECRET token=ghp_XYZ user=jdoe path=\"C:\\Users\\Jane Doe\\my project\\x\" /home/jdoe/my project";
        _probe = u => u == "0:0"
            ? [new("write and chmod inside the sandbox", false, TimeSpan.FromSeconds(1), secret)]
            : [new("write", true, TimeSpan.FromSeconds(1), "")];
        _engine = Healthy;
        var (_, o) = await SectionAsync(Wired(), "", "--yes");
        Assert.Contains("engine said: engine error (details not shown)", o);
        foreach (var leak in new[] { "abc123SECRET", "ghp_XYZ", "jdoe", "Jane Doe", "my project", "Bearer" }) Assert.DoesNotContain(leak, o);
    }

    [Fact]
    public void A_tls_failure_pulling_a_base_image_after_a_successful_RUN_gets_base_image_advice()
    {
        var d = string.Join(' ', SandboxSetup.Diagnose("STEP 3/9: RUN apt-get update\n--> ok\nSTEP 4/9: FROM docker.io/library/node:22\nTrying to pull docker.io/library/node:22...\nError: initializing source: tls: failed to verify certificate: x509: certificate signed by unknown authority"));
        Assert.Contains("podman machine ssh", d);
        Assert.DoesNotContain("build the image with", d);
        var run = string.Join(' ', SandboxSetup.Diagnose("STEP 4/9: FROM docker.io/library/node:22\nSTEP 5/9: RUN git clone x\nfatal: unable to access: server certificate verification failed"));
        Assert.DoesNotContain("podman machine ssh", run);
    }

    [Fact]
    public void A_multi_stage_build_header_with_a_stage_prefix_still_names_the_failing_stage()
    {
        var pull = string.Join(' ', SandboxSetup.Diagnose("[1/2] STEP 3/9: RUN apt-get update\n[2/2] STEP 1/4: FROM docker.io/library/node:22\nTrying to pull docker.io/library/node:22...\nError: initializing source: tls: failed to verify certificate: x509: certificate signed by unknown authority"));
        Assert.Contains("podman machine ssh", pull);
        var run = string.Join(' ', SandboxSetup.Diagnose("[1/2] STEP 1/4: FROM docker.io/library/node:22\nTrying to pull docker.io/library/node:22...\n[2/2] STEP 2/4: RUN git clone x\nfatal: unable to access: server certificate verification failed"));
        Assert.DoesNotContain("podman machine ssh", run);
    }

    [Fact]
    public void A_certificate_failure_during_machine_init_gets_host_side_advice_not_machine_ssh()
    {
        var d = string.Join(' ', SandboxSetup.Diagnose("Error: x509: certificate signed by unknown authority", null, engineStage: true, machineInit: true));
        Assert.DoesNotContain("podman machine ssh, then", d);
        Assert.Contains("operating system trust store", d);
        Assert.Contains("certs.d", d);
    }

    [Fact]
    public void Certificate_failures_of_the_engine_itself_keep_the_machine_trust_advice()
    {
        var init = string.Join(' ', SandboxSetup.Diagnose("Error: x509: certificate signed by unknown authority", null, engineStage: true));
        Assert.Contains("podman machine ssh", init);
        Assert.DoesNotContain("build the image with", init);
        var pull = string.Join(' ', SandboxSetup.Diagnose("STEP 1/9: FROM docker.io/library/node\nTrying to pull docker.io/library/node...\nError: initializing source: tls: failed to verify certificate: x509: certificate signed by unknown authority"));
        Assert.Contains("podman machine ssh", pull);
        Assert.DoesNotContain("build the image with", pull);
    }

    [Fact]
    public void Certificate_failures_inside_a_RUN_step_point_at_the_certs_folder()
    {
        var d = string.Join(' ', SandboxSetup.Diagnose("STEP 4/9: RUN npm ci\nnpm ERR! code SELF_SIGNED_CERT_IN_CHAIN"));
        Assert.Contains("docker/runner/certs", d);
        Assert.DoesNotContain("podman machine ssh", d);
    }

    [Fact]
    public async Task A_failure_prints_each_label_once()
    {
        _engine = c => c.StartsWith("podman image inspect", StringComparison.Ordinal) ? Bad("none") : c.Contains("build") ? Bad("x509: certificate signed by unknown authority") : Healthy(c);
        var (exit, o) = await SectionAsync(Wired(), "", "--yes");
        Assert.Equal(1, exit);
        Assert.DoesNotContain("fix: cause:", o);
        Assert.DoesNotContain("fix: fix:", o);
        Assert.Contains("  cause: a certificate error", o);
        Assert.Contains("  fix: build the image with your company's root certificate", o);
        Assert.DoesNotContain("podman machine ssh", o);
    }

    [Fact]
    public async Task Npm_is_checked_once_with_the_chosen_user_after_the_user_probes()
    {
        _probe = u => u == "0:0" ? [new("write", false, TimeSpan.FromSeconds(1), "EACCES permission denied")] : [new("write", true, TimeSpan.FromSeconds(1), "")];
        var (exit, o) = await SectionAsync(Wired(), "", "--yes");
        Assert.Equal(0, exit);
        Assert.Equal(["1000:1000"], _npmUsers);
        Assert.Contains("FACTORY_CONTAINER_USER=1000:1000", o);
        Assert.Contains("will be saved", o);
        Assert.DoesNotContain("is saved", o);
    }

    [Fact]
    public async Task A_blocked_public_npm_registry_warns_and_still_saves_the_user()
    {
        _npm = _ => [new("npm reaches the public registry from the bridge network", false, TimeSpan.FromSeconds(1), "npm ERR! network request to https://registry.npmjs.org failed, reason: getaddrinfo ENOTFOUND")];
        var (exit, o) = await SectionAsync(Wired(), "", "--yes");
        Assert.Equal(0, exit);
        Assert.Contains("WARN  npm check failed", o);
        Assert.Contains("private npm feed uses its own .npmrc", o);
        Assert.DoesNotContain("FAIL", o);
        Assert.Equal("0:0", Saved().Env["FACTORY_CONTAINER_USER"]);
    }

    [Fact]
    public async Task No_user_works_means_npm_is_never_tried()
    {
        _probe = _ => [new("write", false, TimeSpan.FromSeconds(1), "boom")];
        var (exit, _) = await SectionAsync(Wired(), "", "--yes");
        Assert.Equal(1, exit);
        Assert.Empty(_npmUsers);
    }
}
