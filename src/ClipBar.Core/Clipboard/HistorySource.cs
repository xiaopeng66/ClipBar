namespace ClipBar.Core.Clipboard;

public static class HistorySource
{
    public const string All = "all";
    public const string Unknown = "unknown";

    public static string GetIdentity(string? storedName) => IdentityOfName(NormalizeName(storedName));

    public static string IdentityOfName(string? name)
        => name is null ? Unknown : "app:" + name.ToUpperInvariant();

    /// <summary>Accepts process names and legacy executable paths, preserving dotted names.</summary>
    public static string? NormalizeName(string? storedName)
    {
        if (string.IsNullOrWhiteSpace(storedName)) return null;

        var name = Path.GetFileName(storedName.Trim().TrimEnd('\\', '/').Replace('\\', '/'));
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }
}
