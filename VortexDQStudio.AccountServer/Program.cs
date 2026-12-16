using System.Net.Mail;
using System.Threading.RateLimiting;
using VortexDQStudio.AccountServer;

// VortexDQ account service. Configure with environment variables or appsettings (see docs/ACCOUNTS.md):
//   Accounts__DatabasePath, Accounts__SigningKey (base64, >= 32 bytes), Accounts__Issuer,
//   Accounts__Email__Mode (smtp|outbox), Accounts__Smtp__Host/Port/From/User/Password,
//   Accounts__Google__ClientId/ClientSecret/PublicBaseUrl (optional: enables Google sign-in),
//   Accounts__TrustForwardedHeaders=true behind a reverse proxy on the same machine.
// It also runs the VortexDQ relay (WebSocket at /relay) for signed-in studios and their invited guests.
var builder = WebApplication.CreateBuilder(args);
var settings = builder.Configuration.GetSection("Accounts");
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(_ =>
{
    var path = settings["DatabasePath"] ?? Path.Combine(AppContext.BaseDirectory, "accounts.sqlite3");
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
    return new AccountStore(path);
});
builder.Services.AddSingleton(services =>
{
    var key = settings["SigningKey"];
    if (string.IsNullOrWhiteSpace(key))
    {
        throw new InvalidOperationException("Accounts:SigningKey must be set to a base64 key of at least 32 bytes.");
    }

    return new AccessTokens(Convert.FromBase64String(key), settings["Issuer"] ?? "vortexdq-accounts", services.GetRequiredService<TimeProvider>());
});
builder.Services.AddSingleton(services => new RelayTokens(
    Convert.FromBase64String(settings["SigningKey"] ?? throw new InvalidOperationException("Accounts:SigningKey must be set to a base64 key of at least 32 bytes.")),
    settings["Issuer"] ?? "vortexdq-accounts",
    services.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<RelayHub>();
builder.Services.AddSingleton(services => new MediaTokens(
    Convert.FromBase64String(settings["SigningKey"] ?? throw new InvalidOperationException("Accounts:SigningKey must be set to a base64 key of at least 32 bytes.")),
    services.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton(new MediaServerOptions(
    settings["Media:SrtHost"] ?? "srt.vortexdq.com",
    int.TryParse(settings["Media:SrtPort"], out var srtPort) ? srtPort : 8890));
builder.Services.AddSingleton<IEmailSender>(services =>
{
    if ((settings["Email:Mode"] ?? "smtp") == "outbox")
    {
        if (!services.GetRequiredService<IHostEnvironment>().IsDevelopment() && settings["Email:AllowOutbox"] != "true")
        {
            throw new InvalidOperationException("The email outbox is for development only. Configure SMTP for production.");
        }

        return new OutboxEmailSender(settings["Email:OutboxPath"] ?? Path.Combine(AppContext.BaseDirectory, "outbox"));
    }

    return new SmtpEmailSender(
        settings["Smtp:Host"] ?? throw new InvalidOperationException("Accounts:Smtp:Host is required."),
        int.TryParse(settings["Smtp:Port"], out var port) ? port : 587,
        settings["Smtp:From"] ?? throw new InvalidOperationException("Accounts:Smtp:From is required."),
        settings["Smtp:User"],
        settings["Smtp:Password"],
        // Plain SMTP is only allowed to a mail server on this machine (e.g. local exim on 127.0.0.1:25).
        settings["Smtp:EnableSsl"] != "false" || settings["Smtp:Host"] is not ("127.0.0.1" or "::1" or "localhost"));
});
builder.Services.AddHttpClient("google");
builder.Services.AddHttpClient("site", client => client.Timeout = TimeSpan.FromSeconds(8));
// One account: the app signs in with the vortexdq.com website account; its access tokens are
// accepted here (Accounts:Site:MeEndpoint is the website API's /users/me).
builder.Services.AddSingleton(services => settings["Site:MeEndpoint"] is { Length: > 0 } me
    ? new SiteAccounts(services.GetRequiredService<IHttpClientFactory>().CreateClient("site"), new Uri(me), settings["Site:HostHeader"], services.GetRequiredService<TimeProvider>())
    : null!);
builder.Services.AddSingleton(services =>
{
    var clientId = settings["Google:ClientId"];
    var secret = settings["Google:ClientSecret"];
    var publicBase = settings["Google:PublicBaseUrl"];
    if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(publicBase))
    {
        return new GoogleProvider(null);
    }

    return new GoogleProvider(new GoogleSignIn(
        new GoogleOptions(clientId, secret, publicBase,
            settings["Google:AuthorizationEndpoint"] ?? "https://accounts.google.com/o/oauth2/v2/auth",
            settings["Google:TokenEndpoint"] ?? "https://oauth2.googleapis.com/token",
            settings["Google:JwksUri"] ?? "https://www.googleapis.com/oauth2/v3/certs"),
        services.GetRequiredService<IHttpClientFactory>().CreateClient("google"),
        services.GetRequiredService<TimeProvider>()));
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = int.TryParse(settings["RateLimitPerMinute"], out var limit) ? limit : 20,
            Window = TimeSpan.FromMinutes(1),
        }));
    options.AddPolicy("speedtest", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 6, Window = TimeSpan.FromMinutes(1) }));
    options.AddPolicy("relay", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = int.TryParse(settings["RelayRateLimitPerMinute"], out var limit) ? limit : 60,
            Window = TimeSpan.FromMinutes(1),
        }));
});

