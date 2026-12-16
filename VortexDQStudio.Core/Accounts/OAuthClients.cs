using System.Reflection;

namespace VortexDQStudio.Accounts;

/// <summary>
/// Application-owned OAuth client IDs. They are public identifiers (no secret is embedded):
/// desktop sign-in uses PKCE with a loopback redirect. The IDs are set once by the publisher at
/// build time (<c>-p:VortexDQGoogleClientId=… -p:VortexDQTwitchClientId=…</c>), so ordinary
/// users never create a Google Cloud project or a Twitch application. A developer override
/// remains available in Advanced Settings.
/// </summary>
public static class OAuthClients
{
    public static string BuiltInGoogleClientId => Metadata("VortexDQ.GoogleClientId");

    public static string BuiltInTwitchClientId => Metadata("VortexDQ.TwitchClientId");

    /// <summary>
    /// The secret of the built-in Google client. Google's "Desktop app" clients require it at the
    /// token endpoint even with PKCE, and Google documents it as not confidential for installed
    /// apps, so it ships in the build (<c>-p:VortexDQGoogleClientSecret=…</c>).
    /// </summary>
    public static string BuiltInGoogleClientSecret => Metadata("VortexDQ.GoogleClientSecret");

    /// <summary>
    /// Adds <c>client_secret</c> to a Google token request when it uses the built-in client ID
    /// (a developer's own client ID is never paired with the built-in secret).
    /// </summary>
    public static Dictionary<string, string> WithGoogleSecret(Dictionary<string, string> form)
    {
        if (form.TryGetValue("client_id", out var clientId)
            && BuiltInGoogleClientSecret.Length > 0
            && string.Equals(clientId, BuiltInGoogleClientId, StringComparison.Ordinal))
        {
            form["client_secret"] = BuiltInGoogleClientSecret;
        }

        return form;
    }

    public static bool HasGoogle(string? developerOverride) => !string.IsNullOrWhiteSpace(developerOverride) || BuiltInGoogleClientId.Length > 0;

    public static bool HasTwitch(string? developerOverride) => !string.IsNullOrWhiteSpace(developerOverride) || BuiltInTwitchClientId.Length > 0;

    public static string Google(string? developerOverride) =>
        Resolve(developerOverride, BuiltInGoogleClientId,
            "Google sign-in is not set up in this build of VortexDQ Studio. The publisher must register an OAuth client for the app "
            + "(see docs/ACCOUNTS.md); developers can enter their own client ID under Advanced Settings.");

    public static string Twitch(string? developerOverride) =>
        Resolve(developerOverride, BuiltInTwitchClientId,
            "Twitch sign-in is not set up in this build of VortexDQ Studio. The publisher must register a Twitch application for the app "
            + "(see docs/ACCOUNTS.md); developers can enter their own client ID under Advanced Settings.");

    /// <summary>The VortexDQ account service this build talks to (<c>-p:VortexDQAccountServiceUrl=…</c>).</summary>
    public static string BuiltInAccountServiceUrl => Metadata("VortexDQ.AccountServiceUrl");

    /// <summary>The account service to use: the Advanced override, else the built-in one; null when neither is set.</summary>
    public static Uri? AccountService(string? developerOverride)
    {
        var value = !string.IsNullOrWhiteSpace(developerOverride) ? developerOverride.Trim() : BuiltInAccountServiceUrl;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
                ? uri
                : null;
    }

    private static string Resolve(string? developerOverride, string builtIn, string missing)
    {
        if (!string.IsNullOrWhiteSpace(developerOverride))
        {
            return developerOverride.Trim();
        }

        return builtIn.Length > 0 ? builtIn : throw new InvalidOperationException(missing);
    }

    private static string Metadata(string key) =>
        typeof(OAuthClients).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == key)?.Value?.Trim() ?? "";
}
