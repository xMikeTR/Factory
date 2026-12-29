using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Factory.Harness;
using Factory.Harness.Sandbox;

namespace Factory.S2;

internal sealed record DevSessionValidation(string Name, string Status, long Revision, string? InputHash,
    string HarnessHash, string? ModelRevision, int? DurationMs, int? ExitCode, string? Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelInput)
{
    internal DevSessionValidation AsStale() => this with { Status = "stale", Message = "The session is ending or no longer active." };
}

internal sealed class DevSessionCheckProfile
{
    private const int MaxFiles = 64;
    private const int MaxInputBytes = 4 * 1024 * 1024;
    private const int MaxTotalBytes = 16 * 1024 * 1024;
    private const int MaxProfileBytes = 64 * 1024;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(300);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Dictionary<string, string> EmptyEnvironment = new();

    private sealed record Settings(string? Name, string? Command, string?[]? Inputs, int? TimeoutSeconds,
        string? ModelRevision, JsonElement ModelInput, JsonElement ExitMessages);
    private sealed record Input(string Name, byte[] Bytes);
    private sealed record Sample(string Fingerprint, IReadOnlyList<Input> Files, bool Valid);
    private sealed record Outcome(string Status, int? DurationMs, int? ExitCode, string? Message);

    private readonly Settings _settings;
    private readonly string[] _inputs;
    private readonly Dictionary<int, string> _exitMessages;
    internal DevSessionValidation Initial { get; }

    private DevSessionCheckProfile(Settings settings, string[] inputs, string hash, string? modelInput,
        Dictionary<int, string> exitMessages)
    {
        _settings = settings;
        _inputs = inputs;
        _exitMessages = exitMessages;
        Initial = new(settings.Name!, "pending", 0, null, hash, settings.ModelRevision?.ToLowerInvariant(), null, null, null, modelInput);
    }