var app = builder.Build();
if (settings["TrustForwardedHeaders"] == "true")
{
    // Behind a reverse proxy on this machine (nginx): use the client address it forwards, so
    // rate limits apply per client rather than to the proxy. Only loopback proxies are trusted.
    app.UseForwardedHeaders(new ForwardedHeadersOptions
    {
        ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
            | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
    });
}

app.UseRateLimiter();

// With website accounts enabled (Accounts:LocalAccounts=false), this service creates no accounts
// of its own: sign-up, passwords and sign-in all happen on vortexdq.com.
if (settings["LocalAccounts"] == "false")
{
    string[] localOnly = ["/v1/accounts", "/v1/sessions", "/v1/password", "/v1/oauth", "/signin"];
    app.Use(async (context, next) =>
    {
        var path = context.Request.Path.Value ?? "";
        if (localOnly.Any(prefix => path.Equals(prefix, StringComparison.OrdinalIgnoreCase) || path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)))
        {
            context.Response.StatusCode = StatusCodes.Status410Gone;
            await context.Response.WriteAsJsonAsync(new ErrorResponse("use_vortexdq_account",
                "VortexDQ Studio uses your vortexdq.com account. Sign in or create it at https://vortexdq.com/signin."));
            return;
        }

        await next();
    });
}
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
var verificationLifetime = TimeSpan.FromMinutes(30);
var refreshLifetime = TimeSpan.FromDays(30);

// Verified with a throwaway hash when the email is unknown, so sign-in takes the same time either way.
var unknownUserHash = PasswordHasher.Hash(Secrets.NewToken());

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

// Upload speed test for VortexDQ Studio's "match quality to my upload". The app times the upload
// itself (that includes the whole path from the creator's PC); the server only reads and discards.
app.MapPost("/v1/speedtest", async (HttpContext context) =>
{
    var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 40L << 20;
    var buffer = new byte[81920];
    long total = 0;
    var started = System.Diagnostics.Stopwatch.GetTimestamp();
    int read;
    while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
    {
        total += read;
    }

    return Results.Ok(new { bytes = total, milliseconds = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds });
}).RequireRateLimiting("speedtest").DisableAntiforgery();

app.MapGet("/v1/capabilities", (GoogleProvider google) => Results.Ok(new CapabilitiesResponse(google.SignIn is not null, Relay: true)));

