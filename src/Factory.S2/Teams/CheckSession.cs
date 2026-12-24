using System.Security.Cryptography;
using Factory.Harness;
using Factory.S2.Git;
using Factory.S2.Quality;

namespace Factory.S2.Teams;

/// One acting turn's `check_quality`. It answers from what is on the worktree: when nothing changed since the last check of this turn
/// (the worktree's real state, so an edit made by a command counts like a write_file), the check is not run again. The previous answer
/// comes back with the way out, and the turn's budget counts the repeat; at the bound the turn ends and verify judges the worktree.
/// It also keeps the expensive reads of the baseline for the whole turn, so each check does not restore and build it again.
internal sealed class CheckSession(GitWorkspace git, string worktree, TurnBudget budget, Func<CancellationToken, EdgeReads> newReads) : IAsyncDisposable
{
    private EdgeReads? _reads;
    private string? _lastState;
    private string? _lastAnswer;

    /// The reads a check shares across the turn; none until the first check.
    public EdgeReads Reads(CancellationToken ct) => _reads ??= newReads(ct);

    public async Task<string> CheckAsync(Func<EdgeReads, CancellationToken, Task<string>> run, CancellationToken ct)
    {
        var state = await StateAsync(ct);
        if (_lastAnswer is not null && state == _lastState)
        {
            var ending = budget.Repeated();
            var shown = _lastAnswer.Length == 0 ? "no quality findings" : _lastAnswer;
            return "Nothing has changed since your last check_quality, so it was not run again. Its answer was:\n" + shown
                + "\n\n" + (ending ? "This turn is ending: call declare_done." : "Calling it again will not change this. Fix the findings listed above first, or call declare_done now.");
        }
        budget.Changed();
        _reads?.ResetCurrent();
        _lastState = state;
        _lastAnswer = null;
        var answer = await run(Reads(ct), ct);
        _lastAnswer = answer;
        return answer;
    }

    /// A hash of the worktree's changed files by content (build output left out, as everywhere), so a second edit to a new file
    /// that git already lists as untracked still counts as a change.
    public async Task<string> StateAsync(CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in (await git.ChangedPathsAsync(worktree, ct)).Order(StringComparer.Ordinal))
        {
            sha.AppendData(System.Text.Encoding.UTF8.GetBytes(path + "\0"));
            var full = Path.Combine(worktree, path);
            try { sha.AppendData(File.Exists(full) ? await File.ReadAllBytesAsync(full, ct) : "\u0001gone"u8.ToArray()); }
            catch (IOException) { sha.AppendData("\u0001unreadable"u8.ToArray()); }
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    public async ValueTask DisposeAsync()
    {
        if (_reads is not null) await _reads.DisposeAsync();
    }
}