    internal static async Task<DevSessionCheckProfile> LoadAsync(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || path == "true")
                throw new ArgumentException("--check-profile requires a path to a JSON file.");
            var fullPath = Path.GetFullPath(path);
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0 ||
                (!OperatingSystem.IsWindows() && await RegularFilesAsync([fullPath], Directory.GetCurrentDirectory(), CancellationToken.None) != "1"))
                throw new ArgumentException("--check-profile requires a regular JSON file.");
            var bytes = ReadBounded(fullPath, MaxProfileBytes);
            var profile = JsonSerializer.Deserialize<Settings>(bytes, Json);
            if (profile is null || string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 120 || profile.Name.Any(char.IsControl) ||
                string.IsNullOrWhiteSpace(profile.Command) || profile.Command.Contains('\0') || profile.Inputs is null || profile.Inputs.Length is < 1 or > MaxFiles ||
                profile.TimeoutSeconds is < 1 or > 600 ||
                profile.ModelRevision is { } model && (model.Length != 64 || !model.All(char.IsAsciiHexDigit)))
                throw new ArgumentException("Invalid check profile name, command, inputs, timeoutSeconds or modelRevision.");

            var inputs = profile.Inputs.Select(ValidateInput).Order(StringComparer.Ordinal).ToArray();
            if (inputs.Distinct(StringComparer.OrdinalIgnoreCase).Count() != inputs.Length)
                throw new ArgumentException("Check profile input paths must be unique.");

            string? modelInput = null;
            if (profile.ModelInput.ValueKind != JsonValueKind.Undefined)
            {
                if (profile.ModelInput.ValueKind != JsonValueKind.String ||
                    profile.ModelInput.GetString() is not { } pathValue || pathValue != pathValue.Trim() ||
                    profile.ModelRevision is not null)
                    throw new ArgumentException("Check profile modelInput requires a path and cannot be combined with modelRevision.");
                modelInput = ValidateInput(pathValue);
                if (!inputs.Contains(modelInput, StringComparer.Ordinal))
                    throw new ArgumentException("Check profile modelInput must exactly match a declared input path.");
            }

            return new(profile, inputs, Hex(SHA256.HashData(bytes)), modelInput, ReadExitMessages(profile.ExitMessages));
        }
        catch (Exception e) when (IsInputError(e) || e is JsonException)
        {
            throw new ArgumentException("Could not read the check profile as bounded JSON.", e);
        }
    }

    private static Dictionary<int, string> ReadExitMessages(JsonElement value)
    {
        var messages = new Dictionary<int, string>();
        if (value.ValueKind == JsonValueKind.Undefined) return messages;
        if (value.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Check profile exitMessages must be an object.");

        foreach (var entry in value.EnumerateObject())
        {
            if (!int.TryParse(entry.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var code) ||
                code is < 0 or > 255 || entry.Name != code.ToString(CultureInfo.InvariantCulture) ||
                entry.Value.ValueKind != JsonValueKind.String || entry.Value.GetString() is not { } message ||
                string.IsNullOrWhiteSpace(message) || message.Length > 240 || message.Any(char.IsControl) ||
                !messages.TryAdd(code, message))
                throw new ArgumentException("Check profile exitMessages need unique decimal keys from 0 to 255 and nonblank messages of at most 240 characters without control characters.");
        }
        return messages;
    }

    private static string ValidateInput(string? input)
    {
        if (string.IsNullOrEmpty(input) || input.Length > 512 || input.Split('/').Any(component =>
                component.Length == 0 || component is "." or ".." || component.EndsWith('.') || component.EndsWith(' ') ||
                component.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                IsWindowsDevice(component) || (OperatingSystem.IsWindows() && component.Contains('~')) ||
                component.Any(c => char.IsControl(c) || "\\:*?\"<>|".Contains(c))))
            throw new ArgumentException("Check profile inputs must be explicit, worktree-relative file paths separated by '/'.");
        return input;
    }

    private static bool IsWindowsDevice(string component)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var name = component.Split('.')[0].TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
                "0123456789¹²³".Contains(name[3]));
    }

    internal async Task MonitorAsync(string worktree, Action<DevSessionValidation> publish, CancellationToken token)
    {
        var current = Initial;
        string? fingerprint = null;
        var observedAt = Stopwatch.GetTimestamp();
        Task<Outcome>? check = null;
        await using var sandbox = new LocalSandbox();
        CancellationTokenSource? active = null;
        try
        {
            using var timer = new PeriodicTimer(PollInterval);
            do
            {
                token.ThrowIfCancellationRequested();
                var checkCompleted = check is { IsCompleted: true };
                var sample = await SampleAsync(worktree, token);
                if (fingerprint != sample.Fingerprint)
                {
                    if (active is not null) await active.CancelAsync();
                    fingerprint = sample.Fingerprint;
                    observedAt = Stopwatch.GetTimestamp();
                    var modelRevision = Initial.ModelRevision;
                    if (sample.Valid && Initial.ModelInput is { } modelInput)
                        modelRevision = Hex(SHA256.HashData(sample.Files.Single(input => input.Name == modelInput).Bytes));
                    current = Initial with
                    {
                        Status = sample.Valid ? "pending" : "could_not_run",
                        Revision = current.Revision + 1,
                        InputHash = sample.Valid ? fingerprint : null,
                        ModelRevision = modelRevision,
                        Message = sample.Valid ? null : "A declared input is missing, invalid, unreadable or too large."
                    };
                    publish(current);
                }

                if (checkCompleted && check is not null)
                {
                    var outcome = await check;
                    var superseded = active!.IsCancellationRequested;
                    active.Dispose();
                    active = null;
                    check = null;
                    if (!superseded)
                    {
                        current = current with { Status = outcome.Status, DurationMs = outcome.DurationMs,
                            ExitCode = outcome.ExitCode, Message = outcome.Message };
                        publish(current);
                    }
                }

                if (sample.Valid && Stopwatch.GetElapsedTime(observedAt) >= PollInterval &&
                    check is null && current.Status == "pending")
                {
                    active = CancellationTokenSource.CreateLinkedTokenSource(token);
                    current = current with { Status = "running" };
                    publish(current);
                    check = RunAsync(sandbox, sample.Files, active.Token);
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (active is not null)
            {
                await active.CancelAsync();
                try { if (check is not null) await check; }
                finally { active.Dispose(); }
            }
        }
    }

    private async Task<Outcome> RunAsync(LocalSandbox sandbox, IReadOnlyList<Input> files, CancellationToken token)
    {
        DirectoryInfo? scratch = null;
        try
        {
            scratch = Directory.CreateTempSubdirectory("factory-dev-check-");
            foreach (var input in files)
            {
                var path = Path.Combine(scratch.FullName, input.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path, input.Bytes, token);
            }

            var result = await LocalSandbox.RunQuietAsync(_settings.Command!, scratch.FullName,
                TimeSpan.FromSeconds(_settings.TimeoutSeconds ?? 30), EmptyEnvironment, token);
            var ms = (int)result.Duration.TotalMilliseconds;
            if (result.TimedOut) return new("could_not_run", ms, null, "The check timed out.");
            var message = _exitMessages.GetValueOrDefault(result.ExitCode)
                ?? (result.Succeeded ? null : "The check exited with a nonzero code.");
            return new(result.Succeeded ? "passed" : "failed", ms, result.ExitCode, message);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new("stale", null, null, "The check was canceled.");
        }
        catch (Exception e) when (IsInputError(e) || e is Win32Exception or InvalidOperationException)
        {
            return new("could_not_run", null, null, "Factory could not prepare or start the check.");
        }
        finally
        {
            try { scratch?.Delete(recursive: true); }
            catch (Exception e) when (IsInputError(e)) { }
        }
    }

    private async Task<Sample> SampleAsync(string root, CancellationToken token)
    {
        var files = new List<Input>();
        var paths = _inputs.Select(input => Path.Combine(root, input)).ToArray();
        // On Unix, FileAttributes does not distinguish regular files from pipes or sockets.
        var regular = OperatingSystem.IsWindows() ? null : await RegularFilesAsync(paths, root, token);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var total = 0;
        for (var index = 0; index < paths.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var name = _inputs[index];
            Append(hash, Encoding.UTF8.GetBytes(name));
            try
            {
                if ((regular is not null && (regular.Length == 0 || regular[index] != '1')) || !IsPlainPath(root, name))
                    throw new IOException("Input is not a regular file.");
                var bytes = ReadBounded(paths[index], Math.Min(MaxInputBytes, MaxTotalBytes - total));
                if (!IsPlainPath(root, name)) throw new IOException("Input changed type during sampling.");
                hash.AppendData(new byte[] { 1 });
                Append(hash, bytes);
                files.Add(new(name, bytes));
                total += bytes.Length;
            }
            catch (Exception e) when (IsInputError(e))
            {
                hash.AppendData(new byte[] { 0 });
            }
        }
        return new(Hex(hash.GetHashAndReset()), files, files.Count == _inputs.Length);
    }

    private static async Task<string> RegularFilesAsync(string[] paths, string root, CancellationToken token)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(ProcessRunner.Shell,
                ["-c", """for file; do if [ -f "$file" ]; then printf 1; else printf 0; fi; done""", "factory-check", .. paths],
                root, TimeSpan.FromSeconds(2), EmptyEnvironment, token, inheritEnvironment: false);
            var flags = result.Output.Trim();
            if (result.Succeeded && flags.Length == paths.Length) return flags;
        }
        catch (Exception e) when (IsInputError(e) || e is InvalidOperationException or Win32Exception) { }
        return "";
    }

    private static bool IsPlainPath(string root, string name)
    {
        var components = name.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var path = root;
        var rootAttributes = File.GetAttributes(root);
        if (!rootAttributes.HasFlag(FileAttributes.Directory) || rootAttributes.HasFlag(FileAttributes.ReparsePoint))
            return false;
        for (var i = 0; i < components.Length; i++)
        {
            path = Path.Combine(path, components[i]);
            var attrs = File.GetAttributes(path);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                attrs.HasFlag(FileAttributes.Directory) != (i < components.Length - 1))
                return false;
        }
        return true;
    }

    private static byte[] ReadBounded(string path, int maximum)
    {
        using var stream = OpenInput(path);
        var length = stream.Length;
        if (length > maximum) throw new IOException("File exceeds the size limit.");
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException("File grew during sampling.");
        return bytes;
    }

    private static FileStream OpenInput(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        // A regular file can turn into a FIFO or a final-component symlink after the preflight.
        // Open nonblocking and without following that component so the check loop stays responsive.
        const int linuxFlags = 0x800 | 0x20000 | 0x80000; // O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC
        const int macFlags = 0x4 | 0x100 | 0x1000000;
        var descriptor = OpenUnix(System.Text.Encoding.UTF8.GetBytes(path + "\0"), OperatingSystem.IsLinux() ? linuxFlags : macFlags);
        if (descriptor < 0) throw new IOException("Could not open the declared file.");
        var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        try { return new FileStream(handle, FileAccess.Read); }
        catch { handle.Dispose(); throw; }
    }

    // The path is passed as NUL-terminated UTF-8 bytes: libc wants bytes, and a byte[] needs no string marshalling.
    [DllImport("libc", EntryPoint = "open", ExactSpelling = true)]
    private static extern int OpenUnix(byte[] path, int flags);

    private static void Append(IncrementalHash hash, byte[] bytes)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    private static bool IsInputError(Exception e) => e is IOException or UnauthorizedAccessException or NotSupportedException;
    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