// The relay. Studios connect with a token from /v1/relay/token; guests with one from
// /v1/relay/guest-token, which needs the host's invite instead of an account.
app.Map("/relay", (HttpContext context, RelayHub hub) => hub.HandleAsync(context)).RequireRateLimiting("relay");

app.MapPost("/v1/relay/token", async (RelayTokenRequest request, HttpRequest http, AccountStore store, AccessTokens tokens, RelayTokens relay, TimeProvider time) =>
{
    if (await Authenticate(http, store, tokens) is not { } user) return Problem(401, "unauthorized", "Sign in again.");
    var clientId = (request.ClientId ?? "").Trim();
    if (!RelayTokens.IsClientId(clientId)) return Problem(400, "invalid_client_id", "The client ID must contain 1–128 letters, numbers, dots, colons, dashes or underscores.");
    if (!store.ClaimRelayClient(clientId, user.Id, time.GetUtcNow()))
    {
        return Problem(409, "client_id_taken", "This studio client ID is registered to another VortexDQ account. Create a new client ID under Remote Sessions.");
    }

    var room = RelayTokens.RoomFor(user.Id);
    var (token, expires) = relay.Issue(clientId, room, "host");
    return Results.Ok(new RelayTokenResponse(token, expires, room, clientId));
}).RequireRateLimiting("relay");

// Registers an invite so a guest can get a relay token with it. Only the invite code's
// SHA-256 digest is sent and stored; the code itself stays between the host and the guest.
app.MapPost("/v1/relay/passes", async (RelayPassRequest request, HttpRequest http, AccountStore store, AccessTokens tokens, TimeProvider time) =>
{
    if (await Authenticate(http, store, tokens) is not { } user) return Problem(401, "unauthorized", "Sign in again.");
    var clientId = (request.ClientId ?? "").Trim();
    var digest = (request.CodeDigest ?? "").Trim().ToUpperInvariant();
    var now = time.GetUtcNow();
    if (!RelayTokens.IsClientId(clientId) || digest.Length != 64 || !digest.All(Uri.IsHexDigit))
    {
        return Problem(400, "invalid_pass", "The invite could not be registered.");
    }

    if (request.ExpiresAt is not { } expires || expires <= now || expires > now.AddHours(24).AddMinutes(1))
    {
        return Problem(400, "invalid_expiry", "Invites must expire within 24 hours.");
    }

    if (!store.ClaimRelayClient(clientId, user.Id, now))
    {
        return Problem(409, "client_id_taken", "This studio client ID is registered to another VortexDQ account.");
    }

    store.SaveRelayPass(digest, user.Id, RelayTokens.RoomFor(user.Id), clientId, expires, now);
    return Results.NoContent();
}).RequireRateLimiting("relay");

app.MapPost("/v1/relay/passes/revoke", async (RelayPassRequest request, HttpRequest http, AccountStore store, AccessTokens tokens) =>
{
    if (await Authenticate(http, store, tokens) is not { } user) return Problem(401, "unauthorized", "Sign in again.");
    store.RevokeRelayPass((request.CodeDigest ?? "").Trim().ToUpperInvariant(), user.Id);
    return Results.NoContent();
}).RequireRateLimiting("relay");

app.MapPost("/v1/relay/guest-token", (GuestTokenRequest request, AccountStore store, RelayTokens relay, TimeProvider time) =>
{
    var clientId = (request.ClientId ?? "").Trim();
    var code = (request.Code ?? "").Trim();
    if (!RelayTokens.IsClientId(clientId) || code.Length != 43)
    {
        return Problem(400, "invalid_invite", "Paste the complete invite from the host.");
    }

    // A studio's own client ID cannot be used to join as a guest (it would speak as that studio).
    if (store.IsRelayClientClaimed(clientId))
    {
        return Problem(409, "client_id_taken", "This client ID belongs to a studio. Join from the guest's own client ID.");
    }

    var pass = store.RedeemRelayPass(code, clientId, time.GetUtcNow());
    if (pass is null || pass.HostClientId == clientId)
    {
        return Problem(404, "invite_invalid", "This invite has expired, was revoked or was already used by another guest. Ask the host for a new one.");
    }

    var (token, expires) = relay.Issue(clientId, pass.Room, "guest", pass.SessionEndsAt);
    return Results.Ok(new RelayTokenResponse(token, expires, pass.Room, clientId));
}).RequireRateLimiting("auth");

