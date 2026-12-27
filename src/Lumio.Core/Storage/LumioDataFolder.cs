namespace Lumio.Core.Storage;

/// <summary>
/// Optional portable data folder (settings, templates, print quota) set by the launcher via
/// <c>LUMIO_DATA_DIR</c>; without it Lumio keeps using its usual per-user AppData folders.
/// </summary>
public static class LumioDataFolder
{
    public const string EnvironmentVariable = "LUMIO_DATA_DIR";

    public static string? PortableRoot
    {
        get
        {
            var value = Environment.GetEnvironmentVariable(EnvironmentVariable);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
    }

    public static string Resolve(string fallbackDirectory, params string[] relativeParts)
    {
        var root = PortableRoot ?? fallbackDirectory;
        return relativeParts.Length == 0 ? root : Path.Combine([root, .. relativeParts]);
    }
}
