using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using VortexDQStudio.Accounts;
using VortexDQStudio.AccountServer;

namespace VortexDQStudio.Tests.Accounts;

/// <summary>Runs the real account service in-process (SQLite, outbox email, fake Google endpoints).</summary>
public sealed class AccountServerFactory : WebApplicationFactory<Program>
{
    public const string GoogleClientId = "test-client.apps.googleusercontent.com";

    public AccountServerFactory()
    {
        Folder = Path.Combine(Path.GetTempPath(), "vdq-accounts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
    }

    public string Folder { get; }

    public string Outbox => Path.Combine(Folder, "outbox");

    public FakeGoogle Google { get; } = new(GoogleClientId);

    public string LatestCode(string email)
    {
        var mail = Directory.GetFiles(Outbox).Order(StringComparer.Ordinal).Select(File.ReadAllText)
            .Where(text => text.StartsWith($"To: {email}\n", StringComparison.OrdinalIgnoreCase))
            .Last();
        return Regex.Match(mail, @"code is (\d{6})").Groups[1].Value;
    }

    public AccountClient CreateAccountClient(ISecretStore secrets) => new(Server.BaseAddress, secrets, Server.CreateHandler());

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Accounts:DatabasePath", Path.Combine(Folder, "accounts.sqlite3"));
        builder.UseSetting("Accounts:SigningKey", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        builder.UseSetting("Accounts:Email:Mode", "outbox");
        builder.UseSetting("Accounts:Email:OutboxPath", Outbox);
        builder.UseSetting("Accounts:RateLimitPerMinute", "10000");
        builder.UseSetting("Accounts:Google:ClientId", GoogleClientId);
        builder.UseSetting("Accounts:Google:ClientSecret", "server-only-secret");
        builder.UseSetting("Accounts:Google:PublicBaseUrl", "http://localhost");
        builder.UseSetting("Accounts:Google:AuthorizationEndpoint", "https://google.test/auth");
        builder.UseSetting("Accounts:Google:TokenEndpoint", "https://google.test/token");
        builder.UseSetting("Accounts:Google:JwksUri", "https://google.test/jwks");
        builder.ConfigureServices(services => services.AddHttpClient("google").ConfigurePrimaryHttpMessageHandler(() => Google));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Folder, true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Google's token and key endpoints, signing ID tokens with a local RSA key.</summary>
public sealed class FakeGoogle(string clientId) : HttpMessageHandler
{
    private readonly RSA _key = RSA.Create(2048);

    public (string Subject, string Email, bool Verified, string Name, string Audience) NextIdentity { get; set; } =
        ("google-sub-1", "person@example.com", true, "Test Person", clientId);

    public string? LastClientSecret { get; private set; }

    public string Sign(object payload)
    {
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", kid = "k1", typ = "JWT" }));
        var body = Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload));
        var signature = _key.SignData(Encoding.ASCII.GetBytes($"{header}.{body}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{header}.{body}.{Base64Url(signature)}";
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.AbsolutePath == "/jwks")
        {
            var parameters = _key.ExportParameters(false);
            return JsonResponse(new { keys = new[] { new { kty = "RSA", kid = "k1", n = Base64Url(parameters.Modulus!), e = Base64Url(parameters.Exponent!) } } });
        }

        var form = await request.Content!.ReadAsStringAsync(cancellationToken);
        LastClientSecret = System.Web.HttpUtility.ParseQueryString(form)["client_secret"];
        var identity = NextIdentity;
        return JsonResponse(new
        {
            id_token = Sign(new
            {
                iss = "https://accounts.google.com",
                aud = identity.Audience,
                sub = identity.Subject,
                email = identity.Email,
                email_verified = identity.Verified,
                name = identity.Name,
                exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),
            }),
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _key.Dispose();
        }

        base.Dispose(disposing);
    }

    private static HttpResponseMessage JsonResponse(object value) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed class MemorySecretStore : ISecretStore
{
    public Dictionary<(string Service, string Account), string> Values { get; } = [];

    public string? Get(string service, string account) => Values.GetValueOrDefault((service, account));

    public void Set(string service, string account, string secret) => Values[(service, account)] = secret;

    public void Delete(string service, string account) => Values.Remove((service, account));
}

public sealed class AccountServiceTests : IDisposable
{
    private const string Password = "correct horse 42";
    private readonly AccountServerFactory _server = new();

    public void Dispose() => _server.Dispose();

    [Fact]
    public async Task RegistrationRequiresTheEmailedCodeThenSignsInAndSignsOut()
    {
        var secrets = new MemorySecretStore();
        using var client = _server.CreateAccountClient(secrets);
        await client.RegisterAsync("ana@example.com", Password, "Ana");

        var notVerified = await Assert.ThrowsAsync<AccountException>(() => client.SignInAsync("ana@example.com", Password));
        Assert.Equal("email_not_verified", notVerified.Code);

        var wrongCode = await Assert.ThrowsAsync<AccountException>(() => client.VerifyEmailAsync("ana@example.com", "000000" == _server.LatestCode("ana@example.com") ? "111111" : "000000", Password));
        Assert.Equal("invalid_code", wrongCode.Code);

        var user = await client.VerifyEmailAsync("ana@example.com", _server.LatestCode("ana@example.com"), Password);
        Assert.Equal("Ana", user.DisplayName);
        Assert.True(user.EmailVerified);
        Assert.True(client.IsSignedIn);
        var refresh = secrets.Get(AccountClient.CredentialService, "ana@example.com");
        Assert.False(string.IsNullOrEmpty(refresh));

        var token = await client.GetAccessTokenAsync();
        using var http = _server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        var me = await http.GetFromJsonAsync<JsonElement>("/v1/me");
        Assert.Equal("ana@example.com", me.GetProperty("email").GetString());

        await client.SignOutAsync();
        Assert.False(client.IsSignedIn);
        Assert.Null(secrets.Get(AccountClient.CredentialService, "ana@example.com"));
        var reuse = await http.PostAsJsonAsync("/v1/sessions/refresh", new { refreshToken = refresh });
        Assert.Equal(HttpStatusCode.Unauthorized, reuse.StatusCode);
    }

    [Fact]
    public async Task VerificationNeedsThePasswordChosenAtRegistration()
    {
        using var client = _server.CreateAccountClient(new MemorySecretStore());
        await client.RegisterAsync("bo@example.com", Password, "Bo");
        var mismatch = await Assert.ThrowsAsync<AccountException>(() => client.VerifyEmailAsync("bo@example.com", _server.LatestCode("bo@example.com"), "another password 1"));
        Assert.Equal("password_mismatch", mismatch.Code);
    }

    [Fact]
    public async Task PreRegisteringSomeoneElsesEmailDoesNotGiveAccessToTheAccount()
    {
        using var attacker = _server.CreateAccountClient(new MemorySecretStore());
        using var owner = _server.CreateAccountClient(new MemorySecretStore());
        await attacker.RegisterAsync("owner@example.com", "attacker pass 1", "Owner");
        await owner.RegisterAsync("owner@example.com", Password, "Owner");
        await owner.VerifyEmailAsync("owner@example.com", _server.LatestCode("owner@example.com"), Password);

        var denied = await Assert.ThrowsAsync<AccountException>(() => attacker.SignInAsync("owner@example.com", "attacker pass 1"));
        Assert.Equal("invalid_credentials", denied.Code);
        var exists = await Assert.ThrowsAsync<AccountException>(() => attacker.RegisterAsync("owner@example.com", "attacker pass 2", "Owner"));
        Assert.Equal("account_exists", exists.Code);
    }

    [Fact]
    public async Task SessionsRestoreAndRotateAndAReusedRefreshTokenEndsEverySession()
    {
        var secrets = new MemorySecretStore();
        using (var first = _server.CreateAccountClient(secrets))
        {
            await first.RegisterAsync("cy@example.com", Password, "Cy");
            await first.VerifyEmailAsync("cy@example.com", _server.LatestCode("cy@example.com"), Password);
        }

        var saved = secrets.Get(AccountClient.CredentialService, "cy@example.com")!;
        using var restored = _server.CreateAccountClient(secrets);
        var user = await restored.RestoreAsync("cy@example.com");
        Assert.Equal("Cy", user!.DisplayName);
        var rotated = secrets.Get(AccountClient.CredentialService, "cy@example.com");
        Assert.NotEqual(saved, rotated);

        // The old token presented again looks like theft: the server ends all of this user's sessions.
        using var http = _server.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/v1/sessions/refresh", new { refreshToken = saved })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/v1/sessions/refresh", new { refreshToken = rotated })).StatusCode);

        using var later = _server.CreateAccountClient(secrets);
        Assert.Null(await later.RestoreAsync("cy@example.com"));
        Assert.Null(secrets.Get(AccountClient.CredentialService, "cy@example.com"));
    }