// Registration. The password chosen here only becomes usable once someone who can read the
// mailbox enters the emailed code together with that same password (see /verify), so
// registering someone else's address in advance cannot be used to take the account later.
app.MapPost("/v1/accounts", async (RegisterRequest request, AccountStore store, IEmailSender email, TimeProvider time, CancellationToken token) =>
{
    var address = (request.Email ?? "").Trim();
    if (Validation.Email(address) is { } emailError) return Problem(400, "invalid_email", emailError);
    if (Validation.Password(request.Password) is { } passwordError) return Problem(400, "weak_password", passwordError);
    var name = (request.DisplayName ?? "").Trim();
    if (name.Length is < 1 or > 64) return Problem(400, "invalid_name", "Choose a display name of 1–64 characters.");
    var existing = store.FindByEmail(address);
    if (existing is { EmailVerified: true })
    {
        return Problem(409, "account_exists", "An account with this email already exists. Sign in or reset your password.");
    }

    var user = existing ?? store.Create(address, name, PasswordHasher.Hash(request.Password!), false, null, time.GetUtcNow());
    if (existing is not null)
    {
        store.SetPassword(user.Id, PasswordHasher.Hash(request.Password!));
    }

    await SendCodeAsync(store, email, user, "verify", "Verify your VortexDQ email", time, verificationLifetime, token);
    return Results.Json(new StatusResponse("verification_sent"), statusCode: StatusCodes.Status202Accepted);
}).RequireRateLimiting("auth");

app.MapPost("/v1/accounts/verify", (VerifyRequest request, AccountStore store, AccessTokens tokens, TimeProvider time) =>
{
    var user = store.FindByEmail((request.Email ?? "").Trim());
    if (user?.PasswordHash is null || user.EmailVerified)
    {
        return Problem(400, "invalid_code", "That code is wrong or has expired. Request a new one.");
    }

    if (!PasswordHasher.Verify(request.Password ?? "", user.PasswordHash))
    {
        return Problem(400, "password_mismatch", "Enter the password you chose when creating the account.");
    }

    if (!store.ConsumeCode(user.Id, "verify", (request.Code ?? "").Trim(), time.GetUtcNow()))
    {
        return Problem(400, "invalid_code", "That code is wrong or has expired. Request a new one.");
    }

    store.MarkVerified(user.Id);
    return Results.Ok(IssueSession(store.FindById(user.Id)!, store, tokens, time, refreshLifetime));
}).RequireRateLimiting("auth");

app.MapPost("/v1/accounts/resend", async (EmailRequest request, AccountStore store, IEmailSender email, TimeProvider time, CancellationToken token) =>
{
    if (store.FindByEmail((request.Email ?? "").Trim()) is { EmailVerified: false, PasswordHash: not null } user)
    {
        await SendCodeAsync(store, email, user, "verify", "Verify your VortexDQ email", time, verificationLifetime, token);
    }

    return Results.Json(new StatusResponse("sent_if_pending"), statusCode: StatusCodes.Status202Accepted);
}).RequireRateLimiting("auth");

