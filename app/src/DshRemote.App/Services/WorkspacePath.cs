namespace DshRemote.App.Services;

/// <summary>
/// Path identity used by the phone-side labels and by "new session" target matching. The desktop reports
/// Windows paths (and sometimes forward slashes); separators and a trailing slash are not identity, and the
/// comparison is case-insensitive like the host's own workspace lookup.
/// </summary>
internal static class WorkspacePath
{
    public static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var normalized = path!.Trim().Replace('/', '\\').TrimEnd('\\');
        return normalized.Length == 0 ? "\\" : normalized;
    }

    public static bool Same(string? left, string? right) =>
        string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
}
