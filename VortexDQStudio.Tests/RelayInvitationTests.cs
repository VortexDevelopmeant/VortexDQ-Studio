using VortexDQStudio.Services;
using System.Text.Json;

namespace VortexDQStudio.Tests;

public sealed class RelayInvitationTests
{
    [Fact]
    public async Task InvitationCanBeCreatedForTheConfiguredClientBeforeRelayConnection()
    {
        await using var coordinator = new RelayInvitationCoordinator();

        var invitation = coordinator.CreateInvitation("studio-A");
        var parsed = RelayInvitationManager.ParseShareText(invitation.ShareText);

        Assert.Equal("studio-A", parsed.HostClientId);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", parsed.Code);
    }

    [Fact]
    public async Task ChatRequiresAnAuthenticatedRelayConnection()
    {
        await using var coordinator = new RelayInvitationCoordinator();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.SendChatMessageAsync("Hello"));
    }

    [Fact]
    public void InvitationIsOneTimeAndShareTextContainsOnlyHostAndRandomCode()
    {
        var now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        var manager = new RelayInvitationManager(() => now);
        var invitation = manager.CreateInvitation("studio-A");

        var parsed = RelayInvitationManager.ParseShareText(invitation.ShareText);
        Assert.Equal("studio-A", parsed.HostClientId);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", parsed.Code);
        Assert.Equal(now.AddHours(1), invitation.ExpiresAt);

        Assert.True(manager.TryClaim(parsed.Code, "creator-A", "req-1", "Creator One", out var request));
        Assert.NotNull(request);
        Assert.Equal("creator-A", request.ClientId);
        Assert.Equal("Creator One", request.DisplayName);
        Assert.False(manager.TryClaim(parsed.Code, "creator-B", "req-2", "Creator Two", out _));
    }

    [Fact]
    public void ExpiredInvitationCannotBeClaimed()
    {
        var now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        var manager = new RelayInvitationManager(() => now);
        var invitation = manager.CreateInvitation("studio-A", TimeSpan.FromMinutes(1));
        var code = RelayInvitationManager.ParseShareText(invitation.ShareText).Code;
        now = now.AddMinutes(1);

        Assert.False(manager.TryClaim(code, "creator-A", "req-1", "Creator One", out _));
    }

    [Fact]
    public void InvalidJoinNameDoesNotConsumeTheInvitation()
    {
        var manager = new RelayInvitationManager();
        var invitation = manager.CreateInvitation("studio-A");
        var code = RelayInvitationManager.ParseShareText(invitation.ShareText).Code;

        Assert.False(manager.TryClaim(code, "creator-A", "req-1", "bad\nname", out _));
        Assert.True(manager.TryClaim(code, "creator-A", "req-2", "Creator One", out _));
    }

    [Fact]
    public void RevokedInvitationCannotBeClaimed()
    {
        var manager = new RelayInvitationManager();
        var invitation = manager.CreateInvitation("studio-A");
        var code = RelayInvitationManager.ParseShareText(invitation.ShareText).Code;

        Assert.True(manager.RevokeInvitation(code));
        Assert.False(manager.TryClaim(code, "creator-A", "req-1", "Creator One", out _));
    }

    [Fact]
    public void CreatingANewInvitationInvalidatesThePreviousUnusedCode()
    {
        var manager = new RelayInvitationManager();
        var firstCode = RelayInvitationManager.ParseShareText(
            manager.CreateInvitation("studio-A").ShareText).Code;
        var secondCode = RelayInvitationManager.ParseShareText(
            manager.CreateInvitation("studio-A").ShareText).Code;

        Assert.False(manager.TryClaim(firstCode, "creator-A", "req-1", "Creator One", out _));
        Assert.True(manager.TryClaim(secondCode, "creator-B", "req-2", "Creator Two", out _));
    }

    [Fact]
    public void CurrentInvitationRemainsAvailableUntilClaimedRevokedOrExpired()
    {
        var now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        var manager = new RelayInvitationManager(() => now);
        var invitation = manager.CreateInvitation("studio-A");

        Assert.Equal(invitation, manager.CurrentInvitation);
        var code = RelayInvitationManager.ParseShareText(invitation.ShareText).Code;
        Assert.True(manager.TryClaim(code, "creator-A", "req-1", "Creator One", out _));
        Assert.Null(manager.CurrentInvitation);

        var replacement = manager.CreateInvitation("studio-A");
        Assert.Equal(replacement, manager.CurrentInvitation);
        var replacementCode = RelayInvitationManager.ParseShareText(replacement.ShareText).Code;
        Assert.True(manager.RevokeInvitation(replacementCode));
        Assert.Null(manager.CurrentInvitation);

        var expiring = manager.CreateInvitation("studio-A");
        now = expiring.ExpiresAt;
        Assert.Null(manager.CurrentInvitation);
    }

    [Fact]
    public void RelayConnectionRequiresTlsAndMatchingAuthorizedIdentity()
    {
        var now = DateTimeOffset.UtcNow;
        var welcome = JsonSerializer.SerializeToElement(new
        {
            type = "welcome",
            cid = "studio-A",
            room = "show42",
            scope = new[] { "recv", "send" },
            exp = now.AddHours(1).ToUnixTimeSeconds(),
            server_time = now.ToUnixTimeMilliseconds(),
        });

        Assert.Equal("wss://relay.example.test/relay", RelayControlClient.ValidateEndpoint(
            "wss://relay.example.test/relay").AbsoluteUri);
        RelayControlClient.ValidateWelcome(welcome, "studio-A");

        var wrongClient = JsonSerializer.SerializeToElement(new
        {
            type = "welcome",
            cid = "other-client",
            room = "show42",
            scope = new[] { "recv", "send" },
            exp = now.AddHours(1).ToUnixTimeSeconds(),
            server_time = now.ToUnixTimeMilliseconds(),
        });
        Assert.Throws<InvalidDataException>(() =>
            RelayControlClient.ValidateWelcome(wrongClient, "studio-A"));
        Assert.Throws<InvalidDataException>(() =>
            RelayControlClient.ValidateEndpoint("ws://relay.example.test/relay"));
    }

    [Fact]
    public void UnauthorizedRelayUpgradeExplainsTheRequiredTokenAndEndpoint()
    {
        var exception = new System.Net.WebSockets.WebSocketException(
            "The server returned status code '401' when status code '101' was expected.");

        var message = RelayControlClient.DescribeConnectionFailure(exception);

        Assert.Contains("HTTP 401", message, StringComparison.Ordinal);
        Assert.Contains("signed token", message, StringComparison.Ordinal);
        Assert.Contains("client ID", message, StringComparison.Ordinal);
        Assert.Contains("cannot generate", message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("studio-A|not-a-code")]
    [InlineData("VORTEXDQ-INVITE-V1|studio-A|short")]
    [InlineData("VORTEXDQ-INVITE-V1|invalid client|AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void InvalidShareTextIsRejected(string shareText)
    {
        Assert.Throws<InvalidDataException>(() => RelayInvitationManager.ParseShareText(shareText));
    }
}
