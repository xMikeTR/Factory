using Factory.Core;

namespace Factory.Harness.Policy;

/// The file-size ratchet's setting: block by default, 1000 lines. Resolved from the repo's `.factory/policy.yaml`
/// (`quality.fileSize`, `quality.maxFileLines`), else FACTORY_FILE_SIZE_MODE / FACTORY_MAX_FILE_LINES (the
/// setup wizard's), else the defaults. Independent of `quality.mode`: it is a hard rule, not a measurement.
public sealed record FileSizePolicy(QualityMode Mode, int MaxLines)
{
    public const string ModeVariable = "FACTORY_FILE_SIZE_MODE";
    public const string LinesVariable = "FACTORY_MAX_FILE_LINES";
    public static readonly FileSizePolicy Default = new(QualityMode.Block, FileSizeModule.defaultLimit);

    /// A blank or unreadable value falls back; `config set` and `doctor` are where a bad one is refused or named.
    public static FileSizePolicy Resolve(QualityPolicy? file, string? envMode, string? envLines) =>
        new(file?.FileSize ?? ParseMode(envMode) ?? Default.Mode,
            file?.MaxFileLines ?? (int.TryParse(envLines, out var n) && n > 0 ? n : Default.MaxLines));

    public static QualityMode? ParseMode(string? word) => word?.Trim().ToLowerInvariant() switch
    {
        "off" => QualityMode.Off,
        "report" => QualityMode.Report,
        "block" => QualityMode.Block,
        _ => null,
    };

    /// Where the effective value came from, for `doctor`.
    public static string Source(QualityPolicy? file, string? envValue, bool mode) =>
        (mode ? file?.FileSize is not null : file?.MaxFileLines is not null) ? ".factory/policy.yaml"
        : string.IsNullOrWhiteSpace(envValue) ? "default" : "setting";
}