app.MapPost("/v1/sessions", (SignInRequest request, AccountStore store, AccessTokens tokens, TimeProvider time) =>
{
    var user = store.FindByEmail((request.Email ?? "").Trim());
    var passwordMatches = PasswordHasher.Verify(request.Password ?? "", user?.PasswordHash ?? unknownUserHash);
    if (user?.PasswordHash is null || !passwordMatches)
    {
        return Problem(401, "invalid_credentials", "Email or password is incorrect.");
    }

    if (!user.EmailVerified)
    {
        return Problem(403, "email_not_verified", "Verify your email first. Enter the code we sent you.");
    }

    return Results.Ok(IssueSession(user, store, tokens, time, refreshLifetime));
}).RequireRateLimiting("auth");

app.MapPost("/v1/sessions/refresh", (RefreshRequest request, AccountStore store, AccessTokens tokens, TimeProvider time) =>
{
    var userId = store.ConsumeRefreshToken(request.RefreshToken ?? "", time.GetUtcNow());
    var user = userId is null ? null : store.FindById(userId);
    return user is null
        ? Problem(401, "session_expired", "Your session has ended. Sign in again.")
        : Results.Ok(IssueSession(user, store, tokens, time, refreshLifetime));
}).RequireRateLimiting("auth");

app.MapPost("/v1/sessions/revoke", (RefreshRequest request, AccountStore store) =>
{
    store.RevokeRefreshToken(request.RefreshToken ?? "");
    return Results.NoContent();
});

app.MapPost("/v1/sessions/revoke-all", async (HttpRequest http, AccountStore store, AccessTokens tokens) =>
{
    if (await Authenticate(http, store, tokens) is not { } user) return Problem(401, "unauthorized", "Sign in again.");
    store.RevokeAllSessions(user.Id);
    return Results.NoContent();
}).RequireRateLimiting("relay");

app.MapPost("/v1/password/forgot", async (EmailRequest request, AccountStore store, IEmailSender email, TimeProvider time, CancellationToken token) =>
{
    if (store.FindByEmail((request.Email ?? "").Trim()) is { } user)
    {
        await SendCodeAsync(store, email, user, "reset", "Reset your VortexDQ password", time, TimeSpan.FromMinutes(15), token);
    }

    // Same answer either way: this endpoint must not reveal which emails have accounts.
    return Results.Json(new StatusResponse("sent_if_account_exists"), statusCode: StatusCodes.Status202Accepted);
}).RequireRateLimiting("auth");

app.MapPost("/v1/password/reset", (ResetRequest request, AccountStore store, TimeProvider time) =>
{
    if (Validation.Password(request.NewPassword) is { } passwordError) return Problem(400, "weak_password", passwordError);
    var user = store.FindByEmail((request.Email ?? "").Trim());
    if (user is null || !store.ConsumeCode(user.Id, "reset", (request.Code ?? "").Trim(), time.GetUtcNow()))
    {
        return Problem(400, "invalid_code", "That code is wrong or has expired. Request a new one.");
    }

    store.SetPassword(user.Id, PasswordHasher.Hash(request.NewPassword!));
    store.MarkVerified(user.Id);
    store.RevokeAllSessions(user.Id);
    return Results.Ok(new StatusResponse("password_changed"));
}).RequireRateLimiting("auth");

app.MapGet("/v1/me", async (HttpRequest http, AccountStore store, AccessTokens tokens) =>
    await Authenticate(http, store, tokens) is { } user ? Results.Ok(UserView(user)) : Problem(401, "unauthorized", "Sign in again.")).RequireRateLimiting("relay");

