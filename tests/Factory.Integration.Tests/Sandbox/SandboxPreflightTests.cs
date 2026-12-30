using Factory.Harness.Sandbox;
using Xunit;

namespace Factory.Integration.Tests.Sandbox;

/// The docker sandbox's preconditions, with the OS and the PATH injected: a plain line and the fix before anything starts.
public class SandboxPreflightTests
{
    private static readonly string[] Docker = ["docker"];
    private static readonly string[] Local = ["local"];
    private static readonly string[] Both = ["docker", "local"];

    [Fact]
    public void A_missing_podman_names_the_two_fixes_in_one_line_each()
    {
        var p = SandboxPreflight.Problem(Docker, false, false, _ => false, "podman");
        Assert.NotNull(p);
        Assert.Contains("podman is not on the PATH", p!.What);
        Assert.DoesNotContain('\n', p.What);
        Assert.Contains("factory-s2 config set FACTORY_CONTAINER_ENGINE docker", p.ToString());
        Assert.Contains("install podman", p.ToString());
    }

    [Fact]
    public void A_missing_docker_says_install_it()
    {
        var p = SandboxPreflight.Problem(Docker, false, false, _ => false, "docker");
        Assert.Contains("install docker", p!.ToString());
    }

    [Fact]
    public void An_engine_on_the_PATH_on_Linux_is_fine_which_is_the_default_unchanged()
    {
        Assert.Null(SandboxPreflight.Problem(Docker, false, false, n => n == "podman", "podman"));
        Assert.Null(SandboxPreflight.Problem(Docker, false, false, n => n == "docker", "docker"));
    }

    [Fact]
    public void Native_Windows_no_longer_asks_for_WSL_when_the_engine_is_on_the_PATH()
    {
        Assert.Null(SandboxPreflight.Problem(Docker, false, true, _ => true, "podman"));
        Assert.Contains("podman is not on the PATH", SandboxPreflight.Problem(Docker, false, true, _ => false, "podman")!.What);
    }

    private static SandboxPreflight.EngineRun Engine(int info = 0, string mem = "8589934592", int image = 0, List<string>? asked = null) => (args, _) =>
    {
        asked?.Add(string.Join(' ', args));
        return Task.FromResult(args[0] == "info" ? (info, mem) : args[0] == "image" ? (image, "") : (0, ""));
    };

    private static Task<SandboxProblem?> OnWindows(SandboxPreflight.EngineRun run, string engine = "podman") =>
        SandboxPreflight.ProblemAsync(Docker, false, true, _ => true, engine, run, "factory-s2-runner:latest", CancellationToken.None);

    [Fact]
    public async Task A_running_machine_that_does_not_answer_points_at_setup_first_and_restarts_nothing()
    {
        var asked = new List<string>();
        SandboxPreflight.EngineRun run = (args, _) =>
        {
            asked.Add(string.Join(' ', args));
            return Task.FromResult(args[0] == "machine" ? (0, "[{\"Name\":\"podman-machine-default\",\"Running\":true}]") : (1, "cannot connect"));
        };
        var problem = await OnWindows(run);
        Assert.NotNull(problem);
        Assert.Equal("the podman machine is running but not answering", problem!.What);
        Assert.StartsWith("factory-s2 setup --section sandbox", problem.Fixes[0]);
        Assert.Contains("podman machine stop, then podman machine start", problem.Fixes[1]);
        Assert.DoesNotContain(asked, a => a.Contains("stop") || a.Contains("start"));
    }

    [Fact]
    public async Task A_stopped_machine_still_says_not_running()
    {
        SandboxPreflight.EngineRun run = (args, _) => Task.FromResult(args[0] == "machine" ? (0, "[{\"Name\":\"m\",\"Running\":false}]") : (1, "x"));
        Assert.StartsWith("the podman machine is not running", (await OnWindows(run))!.What);
    }