    [Fact]
    public async Task PasswordResetUsesAnEmailedCodeAndEndsOldSessions()
    {
        var secrets = new MemorySecretStore();
        using var client = _server.CreateAccountClient(secrets);
        await client.RegisterAsync("di@example.com", Password, "Di");
        await client.VerifyEmailAsync("di@example.com", _server.LatestCode("di@example.com"), Password);
        var oldRefresh = secrets.Get(AccountClient.CredentialService, "di@example.com");

        await client.RequestPasswordResetAsync("nobody@example.com"); // same answer for unknown emails
        await client.RequestPasswordResetAsync("di@example.com");
        await client.ResetPasswordAsync("di@example.com", _server.LatestCode("di@example.com"), "brand new pass 7");

        using var http = _server.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/v1/sessions/refresh", new { refreshToken = oldRefresh })).StatusCode);
        await Assert.ThrowsAsync<AccountException>(() => client.SignInAsync("di@example.com", Password));
        Assert.Equal("Di", (await client.SignInAsync("di@example.com", "brand new pass 7")).DisplayName);
    }

    [Fact]
    public async Task ACodeIsBurnedAfterFiveWrongAttempts()
    {
        using var client = _server.CreateAccountClient(new MemorySecretStore());
        await client.RegisterAsync("ed@example.com", Password, "Ed");
        var code = _server.LatestCode("ed@example.com");
        var wrong = code == "123456" ? "654321" : "123456";
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await Assert.ThrowsAsync<AccountException>(() => client.VerifyEmailAsync("ed@example.com", wrong, Password));
        }