// Google sign-in runs on the server, which holds the client secret. The app opens this URL in the
// browser with a loopback redirect and a PKCE challenge; only the app that holds the verifier can
// turn the resulting one-time code into a session.
app.MapGet("/v1/oauth/google/start", (string? redirect_uri, string? code_challenge, string? code_challenge_method, GoogleProvider google, AccountStore store, TimeProvider time) =>
{
    if (google.SignIn is null) return Problem(503, "google_disabled", "Google sign-in is not configured on this server.");
    if (!Uri.TryCreate(redirect_uri, UriKind.Absolute, out var redirect)
        || redirect.Scheme != Uri.UriSchemeHttp || !redirect.IsLoopback
        || redirect.Query.Length > 0 || redirect.Fragment.Length > 0)
    {
        return Problem(400, "invalid_redirect", "Sign-in can only return to this computer.");
    }

    if (code_challenge_method is not (null or "S256") || code_challenge is not { Length: >= 43 and <= 128 })
    {
        return Problem(400, "invalid_challenge", "A PKCE S256 code challenge is required.");
    }

    var state = Secrets.NewToken();
    store.SaveOAuthState(state, code_challenge, redirect.AbsoluteUri, time.GetUtcNow().AddMinutes(10));
    return Results.Redirect(google.SignIn.AuthorizationUrl(state));
});

app.MapGet("/v1/oauth/google/callback", async (string? code, string? state, string? error, GoogleProvider google, AccountStore store, TimeProvider time, ILogger<Program> logger, CancellationToken token) =>
{
    var pending = state is null ? null : store.ConsumeOAuthState(state, time.GetUtcNow());
    if (google.SignIn is null || pending is null)
    {
        return Results.Content("This sign-in link has expired. Start again from VortexDQ Studio.", "text/plain", statusCode: 400);
    }

    var appRedirect = pending.Value.AppRedirect;
    if (error is not null || code is null) return Results.Redirect($"{appRedirect}?error=access_denied");
    try
    {
        var identity = await google.SignIn.ExchangeAsync(code, token);
        if (!identity.EmailVerified) return Results.Redirect($"{appRedirect}?error=email_not_verified");
        var user = store.FindByGoogleSubject(identity.Subject) ?? store.FindByEmail(identity.Email);
        if (user is null)
        {
            var name = string.IsNullOrWhiteSpace(identity.Name) ? identity.Email.Split('@')[0] : identity.Name.Trim();
            user = store.Create(identity.Email, name.Length > 64 ? name[..64] : name, null, true, identity.Subject, time.GetUtcNow());
        }
        else if (user.GoogleSubject is null)
        {
            store.LinkGoogle(user.Id, identity.Subject);
        }
        else if (user.GoogleSubject != identity.Subject)
        {
            return Results.Redirect($"{appRedirect}?error=account_conflict");
        }

        var exchange = Secrets.NewToken();
        store.SaveExchangeCode(exchange, user.Id, pending.Value.CodeChallenge, time.GetUtcNow().AddMinutes(2));
        return Results.Redirect($"{appRedirect}?code={Uri.EscapeDataString(exchange)}");
    }
    catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or System.Text.Json.JsonException or KeyNotFoundException)
    {
        logger.LogWarning("Google sign-in failed: {Reason}", exception.Message);
        return Results.Redirect($"{appRedirect}?error=google_failed");
    }
});

// Website sign-in for VortexDQ Studio (see WebSignIn): the password is checked here, on the
// server; the app only ever receives a one-time code bound to its PKCE verifier.
app.MapGet("/signin", (string? redirect_uri, string? code_challenge, string? code_challenge_method, string? state) =>
{
    if (WebSignIn.ValidateAppRequest(redirect_uri, code_challenge, code_challenge_method, state) is { } problem)
    {
        return WebSignIn.Message(problem, 400);
    }

    return WebSignIn.Page(new WebSignIn.SignInForm(redirect_uri!, code_challenge!, state!), googleAvailable: false);
});

