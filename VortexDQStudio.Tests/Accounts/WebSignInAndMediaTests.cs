using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using VortexDQStudio.Accounts;

namespace VortexDQStudio.Tests.Accounts;

public sealed class WebSignInAndMediaTests : IDisposable
{
    private const string Password = "correct horse 42";
    private readonly AccountServerFactory _server = new();

    public void Dispose() => _server.Dispose();

    private async Task<AccountClient> RegisteredClientAsync(string email)
    {
        var client = _server.CreateAccountClient(new MemorySecretStore());
        await client.RegisterAsync(email, Password, "Host");
        await client.VerifyEmailAsync(email, _server.LatestCode(email), Password);
        await client.SignOutAsync();
        return client;
    }

    /// <summary>Plays the browser: GET /signin, submit the form, follow the redirect to the app's loopback.</summary>
    private async Task<HttpStatusCode> SubmitWebFormAsync(Uri start, string email, string password, bool deliver = true)
    {
        using var http = _server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var page = await http.GetAsync(start.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("DENY", page.Headers.GetValues("X-Frame-Options").Single());
        var query = System.Web.HttpUtility.ParseQueryString(start.Query);
        var post = await http.PostAsync("/signin", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["redirect_uri"] = query["redirect_uri"]!,
            ["code_challenge"] = query["code_challenge"]!,
            ["state"] = query["state"]!,
            ["email"] = email,
            ["password"] = password,
        }));
        if (post.StatusCode == HttpStatusCode.Redirect && deliver)
        {
            var location = post.Headers.Location!.AbsoluteUri;
            Assert.StartsWith(query["redirect_uri"]!, location);
            using var browser = new HttpClient();
            (await browser.GetAsync(location)).Dispose();
        }

        return post.StatusCode;
    }

    [Fact]
    public async Task WebsiteSignInChecksThePasswordOnTheServerAndReturnsASession()
    {
        using var client = await RegisteredClientAsync("host@example.com");
        Task? browser = null;
        var user = await client.SignInWithWebsiteAsync(start =>
        {
            Assert.Equal("/signin", start.AbsolutePath);
            browser = Task.Run(() => SubmitWebFormAsync(start, "host@example.com", Password));
            return Task.CompletedTask;
        });
        await browser!;

        Assert.True(client.IsSignedIn);
        Assert.Equal("host@example.com", user.Email);
    }

    [Fact]
    public async Task WebsiteSignInRejectsWrongPasswordsAndForeignRedirects()
    {
        using var _ = await RegisteredClientAsync("host2@example.com");
        var challenge = new string('a', 43);
        var state = new string('s', 24);
        var start = new Uri($"http://localhost/signin?redirect_uri={Uri.EscapeDataString("http://127.0.0.1:5999/")}&code_challenge={challenge}&code_challenge_method=S256&state={state}");
        Assert.Equal(HttpStatusCode.Unauthorized, await SubmitWebFormAsync(start, "host2@example.com", "wrong password 1", deliver: false));

        using var http = _server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var evil = await http.GetAsync($"/signin?redirect_uri={Uri.EscapeDataString("https://evil.example/")}&code_challenge={challenge}&state={state}");
        Assert.Equal(HttpStatusCode.BadRequest, evil.StatusCode);
    }

    [Fact]
    public async Task MediaTokensAreScopedToTheStudiosRoomStreamAndAction()
    {
        var client = _server.CreateAccountClient(new MemorySecretStore());
        await client.RegisterAsync("studio@example.com", Password, "Studio");
        await client.VerifyEmailAsync("studio@example.com", _server.LatestCode("studio@example.com"), Password);

        var media = await client.GetMediaCredentialsAsync([("g-guest1", "publish"), ("g-guest1", "read")]);
        var publish = media.Credentials.Single(credential => credential.Action == "publish");
        Assert.StartsWith(media.Room + "-", publish.Name);
        Assert.Equal(8890, media.SrtPort);

        using var http = _server.CreateClient();
        async Task<HttpStatusCode> AuthAsync(string? token, string path, string action) =>
            (await http.PostAsJsonAsync("/v1/media/auth", new { user = "any", password = token, action, path, protocol = "srt" })).StatusCode;

        Assert.Equal(HttpStatusCode.OK, await AuthAsync(publish.Token, publish.Name, "publish"));
        Assert.Equal(HttpStatusCode.Unauthorized, await AuthAsync(publish.Token, publish.Name, "read"));
        Assert.Equal(HttpStatusCode.Unauthorized, await AuthAsync(publish.Token, "u-someone-else-g-guest1", "publish"));
        Assert.Equal(HttpStatusCode.Unauthorized, await AuthAsync(publish.Token[..^2] + "AA", publish.Name, "publish"));
        Assert.Equal(HttpStatusCode.Unauthorized, await AuthAsync(null, publish.Name, "publish"));

        // A studio cannot mint tokens for another account's room.
        var foreign = await http.PostAsJsonAsync("/v1/media/credentials", new { streams = new[] { new { name = "u-other-g-x", action = "publish" } } });
        Assert.Equal(HttpStatusCode.Unauthorized, foreign.StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", await client.GetAccessTokenAsync());
        var badAction = await http.PostAsJsonAsync("/v1/media/credentials", new { streams = new[] { new { name = "g-x", action = "admin" } } });
        Assert.Equal(HttpStatusCode.BadRequest, badAction.StatusCode);
        client.Dispose();
    }
}
