namespace MonitorAndControl.Web;

/// <summary>
/// The dashboard the GameHost service serves while nobody is signed in on the PC. It runs as SYSTEM, so
/// it must never be a way to change PC Time on its own authority: a change needs the remote PIN, and the
/// features that only DeviceMon can carry out (it holds the signed-in account's session) are closed.
/// Everything not listed here is refused, so a new endpoint is closed until someone decides it is safe.
/// </summary>
public static class ServiceModePolicy
{
    public const string UnavailableMessage = "Available when a user is signed in on the PC.";

    /// <summary>Method and path of every API call the service-hosted dashboard answers.</summary>
    public static readonly IReadOnlyList<(string Method, string Path)> AllowedApi =
    [
        ("POST", "/api/auth/login"),
        ("GET", "/api/auth/status"),
        ("POST", "/api/auth/logout"),
        ("GET", "/api/health"),
        ("GET", "/api/live"),
        ("GET", "/api/screen-time"),
        ("POST", "/api/screen-time/remote-policy"),
        ("GET", "/api/limits/protection"),
    ];

    public static bool IsAllowed(string method, string path)
    {
        // The pages and scripts are static files; only the API can act.
        if (!path.StartsWith("/api", StringComparison.OrdinalIgnoreCase)) return true;
        var trimmed = path.Length > 1 ? path.TrimEnd('/') : path;
        foreach (var (allowedMethod, allowedPath) in AllowedApi)
            if (string.Equals(method, allowedMethod, StringComparison.OrdinalIgnoreCase)
                && string.Equals(trimmed, allowedPath, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