        var burned = await Assert.ThrowsAsync<AccountException>(() => client.VerifyEmailAsync("ed@example.com", code, Password));
        Assert.Equal("invalid_code", burned.Code);
    }

    [Fact]
    public async Task WeakPasswordsAndBadEmailsAreRejectedWithReadableMessages()
    {
        using var client = _server.CreateAccountClient(new MemorySecretStore());
        var weak = await Assert.ThrowsAsync<AccountException>(() => client.RegisterAsync("fy@example.com", "short", "Fy"));
        Assert.Equal("weak_password", weak.Code);
        Assert.Contains("10 characters", weak.Message);
        var email = await Assert.ThrowsAsync<AccountException>(() => client.RegisterAsync("not-an-email", Password, "Fy"));
        Assert.Equal("invalid_email", email.Code);
    }

    [Fact]
    public async Task TamperedAccessTokensAreRejected()
    {
        using var client = _server.CreateAccountClient(new MemorySecretStore());
        await client.RegisterAsync("gu@example.com", Password, "Gu");
        await client.VerifyEmailAsync("gu@example.com", _server.LatestCode("gu@example.com"), Password);
        var token = await client.GetAccessTokenAsync();
        var parts = token.Split('.');
        var forgedPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Convert.FromBase64String(Pad(parts[1]))).Replace("gu@example.com", "admin@example.com"))).TrimEnd('=');
        using var http = _server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", $"{parts[0]}.{forgedPayload}.{parts[2]}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/v1/me")).StatusCode);

        static string Pad(string value) => value.Replace('-', '+').Replace('_', '/').PadRight(value.Length + (4 - value.Length % 4) % 4, '=');
    }

    [Fact]
    public async Task GoogleSignInRunsOnTheServerAndOnlyThePkceHolderCanRedeemTheCode()
    {
        var secrets = new MemorySecretStore();
        using var client = _server.CreateAccountClient(secrets);
        Assert.True(await client.IsGoogleAvailableAsync());
        string? exchangeRedirect = null;
        Task? browser = null;
        var user = await client.SignInWithGoogleAsync(start =>
        {
            // Like a real browser: opening it returns at once, the navigation happens afterwards.
            browser = Task.Run(async () =>
            {
                exchangeRedirect = await FollowGoogleAsync(start);
                using var http = new HttpClient();
                (await http.GetAsync(exchangeRedirect)).Dispose();
            });
            return Task.CompletedTask;
        });
        await browser!;

        Assert.Equal("person@example.com", user.Email);
        Assert.True(user.GoogleLinked);
        Assert.False(user.HasPassword);
        Assert.Equal("server-only-secret", _server.Google.LastClientSecret);
        Assert.NotNull(secrets.Get(AccountClient.CredentialService, "person@example.com"));

        // The one-time code was used, and without the verifier it was never redeemable anyway.
        var code = new Uri(exchangeRedirect!).Query.Split("code=")[1];
        using var http = _server.CreateClient();
        var replay = await http.PostAsJsonAsync("/v1/sessions/exchange", new { code = Uri.UnescapeDataString(code), codeVerifier = "x".PadRight(64, 'x') });
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }

    [Fact]
    public async Task GoogleSignInOnAPreRegisteredUnverifiedEmailRemovesTheUnprovenPassword()
    {
        using var attacker = _server.CreateAccountClient(new MemorySecretStore());
        await attacker.RegisterAsync("person@example.com", "attacker pass 1", "Person");
        using var owner = _server.CreateAccountClient(new MemorySecretStore());
        Task? browser = null;
        var user = await owner.SignInWithGoogleAsync(start =>
        {
            browser = Task.Run(async () =>
            {
                using var http = new HttpClient();
                (await http.GetAsync(await FollowGoogleAsync(start))).Dispose();
            });
            return Task.CompletedTask;
        });
        await browser!;

        Assert.True(user.EmailVerified);
        Assert.False(user.HasPassword);
        await Assert.ThrowsAsync<AccountException>(() => attacker.SignInAsync("person@example.com", "attacker pass 1"));
    }

    [Fact]
    public async Task GoogleStartOnlyRedirectsToThisComputerAndRequiresPkce()
    {
        using var http = _server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var challenge = new string('a', 43);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync($"/v1/oauth/google/start?redirect_uri={Uri.EscapeDataString("https://evil.example/")}&code_challenge={challenge}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync($"/v1/oauth/google/start?redirect_uri={Uri.EscapeDataString("http://127.0.0.1:5000/")}")).StatusCode);
        var ok = await http.GetAsync($"/v1/oauth/google/start?redirect_uri={Uri.EscapeDataString("http://127.0.0.1:5000/")}&code_challenge={challenge}&code_challenge_method=S256");
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        Assert.StartsWith("https://google.test/auth?", ok.Headers.Location!.AbsoluteUri);
        Assert.DoesNotContain("server-only-secret", ok.Headers.Location.AbsoluteUri);
    }

    [Fact]
    public async Task IdTokensForAnotherApplicationOrWithBadSignaturesAreRejected()
    {
        using var handler = new FakeGoogle(AccountServerFactory.GoogleClientId);
        using var http = new HttpClient(handler);
        var google = new GoogleSignIn(new GoogleOptions(AccountServerFactory.GoogleClientId, "s", "http://localhost", JwksUri: "https://google.test/jwks"), http, TimeProvider.System);
        var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var valid = handler.Sign(new { iss = "https://accounts.google.com", aud = AccountServerFactory.GoogleClientId, sub = "1", email = "a@example.com", email_verified = true, exp });
        Assert.Equal("1", (await google.ValidateIdTokenAsync(valid, default)).Subject);

        var otherApp = handler.Sign(new { iss = "https://accounts.google.com", aud = "someone-else", sub = "1", email = "a@example.com", email_verified = true, exp });
        await Assert.ThrowsAsync<InvalidOperationException>(() => google.ValidateIdTokenAsync(otherApp, default));
        var expired = handler.Sign(new { iss = "https://accounts.google.com", aud = AccountServerFactory.GoogleClientId, sub = "1", email = "a@example.com", email_verified = true, exp = exp - 3600 });
        await Assert.ThrowsAsync<InvalidOperationException>(() => google.ValidateIdTokenAsync(expired, default));
        var parts = valid.Split('.');
        await Assert.ThrowsAsync<InvalidOperationException>(() => google.ValidateIdTokenAsync($"{parts[0]}.{otherApp.Split('.')[1]}.{parts[2]}", default));
    }

    /// <summary>Plays the browser: app start URL → Google (fake) → server callback → loopback URL.</summary>
    private async Task<string> FollowGoogleAsync(Uri start)
    {
        using var http = _server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var toGoogle = await http.GetAsync(start.PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, toGoogle.StatusCode);
        var state = System.Web.HttpUtility.ParseQueryString(toGoogle.Headers.Location!.Query)["state"];
        var callback = await http.GetAsync($"/v1/oauth/google/callback?code=google-code&state={Uri.EscapeDataString(state!)}");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var location = callback.Headers.Location!.AbsoluteUri;
        Assert.StartsWith("http://127.0.0.1:", location);
        Assert.Contains("?code=", location);
        return location;
    }
}
