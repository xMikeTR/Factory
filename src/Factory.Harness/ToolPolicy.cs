using Factory.Core;

namespace Factory.Harness;

/// Which policy file (or in-code list) governs a role, as loaded: `Hash` is "sha256:<hex>" of the file bytes (null for
/// the in-code list) and `Engine` names what evaluates it (agt@<version>, factory-allowlist@<Factory.Harness version>).
public sealed record PolicyRef(string Role, string File, string Source, string? Hash, string Engine)
{
    /// The ledger shape of a decision's policy: {file, source, hash, rule, engine}.
    public object ForLedger(string? rule) => new { file = File, source = Source, hash = Hash, rule, engine = Engine };

    /// An assembly's version without any "+commit" suffix.
    public static string VersionOf(System.Reflection.Assembly assembly)
    {
        var info = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info)) return info.Split('+')[0];
        return assembly.GetName().Version?.ToString() ?? "none";
    }
}

/// `Policy` is the policy that decided (null when none did, e.g. an unknown role); `Rule` the matched rule, when the engine names one.
public sealed record PolicyDecision(bool Allowed, string Reason, PolicyRef? Policy = null, string? Rule = null)
{
    public static PolicyDecision Allow(string reason = "allowed") => new(true, reason);
    public static PolicyDecision Deny(string reason) => new(false, reason);

    /// The ledger `policy` object, or null (so the key is omitted) when no policy decided.
    public object? PolicyForLedger => Policy?.ForLedger(Rule);
}

/// Evaluated before every tool call, in the agent middleware.
///
/// Production: Governance.AcsToolPolicy, the AGT policy engine over per-role files in policies/s2
/// (hand-authored now, mlang-compiled later). RoleAllowListPolicy is the in-code double; both pass
/// ToolPolicyContract. ScopedWorkspace enforces paths itself, so path safety does not depend on
/// either policy.
public interface IToolPolicy
{
    /// What is actually in memory: one ref per role this policy knows, ordered by role. run_started records it.
    IReadOnlyList<PolicyRef> Loaded { get; }

    PolicyDecision Evaluate(string role, string toolName, IReadOnlyDictionary<string, object?> args);
}

public static class Roles
{
    public const string Planner = "s2-planner";            // plan-level: handover -> plan.json
    public const string TaskPlanner = "s2-task-planner";    // per-task approach note, read-only
    public const string TestAuthor = "s2-test-author";      // writes tests inside `testWrites`, before any code
    public const string Implementer = "s2-implementer";     // writes code inside `writes`; the tests are fixed by then
    public const string Reviewer = "s2-reviewer";           // judges one task's green diff, read-only; on the reviewer pool
    public const string Qa = "s2-qa";                       // black-box tests of a run's requirements; on the reviewer pool
    public const string UxJudge = "s2-ux-judge";            // scores freeze-time screenshots against the design intent; a gradient, on the reviewer pool
    public const string Repro = "s2-repro";                 // drives a browser to reproduce a reported escape; the spec itself goes in via intake
    public const string Diagnosis = "s2-diagnosis";         // read-only: explains a TranslationError from the trace before the task re-runs
}

public sealed class RoleAllowListPolicy : IToolPolicy
{
    private static readonly Dictionary<string, HashSet<string>> Allowed = new()
    {
        [Roles.Planner] = ["read_file", "list_files", "submit_plan", "get_reference_map"],
        [Roles.TaskPlanner] = ["read_file", "list_files", "raise_needs_decision", "submit_approach"],
        [Roles.Reviewer] = ["read_file", "list_files", "submit_review", "confirm_equivalents"],
        [Roles.TestAuthor] = ["read_file", "list_files", "write_file", "delete_file", "run_command", "declare_done", "raise_needs_decision", "read_reference", "list_reference", "get_reference_map", "declare_equivalent"],
        [Roles.Qa] = ["read_file", "list_files", "write_file", "run_command", "submit_qa_tests"],
        [Roles.Implementer] = ["read_file", "list_files", "write_file", "delete_file", "run_command", "declare_done", "raise_needs_decision", "read_reference", "list_reference", "get_reference_map", "return_to_test_author", "check_quality", "playwright_cli"],
        // The browser CLI is for roles that drive a page; never the planner, task planner, reviewer, test author or QA (nor the merge stage, which has no agent).
        [Roles.UxJudge] = ["submit_ux_scores"],
        [Roles.Repro] = ["read_file", "list_files", "playwright_cli", "submit_reproduction"],
        [Roles.Diagnosis] = ["read_file", "list_files", "playwright_cli", "submit_diagnosis"],
    };