app.MapPost("/signin", async (HttpRequest http, AccountStore store, TimeProvider time) =>
{
    var form = await http.ReadFormAsync();
    string? Field(string name) => form.TryGetValue(name, out var value) ? value.ToString() : null;
    var redirectUri = Field("redirect_uri");
    var challenge = Field("code_challenge");
    var state = Field("state");
    if (WebSignIn.ValidateAppRequest(redirectUri, challenge, "S256", state) is { } problem)
    {
        return WebSignIn.Message(problem, 400);
    }

    var email = (Field("email") ?? "").Trim();
    var user = store.FindByEmail(email);
    var passwordMatches = PasswordHasher.Verify(Field("password") ?? "", user?.PasswordHash ?? unknownUserHash);
    string? error = user?.PasswordHash is null || !passwordMatches
        ? "Email or password is incorrect."
        : !user.EmailVerified
            ? "Verify your email first: create the account in VortexDQ Studio and enter the emailed code."
            : null;
    if (error is not null)
    {
        return WebSignIn.Page(new WebSignIn.SignInForm(redirectUri!, challenge!, state!, email, error), googleAvailable: false, status: 401);
    }

    var exchange = Secrets.NewToken();
    store.SaveExchangeCode(exchange, user!.Id, challenge!, time.GetUtcNow().AddMinutes(2));
    return Results.Redirect(WebSignIn.RedirectWithCode(redirectUri!, exchange, state!));
}).RequireRateLimiting("auth").DisableAntiforgery();

// Media credentials for the SRT server. A signed-in studio mints tokens only for streams in
// its own room: publish tokens it hands to approved guests over the relay, read tokens for
// itself. MediaMTX verifies them through /v1/media/auth.
app.MapPost("/v1/media/credentials", async (MediaCredentialsRequest request, HttpRequest http, AccountStore store, AccessTokens tokens, MediaTokens media, MediaServerOptions server, TimeProvider time) =>
{
    if (await Authenticate(http, store, tokens) is not { } user) return Problem(401, "unauthorized", "Sign in again.");
    var room = RelayTokens.RoomFor(user.Id);
    var streams = request.Streams ?? [];
    if (streams.Count is 0 or > 16) return Problem(400, "invalid_streams", "Ask for 1–16 streams.");
    var lifetime = TimeSpan.FromHours(12);
    var issued = new List<MediaCredential>();
    foreach (var stream in streams)
    {
        var name = (stream.Name ?? "").Trim();
        if (!name.StartsWith(room + "-", StringComparison.Ordinal))
        {
            name = $"{room}-{name}"; // Clients may name streams relative to their room.
        }

        if (!MediaTokens.IsValidStream(name))
        {
            return Problem(403, "stream_not_in_room", "Streams must be named after your studio's room.");
        }

        if (stream.Action is not ("publish" or "read"))
        {
            return Problem(400, "invalid_action", "Action must be publish or read.");
        }

        issued.Add(new MediaCredential(name, stream.Action, media.Issue(name, stream.Action, lifetime), time.GetUtcNow().Add(lifetime)));
    }

    return Results.Ok(new MediaCredentialsResponse(server.SrtHost, server.SrtPort, room, issued));
}).RequireRateLimiting("relay");

// MediaMTX HTTP authentication hook (authMethod: http, authHTTPAddress: this URL). SRT stream IDs
// look like "publish:<path>:any:<token>", so the token arrives as the password.
app.MapPost("/v1/media/auth", (MediaMtxAuthRequest request, MediaTokens media) =>
{
    var action = request.Action is "playback" ? "read" : request.Action;
    var token = !string.IsNullOrEmpty(request.Password) ? request.Password : request.Token;
    return media.Validate(token, request.Path, action) ? Results.Ok() : Results.StatusCode(401);
});

app.MapPost("/v1/sessions/exchange", (ExchangeRequest request, AccountStore store, AccessTokens tokens, TimeProvider time) =>
{
    var userId = store.ConsumeExchangeCode(request.Code ?? "", request.CodeVerifier ?? "", time.GetUtcNow());
    var user = userId is null ? null : store.FindById(userId);
    return user is null
        ? Problem(400, "invalid_code", "The sign-in could not be completed. Try again.")
        : Results.Ok(IssueSession(user, store, tokens, time, refreshLifetime));
}).RequireRateLimiting("auth");

app.Run();

