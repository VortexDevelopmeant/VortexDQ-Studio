using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;

namespace VortexDQStudio.AccountServer;

/// <summary>A vortexdq.com website account, as the website's API reports it.</summary>
public sealed record SiteAccount(string Id, string Email, string DisplayName);

/// <summary>
/// Accepts the access tokens the VortexDQ website issues to VortexDQ Studio (the app signs in
/// with the website account), so the app and the site share one account. Each token is checked
/// against the website's <c>/users/me</c> and the answer cached briefly; tokens are never stored
/// or logged, only their SHA-256 digests are used as cache keys.
/// </summary>
public sealed class SiteAccounts(HttpClient http, Uri meEndpoint, string? hostHeader, TimeProvider time)
{
    // Short, so a token revoked on the website stops working here within seconds.
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(15);
    // Rejected tokens are remembered briefly so junk tokens cannot make us call the website each time.
    private static readonly TimeSpan Rejected = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, (SiteAccount Account, DateTimeOffset Until)> _cache = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _rejected = new();

    public async Task<SiteAccount?> ResolveAsync(string token, CancellationToken cancellationToken)
    {
        // Website tokens are URL-safe base64 (secrets.token_urlsafe); anything else is not one.
        if (token is not { Length: >= 20 and <= 256 } || !token.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')) return null;
        var key = Secrets.Digest(token);
        var now = time.GetUtcNow();
        if (_cache.TryGetValue(key, out var hit) && hit.Until > now) return hit.Account;
        if (_rejected.TryGetValue(key, out var until) && until > now) return null;
        if (_rejected.Count > 20000)
        {
            foreach (var stale in _rejected.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToList())
                _rejected.TryRemove(stale, out _);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, meEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (!string.IsNullOrEmpty(hostHeader)) request.Headers.Host = hostHeader;
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                _rejected[key] = now + Rejected;
                return null;
            }

            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            var data = root.TryGetProperty("data", out var inner) ? inner : root;
            var id = data.TryGetProperty("id", out var idValue) ? idValue.ToString() : "";
            if (id.Length is 0 or > 64) return null;
            var account = new SiteAccount(
                id,
                data.TryGetProperty("email", out var email) ? email.GetString() ?? "" : "",
                data.TryGetProperty("displayName", out var name) ? name.GetString() ?? "" : "");
            if (_cache.Count > 5000)
            {
                foreach (var stale in _cache.Where(entry => entry.Value.Until <= now).Select(entry => entry.Key).ToList())
                    _cache.TryRemove(stale, out _);
            }

            _cache[key] = (account, now + Fresh);
            return account;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
