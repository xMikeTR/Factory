using System.Text.Json;

namespace Factory.S2;

/// `.factory/runs/<id>/stop-request.json`: what `factory-s2 stop` asks a running run to do. A plain file, not a signal, so it works the
/// same on every OS and when the run is in another terminal. The run polls for it; it deletes the file when it starts and when it ends.
///
///     {"action": "cancel" | "pause", "at": "<UTC time>", "by": "factory-s2 stop"}
public static class StopRequest
{
    public const string FileName = "stop-request.json";
    public const string Cancel = "cancel";
    public const string Pause = "pause";

    public static string PathIn(string runDir) => Path.Combine(runDir, FileName);

    /// Writes the request atomically. A cancel is never downgraded to a pause.
    public static void Write(string runDir, string action)
    {
        Directory.CreateDirectory(runDir);
        if (action == Pause && Read(runDir) == Cancel) return;
        var tmp = PathIn(runDir) + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new { action, at = DateTimeOffset.UtcNow, by = "factory-s2 stop" }) + "\n");
        File.Move(tmp, PathIn(runDir), overwrite: true);
    }

    /// "cancel", "pause", or null (no file, or one this version cannot read).
    public static string? Read(string runDir)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(PathIn(runDir)));
            var action = doc.RootElement.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            return action is Cancel or Pause ? action : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    public static bool PauseRequested(string runDir) => Read(runDir) == Pause;

    public static void Clear(string runDir)
    {
        try { File.Delete(PathIn(runDir)); File.Delete(PathIn(runDir) + ".tmp"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a leftover request is cleared by the next start */ }
    }
}