static async Task<UserRecord?> Authenticate(HttpRequest http, AccountStore store, AccessTokens tokens)
{
    var header = http.Headers.Authorization.ToString();
    if (!header.StartsWith("Bearer ", StringComparison.Ordinal)) return null;
    var bearer = header["Bearer ".Length..].Trim();
    if (tokens.Validate(bearer) is { } userId) return store.FindById(userId);
    var site = http.HttpContext.RequestServices.GetService<SiteAccounts>();
    if (site is null) return null;
    var account = await site.ResolveAsync(bearer, http.HttpContext.RequestAborted);
    return account is null ? null : store.LinkSiteAccount(account.Id, account.Email, account.DisplayName, DateTimeOffset.UtcNow);
}

static async Task SendCodeAsync(AccountStore store, IEmailSender email, UserRecord user, string purpose, string subject, TimeProvider time, TimeSpan lifetime, CancellationToken token)
{
    var code = Secrets.NewCode();
    store.SaveCode(user.Id, purpose, code, time.GetUtcNow() + lifetime);
    await email.SendAsync(user.Email, subject,
        $"Hello {user.DisplayName},\n\nYour VortexDQ code is {code}. It expires in {lifetime.TotalMinutes:0} minutes.\n\nIf you did not ask for it, you can ignore this email.", token);
}

static SessionResponse IssueSession(UserRecord user, AccountStore store, AccessTokens tokens, TimeProvider time, TimeSpan refreshLifetime)
{
    var (access, expires) = tokens.Issue(user.Id, user.Email);
    var refresh = Secrets.NewToken();
    store.SaveRefreshToken(refresh, user.Id, time.GetUtcNow() + refreshLifetime);
    return new SessionResponse(access, expires, refresh, UserView(user));
}

static UserResponse UserView(UserRecord user) => new(user.Id, user.Email, user.DisplayName, user.EmailVerified, user.GoogleSubject is not null, user.PasswordHash is not null);

static IResult Problem(int status, string code, string message) => Results.Json(new ErrorResponse(code, message), statusCode: status);

public sealed record RegisterRequest(string? Email, string? Password, string? DisplayName);
public sealed record VerifyRequest(string? Email, string? Code, string? Password);
public sealed record EmailRequest(string? Email);
public sealed record SignInRequest(string? Email, string? Password);
public sealed record RefreshRequest(string? RefreshToken);
public sealed record ResetRequest(string? Email, string? Code, string? NewPassword);
public sealed record ExchangeRequest(string? Code, string? CodeVerifier);
public sealed record UserResponse(string Id, string Email, string DisplayName, bool EmailVerified, bool GoogleLinked, bool HasPassword);
public sealed record SessionResponse(string AccessToken, DateTimeOffset AccessTokenExpiresAt, string RefreshToken, UserResponse User);
public sealed record StatusResponse(string Status);
public sealed record CapabilitiesResponse(bool Google, bool Relay);
public sealed record RelayTokenRequest(string? ClientId);
public sealed record RelayPassRequest(string? ClientId, string? CodeDigest, DateTimeOffset? ExpiresAt);
public sealed record GuestTokenRequest(string? Code, string? ClientId);
public sealed record RelayTokenResponse(string Token, DateTimeOffset ExpiresAt, string Room, string ClientId);
public sealed record ErrorResponse(string Code, string Message);
public sealed record GoogleProvider(GoogleSignIn? SignIn);

internal static class Validation
{
    public static string? Email(string? value)
    {
        value = value?.Trim() ?? "";
        return value.Length is > 3 and <= 254 && MailAddress.TryCreate(value, out var parsed) && parsed.Address == value && value.Contains('.', StringComparison.Ordinal)
            ? null
            : "Enter a valid email address.";
    }

    public static string? Password(string? value) =>
        value is { Length: >= 10 and <= 128 } && value.Any(char.IsLetter) && value.Any(character => !char.IsLetter(character))
            ? null
            : "Use at least 10 characters, with letters and at least one number or symbol.";
}

public partial class Program;