    private static readonly IReadOnlyDictionary<string, PolicyRef> Refs = Allowed.Keys.ToDictionary(r => r, r => new PolicyRef(r, "in-code", "allowlist", null, "factory-allowlist@" + PolicyRef.VersionOf(typeof(PolicyRef).Assembly)));

    public IReadOnlyList<PolicyRef> Loaded { get; } = Refs.Values.OrderBy(r => r.Role, StringComparer.Ordinal).ToList();

    public PolicyDecision Evaluate(string role, string toolName, IReadOnlyDictionary<string, object?> args)
    {
        var decision = Decide(role, toolName, args);
        return Refs.TryGetValue(role, out var r) ? decision with { Policy = r } : decision;
    }

    private static PolicyDecision Decide(string role, string toolName, IReadOnlyDictionary<string, object?> args)
    {
        if (!(Allowed.TryGetValue(role, out var tools) && tools.Contains(toolName)))
            return PolicyDecision.Deny($"role '{role}' may not call '{toolName}'");
        if (toolName == "run_command" && args.TryGetValue("command", out var c) && c?.ToString()?.Contains("--no-verify", StringComparison.Ordinal) == true)
            return PolicyDecision.Deny("--no-verify is not allowed: hooks are not skipped");
        return UiContractRules.Check(toolName, args) is { } denial ? PolicyDecision.Deny(denial) : PolicyDecision.Allow();
    }
}

/// The UI contract's denials, asked of UiPolicyFacts so that RoleAllowListPolicy, the yaml rules (through AcsToolPolicy's derived args) and
/// ScopedWorkspace share one source of facts. Only the roles that hold these tools reach here, and the tools are the only ones that carry
/// paths or commands: build roles are the ones with write_file and run_command, so no draft-screen exception exists for them.
internal static class UiContractRules
{
    public const string PreviewUpdate = "previews are approved in designc; the Factory never updates them";
    public const string ContractWrite = "the UI contract files (previews, specs, manifests, templates, page tests, generated page machines, Vitest config) are the Factory's seeded baseline; build roles never write them";
    public const string ContractShell = "shell commands may not change the UI contract files or reach the holdout";
    public const string HoldoutRead = "holdout samples are not for any agent: they are never read or listed";

    private static string? Arg(IReadOnlyDictionary<string, object?> args, string key) => args.TryGetValue(key, out var v) ? v?.ToString() : null;

    public static string? Check(string tool, IReadOnlyDictionary<string, object?> args) => tool switch
    {
        "run_command" when Arg(args, "command") is { } c => UiPolicyFacts.updatesSnapshots(c) ? PreviewUpdate : UiPolicyFacts.touchesUiContract(c) ? ContractShell : null,
        "write_file" or "delete_file" when Arg(args, "path") is { } p => UiPolicyFacts.isUiProtected(p) ? ContractWrite : null,
        "read_file" when Arg(args, "path") is { } p => UiPolicyFacts.isHoldout(p) ? HoldoutRead : null,
        "list_files" when Arg(args, "directory") is { } d => UiPolicyFacts.isHoldout(d) ? HoldoutRead : null,
        _ => null,
    };
}