    [Fact]
    public async Task Windows_reports_cgroup_limits_that_cannot_apply_using_the_sandboxs_own_flags()
    {
        var asked = new List<string>();
        SandboxPreflight.EngineRun run = (args, _) =>
        {
            asked.Add(string.Join(' ', args));
            return Task.FromResult(args[0] == "info" ? (0, "8589934592") : args[0] == "run" ? (126, "crun: the requested cgroup controller `pids` is not available") : (0, ""));
        };
        var p = await OnWindows(run);
        Assert.Contains("cannot apply the sandbox's resource limits", p!.What);
        Assert.Contains("podman machine stop, then podman machine set --rootful, then podman machine start", p.ToString());
        Assert.Contains("Delegate=cpu cpuset io memory pids", p.ToString());
        var probe = asked.Single(a => a.StartsWith("run ", StringComparison.Ordinal));
        Assert.Contains("--memory 4g", probe);
        Assert.Contains("--cpus 2", probe);
        Assert.Contains("--pids-limit 1024", probe);
        Assert.Contains("--cap-drop ALL", probe);
        Assert.Contains("--network none", probe);
        Assert.Contains("--entrypoint sh", probe);
    }

    [Fact]
    public async Task An_unrelated_failure_of_the_limit_probe_does_not_stop_a_run()
    {
        SandboxPreflight.EngineRun run = (args, _) => Task.FromResult(args[0] == "info" ? (0, "8589934592") : args[0] == "run" ? (125, "something else") : (0, ""));
        Assert.Null(await OnWindows(run));
    }

    private static async Task<string?> Status(int exit, string output)
    {
        string? status = null;
        SandboxPreflight.EngineRun run = (args, _) => Task.FromResult(args[0] == "info" ? (0, "8589934592") : args[0] == "run" ? (exit, output) : (0, ""));
        Assert.Null(await SandboxPreflight.ProblemAsync(Docker, false, true, _ => true, "podman", run, "img", CancellationToken.None, s => status = s));
        return status;
    }

    [Fact]
    public async Task Limits_are_called_verified_only_when_the_container_reads_back_the_requested_values()
    {
        Assert.Equal("cgroup limits verified", await Status(0, "mem=4294967296\ncpu=200000 100000\npids=1024\n"));
    }

    [Fact]
    public async Task A_probe_that_started_but_shows_a_dropped_or_different_limit_is_not_verified()
    {
        foreach (var o in new[] { "mem=max\ncpu=200000 100000\npids=1024", "mem=4294967296\ncpu=max 100000\npids=1024", "mem=4294967296\ncpu=200000 100000\npids=max", "", "mem=4294967296\ncpu=100000 100000\npids=1024" })
            Assert.StartsWith("cgroup limits not verified (inconclusive:", await Status(0, o));
    }

    [Fact]
    public async Task An_engine_warning_that_a_limit_is_unsupported_is_not_verified_even_with_exit_zero()
    {
        var s = await Status(0, "WARN[0000] Your kernel does not support memory limit capabilities or the cgroup is not mounted. Limitation discarded.\nmem=4294967296\ncpu=200000 100000\npids=1024");
        Assert.StartsWith("cgroup limits not verified (inconclusive:", s);
    }

    [Fact]
    public async Task An_inconclusive_limit_probe_says_not_verified_with_a_safe_reason_and_does_not_block()
    {
        string? status = null;
        SandboxPreflight.EngineRun run = (args, _) => Task.FromResult(args[0] == "info" ? (0, "8589934592") : args[0] == "run" ? (125, "Error: token=ghp_SECRET C:\\Users\\jdoe") : (0, ""));
        Assert.Null(await SandboxPreflight.ProblemAsync(Docker, false, true, _ => true, "podman", run, "img", CancellationToken.None, s => status = s));
        Assert.StartsWith("cgroup limits not verified (inconclusive:", status);
        Assert.DoesNotContain("ghp_SECRET", status);
        Assert.DoesNotContain("jdoe", status);
    }

    [Fact]
    public async Task A_skipped_limit_probe_says_not_verified()
    {
        string? status = null;
        Assert.Null(await SandboxPreflight.ProblemAsync(Docker, false, false, _ => true, "podman", Engine(), "img", CancellationToken.None, s => status = s));
        Assert.StartsWith("cgroup limits not verified (skipped", status);
    }

    [Fact]
    public async Task Windows_with_a_stopped_machine_says_to_start_it()
    {
        var p = await OnWindows(Engine(info: 125));
        Assert.Contains("not running", p!.What);
        Assert.Contains("podman machine start", p.ToString());
        Assert.Contains("factory-s2 setup --section sandbox", p.ToString());
    }

