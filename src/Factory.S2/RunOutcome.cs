using System.Text.Json;
using Factory.Core;

namespace Factory.S2;

/// How a run ended: a RunFinished status (merged, parked, ...), or refused / no_result from the CLI.
public sealed record RunOutcome(string Status, string Reason, int ExitCode)
{
    /// A run that ended failed, parked or cancelled has a story worth reading (`factory-s2 explain`); a refusal before any run row, or a rejected input, does not.
    public static bool NeedsExplaining(string status) =>
        status is not ("merged" or "auto_merge_enabled" or "ready_for_review" or "refused" or "rejected" or "no_result");

    /// 0 done, 3 parked for a person (including checkpoints), 1 anything else.
    public static int ExitCodeOf(string status) =>
        status switch { "merged" or "auto_merge_enabled" or "ready_for_review" => 0, "parked" or Checkpoint.Status or Checkpoint.DriftStatus => 3, _ => 1 };
}

/// `.factory/runs/<id>/result.json`: how the last attempt at a run ended and why, written on every exit
/// path (a crash is `failed`, a rejected input `rejected`, Ctrl+C `cancelled`) so the reason is on disk,
/// not only in the terminal. A resume replaces it.
public static class RunOutcomeFile
{
    public static string PathIn(string runDir) => Path.Combine(runDir, "result.json");

    /// Runs the body and records its outcome; an exception is recorded, then rethrown unchanged.
    /// `ended` hears every outcome (best effort: its own failure is printed, never thrown).
    /// `stopped` writes the run's `usage_limit` row for a limit hit outside a wave and returns the message with the real resume command.
    public static async Task<int> RecordAsync(string runDir, string runId, Func<Task<RunOutcome>> body, Func<RunOutcome, Task>? ended = null, Func<string?, Task<string>>? stopped = null)
    {
        RunOutcome outcome;
        try { outcome = await body(); }
        catch (Exception e) when (Factory.Harness.ModelUsageLimitException.In(e) is { } limit)
        {
            // Outside a team (the planner, a reviewer, the merge): the same clean stop as in a wave, not a crash.
            var reason = UsageLimitStop.Message(limit.Resets, $"re-run with --run-id {runId}");
            if (stopped is not null)
            {
                try { reason = await stopped(limit.Resets); }
                catch (Exception e2) { Console.Error.WriteLine($"usage limit not written to the ledger ({e2.GetType().Name}: {e2.Message})"); }
            }
            Console.Error.WriteLine("usage limit reached: " + reason);
            Write(runDir, runId, "parked", reason, 3);
            var parked = new RunOutcome("parked", reason, 3);
            await Report(ended, parked);
            return parked.ExitCode;
        }
        catch (Exception e)
        {
            var status = e switch
            {
                OperationCanceledException => "cancelled",
                FactoryRejectedException => "rejected",
                _ => "failed",
            };
            var reason = e is OperationCanceledException ? RunGuard.ReasonOf(runId) ?? e.Message : e is FactoryRejectedException ? e.Message : $"{e.GetType().Name}: {e.Message}";
            Write(runDir, runId, status, reason, null);
            await Report(ended, new RunOutcome(status, reason, 1));
            throw;
        }
        Write(runDir, runId, outcome.Status, outcome.Reason, outcome.ExitCode);
        await Report(ended, outcome);
        return outcome.ExitCode;
    }

    private static async Task Report(Func<RunOutcome, Task>? ended, RunOutcome outcome)
    {
        if (ended is null) return;
        try { await ended(outcome); }
        catch (Exception e) { Console.Error.WriteLine($"run end not reported ({e.GetType().Name}: {e.Message})"); }
    }

    public static void Write(string runDir, string runId, string status, string reason, int? exitCode)
    {
        Directory.CreateDirectory(runDir);
        var json = JsonSerializer.Serialize(new { run = runId, status, reason, exitCode, at = DateTimeOffset.UtcNow },
            new JsonSerializerOptions { WriteIndented = true });
        var tmp = PathIn(runDir) + ".tmp";
        File.WriteAllText(tmp, json + "\n");
        File.Move(tmp, PathIn(runDir), overwrite: true);
    }
}
