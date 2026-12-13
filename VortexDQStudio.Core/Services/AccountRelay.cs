namespace VortexDQStudio.Services;

/// <summary>A relay token and what it is valid for.</summary>
public sealed record RelayCredential(string Token, DateTimeOffset ExpiresAt, string Room, string ClientId);

/// <summary>
/// The relay that runs inside the VortexDQ account service: studios get tokens with their
/// account, guests with the host's invite, so nobody has to ask an administrator for a token.
/// </summary>
public static class AccountRelay
{
    /// <summary>The relay of an account service: <c>https://host/</c> → <c>wss://host/relay</c> (<c>ws</c> for a local test server).</summary>
    public static Uri EndpointFor(Uri accountService)
    {
        var builder = new UriBuilder(accountService)
        {
            Scheme = accountService.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
            Path = accountService.AbsolutePath.TrimEnd('/') + "/relay",
            Query = "",
            Fragment = "",
        };
        if (accountService.IsDefaultPort)
        {
            builder.Port = -1;
        }

        return RelayControlClient.ValidateEndpoint(builder.Uri.AbsoluteUri);
    }

    /// <summary>The account service behind a relay endpoint: <c>wss://host/relay</c> → <c>https://host/</c>.</summary>
    public static Uri ServiceFor(Uri relayEndpoint)
    {
        var path = relayEndpoint.AbsolutePath;
        var builder = new UriBuilder(relayEndpoint)
        {
            Scheme = relayEndpoint.Scheme == "wss" ? Uri.UriSchemeHttps : Uri.UriSchemeHttp,
            Path = path[..^"relay".Length],
            Query = "",
            Fragment = "",
        };
        if (relayEndpoint.IsDefaultPort)
        {
            builder.Port = -1;
        }

        return builder.Uri;
    }
}

/// <summary>
/// Keeps a relay token current for one connection: fetched before connecting and renewed in the
/// background a few minutes before it expires. The relay client reads <see cref="Current"/>
/// whenever it needs a token (to reconnect, or to hand the relay a renewed one).
/// </summary>
public sealed class RelayTokenSource : IDisposable
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);
    private readonly Func<CancellationToken, Task<RelayCredential>> _fetch;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _lifetime = new();
    private RelayCredential? _current;

    public RelayTokenSource(Func<CancellationToken, Task<RelayCredential>> fetch, TimeProvider? time = null)
    {
        _fetch = fetch;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>A renewal failed (the reason is meant for the user); the current token stays in use until it expires.</summary>
    public event Action<string>? RenewalFailed;

    public RelayCredential? Credential => Volatile.Read(ref _current);

    public string? Current => Credential?.Token;

    public async Task<RelayCredential> StartAsync(CancellationToken cancellationToken = default)
    {
        var credential = await _fetch(cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _current, credential);
        _ = RenewAsync(_lifetime.Token);
        return credential;
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private async Task RenewAsync(CancellationToken cancellation)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var current = Credential!;
                var wait = current.ExpiresAt - _time.GetUtcNow() - RenewBefore;
                await Task.Delay(wait > RetryAfter ? wait : RetryAfter, _time, cancellation).ConfigureAwait(false);
                try
                {
                    var renewed = await _fetch(cancellation).ConfigureAwait(false);
                    if (renewed.ExpiresAt <= current.ExpiresAt)
                    {
                        // The service cannot extend it (a guest whose invite session ends): stop asking.
                        return;
                    }

                    Volatile.Write(ref _current, renewed);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellation.IsCancellationRequested)
                {
                    RenewalFailed?.Invoke(exception.Message);
                    if (current.ExpiresAt <= _time.GetUtcNow())
                    {
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