    [Fact]
    public async Task Windows_with_a_missing_image_points_at_the_setup_section()
    {
        var p = await OnWindows(Engine(image: 1));
        Assert.Contains("factory-s2-runner:latest is not in podman", p!.What);
        Assert.Contains("factory-s2 setup --section sandbox", p.ToString());
    }

    [Fact]
    public async Task Windows_with_less_than_4_GB_says_how_to_raise_it()
    {
        var p = await OnWindows(Engine(mem: "2147483648"));
        Assert.Contains("2 GB", p!.What);
        var t = p.ToString();
        Assert.Contains(".wslconfig", t);
        Assert.Contains("memory=6GB", t);
        Assert.Contains("wsl --shutdown", t);
        Assert.Contains("stops every running WSL distro", t);
        Assert.True(t.IndexOf(".wslconfig") < t.IndexOf("podman machine set --memory 6144"), "the WSL route comes first");
        Assert.Contains("Hyper-V machine only: podman machine stop, then podman machine set --memory 6144", t);
    }

    [Fact]
    public async Task Windows_with_a_healthy_machine_passes_and_asks_only_the_engine()
    {
        var asked = new List<string>();
        Assert.Null(await OnWindows(Engine(asked: asked)));
        Assert.Equal(3, asked.Count); // info, image inspect, and the limit probe
    }

    [Fact]
    public async Task Windows_with_docker_that_is_down_says_to_start_it_and_never_echoes_engine_output()
    {
        var p = await OnWindows(Engine(info: 1, mem: @"C:\Users\someone\secret"), "docker");
        Assert.Contains("docker cannot reach its engine", p!.What);
        Assert.DoesNotContain("someone", p.ToString());
    }

    [Fact]
    public async Task Linux_never_asks_the_engine_so_its_behaviour_is_unchanged()
    {
        var asked = new List<string>();
        var p = await SandboxPreflight.ProblemAsync(Docker, false, false, _ => true, "podman", Engine(asked: asked), "img", CancellationToken.None);
        Assert.Null(p);
        Assert.Empty(asked);
    }

    private static SandboxPreflight.EngineRun Inspect(int exit, string output) => (_, _) => Task.FromResult((exit, output));

    [Fact]
    public async Task An_image_that_does_not_declare_the_browser_says_to_rebuild_it()
    {
        var p = await SandboxPreflight.StaleImageProblemAsync(Docker, "docker", Inspect(0, "PATH=/usr/bin\nPLAYWRIGHT_BROWSERS_PATH=/opt/playwright\n"), "factory-s2-runner:latest", CancellationToken.None);
        Assert.Contains("out of date", p!.What);
        Assert.Contains("CHROME_PATH", p.What);
        Assert.Contains("rebuild", p.ToString());
    }

    [Fact]
    public async Task A_current_image_a_missing_image_or_the_local_sandbox_is_not_stale()
    {
        Assert.Null(await SandboxPreflight.StaleImageProblemAsync(Docker, "docker", Inspect(0, "CHROME_PATH=/opt/playwright/chromium-bin\n"), "i", CancellationToken.None));
        Assert.Null(await SandboxPreflight.StaleImageProblemAsync(Docker, "docker", Inspect(1, "no such image"), "i", CancellationToken.None));
        Assert.Null(await SandboxPreflight.StaleImageProblemAsync(Local, "docker", Inspect(0, "PATH=/x\n"), "i", CancellationToken.None));
    }

    [Fact]
    public void The_local_sandbox_has_no_preconditions_on_any_OS()
    {
        Assert.Null(SandboxPreflight.Problem(Local, false, true, _ => false, "podman"));
        Assert.Null(SandboxPreflight.Problem(Local, false, false, _ => false, "podman"));
    }

    [Fact]
    public void A_local_fallback_after_docker_is_left_to_the_fallback()
    {
        Assert.Null(SandboxPreflight.Problem(Both, true, true, _ => false, "podman"));
        Assert.NotNull(SandboxPreflight.Problem(Both, false, true, _ => false, "podman"));
    }
}
