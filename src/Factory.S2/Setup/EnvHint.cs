namespace Factory.S2.Setup;

/// How to set a secret in the person's shell: `export` on Linux and macOS, PowerShell on Windows. Secrets are never written to the config file.
public static class EnvHint
{
    public static string Set(string name, string value, bool windows) => windows
        ? $"$env:{name} = \"{value}\"   (this window; to keep it for new windows: [Environment]::SetEnvironmentVariable(\"{name}\", \"{value}\", \"User\"))"
        : $"export {name}={value}";
}
