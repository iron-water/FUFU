namespace FuFuCode.Setup.Engine;

public sealed record SetupArguments
{
    public bool Silent { get; init; }
    public bool VerySilent { get; init; }
    public bool Uninstall { get; init; }
    public bool PlainUi { get; init; }
    public bool PreviewMode { get; init; }
    public bool SelfTestHeadless { get; init; }
    public bool NoRestart { get; init; }
    public bool CloseApplications { get; init; }
    public string? InstallDirOverride { get; init; }
    public string? PayloadPath { get; init; }
    public long PayloadOffset { get; init; }
    public long PayloadSize { get; init; }
    public string? AvatarPath { get; init; }
    public string? SelfCleanupDir { get; init; }
    public string? AppVersionOverride { get; init; }
    public string? UninstallStubSourcePath { get; init; }
    public string? RawCommandLine { get; init; }

    public bool IsSilentMode => Silent || VerySilent;

    public static SetupArguments Parse(string[] args)
    {
        var result = new SetupArguments { RawCommandLine = string.Join(' ', args) };
        for (var i = 0; i < args.Length; i++)
        {
            var raw = args[i];
            if (string.IsNullOrWhiteSpace(raw)) continue;

            if (raw.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("/SILENT", StringComparison.OrdinalIgnoreCase))
            {
                result = result with { Silent = true };
                continue;
            }
            if (raw.Equals("--very-silent", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("/VERYSILENT", StringComparison.OrdinalIgnoreCase))
            {
                result = result with { Silent = true, VerySilent = true };
                continue;
            }
            if (raw.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("/UNINSTALL", StringComparison.OrdinalIgnoreCase))
            {
                result = result with { Uninstall = true };
                continue;
            }
            if (raw.Equals("--plain", StringComparison.OrdinalIgnoreCase))
            {
                result = result with { PlainUi = true };
                continue;
            }
            if (raw.Equals("--preview", StringComparison.OrdinalIgnoreCase))
            {
                result = result with { PreviewMode = true };
                continue;
            }
            if (raw.Equals("--selftest-headless", StringComparison.OrdinalIgnoreCase))
            {
                result = result with { SelfTestHeadless = true };
                continue;
            }
            if (raw.Equals("/NORESTART", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("--no-restart", StringComparison.OrdinalIgnoreCase))
            {
                result = result with { NoRestart = true };
                continue;
            }
            if (raw.Equals("/CLOSEAPPLICATIONS", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("--close-applications", StringComparison.OrdinalIgnoreCase))
            {
                result = result with { CloseApplications = true };
                continue;
            }

            if (TryReadKeyValue(args, ref i, "/DIR=", out var dirVal) ||
                TryReadNextValue(args, ref i, "--dir", out dirVal) ||
                TryReadNextValue(args, ref i, "--install-dir", out dirVal))
            {
                result = result with { InstallDirOverride = dirVal.Trim('"') };
                continue;
            }

            if (TryReadNextValue(args, ref i, "--payload", out var payload))
            {
                result = result with { PayloadPath = payload };
                continue;
            }
            if (TryReadNextValue(args, ref i, "--payload-offset", out var offStr) && long.TryParse(offStr, out var off))
            {
                result = result with { PayloadOffset = Math.Max(0, off) };
                continue;
            }
            if (TryReadNextValue(args, ref i, "--payload-size", out var sizeStr) && long.TryParse(sizeStr, out var size))
            {
                result = result with { PayloadSize = Math.Max(0, size) };
                continue;
            }
            if (TryReadNextValue(args, ref i, "--avatar", out var avatar))
            {
                result = result with { AvatarPath = avatar };
                continue;
            }
            if (TryReadNextValue(args, ref i, "--self-cleanup-dir", out var cleanupDir))
            {
                result = result with { SelfCleanupDir = cleanupDir };
                continue;
            }
            if (TryReadNextValue(args, ref i, "--app-version", out var appVer))
            {
                result = result with { AppVersionOverride = appVer };
                continue;
            }
            if (TryReadNextValue(args, ref i, "--uninstall-stub", out var stub))
            {
                result = result with { UninstallStubSourcePath = stub };
                continue;
            }
        }

        return result;
    }

    private static bool TryReadKeyValue(string[] args, ref int i, string prefix, out string value)
    {
        if (args[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = args[i][prefix.Length..];
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool TryReadNextValue(string[] args, ref int i, string flag, out string value)
    {
        if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
        {
            value = args[++i];
            return true;
        }
        if (args[i].StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase))
        {
            value = args[i][(flag.Length + 1)..];
            return true;
        }
        value = string.Empty;
        return false;
    }
}
