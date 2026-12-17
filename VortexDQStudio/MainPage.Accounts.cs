using System.Net.Http;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using VortexDQStudio.Accounts;

namespace VortexDQStudio;

/// <summary>Settings › Accounts: the VortexDQ account and each platform's separate authorization.</summary>
public sealed partial class MainPage
{
    private void RenderAccountSettings()
    {
        RenderVortexAccountCard();

        var configuration = App.Configuration!;
        var google = AddCard("Google and YouTube");
        google.Children.Add(Body("Signing in to VortexDQ never gives VortexDQ access to YouTube. YouTube is authorized separately, with only the permissions needed to manage your live broadcasts (and, if you turn it on, to read live chat)."));
        google.Children.Add(Body(App.YouTubeLiveBroadcast.IsAuthorized
            ? "YouTube Live: authorized. Create or select a broadcast under Settings › Streaming."
            : "YouTube Live: not authorized."));
        google.Children.Add(Body($"YouTube chat: {App.YouTubeChat.Status}"));
        if (!OAuthClients.HasGoogle(configuration.Broadcast.YouTubeOAuthClientId))
        {
            google.Children.Add(Body("Google sign-in is not set up in this build (no app-owned client ID). See docs/ACCOUNTS.md."));
        }

        var googleActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var connectYouTube = ActionButton("Connect YouTube", null, true);
        connectYouTube.Click += (_, _) => OpenSettings("Streaming", "Where to stream");
        var disconnectYouTube = ActionButton("Disconnect YouTube", null);
        disconnectYouTube.IsEnabled = App.YouTubeLiveBroadcast.IsAuthorized;
        disconnectYouTube.Click += async (_, _) =>
        {
            try
            {
                await App.YouTubeLiveBroadcast.DisconnectAsync();
                await App.YouTubeChat.DisconnectAsync();
                SettingsMessage("YouTube disconnected; its saved tokens were removed from Windows Credential Manager.", InfoBarSeverity.Success);
                OpenSettings("Accounts");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or HttpRequestException)
            {
                SettingsMessage(exception.Message, InfoBarSeverity.Error);
            }
        };
        googleActions.Children.Add(connectYouTube);
        googleActions.Children.Add(disconnectYouTube);
        google.Children.Add(googleActions);

        var twitch = AddCard("Twitch");
        twitch.Children.Add(Body(App.TwitchStreaming.IsConnected
            ? "Twitch: connected. Your stream key is kept in Windows Credential Manager."
            : "Twitch: not connected."));
        if (!OAuthClients.HasTwitch(configuration.Broadcast.TwitchOAuthClientId))
        {
            twitch.Children.Add(Body("Twitch sign-in is not set up in this build (no app-owned client ID). See docs/ACCOUNTS.md. You can still paste a stream key under Settings › Streaming."));
        }

        var twitchActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var connectTwitch = ActionButton("Connect Twitch", null, true);
        connectTwitch.Click += (_, _) => OpenSettings("Streaming", "Where to stream");
        var disconnectTwitch = ActionButton("Disconnect Twitch", null);
        disconnectTwitch.IsEnabled = App.TwitchStreaming.IsConnected;
        disconnectTwitch.Click += async (_, _) =>
        {
            try
            {
                await App.TwitchStreaming.DisconnectAsync();
                SettingsMessage("Twitch disconnected and the saved stream key removed.", InfoBarSeverity.Success);
                OpenSettings("Accounts");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                SettingsMessage(exception.Message, InfoBarSeverity.Error);
            }
        };
        twitchActions.Children.Add(connectTwitch);
        twitchActions.Children.Add(disconnectTwitch);
        twitch.Children.Add(twitchActions);
    }

    private void RenderVortexAccountCard()
    {
        var card = AddCard("VortexDQ account");
        var login = App.Login;

        if (login.IsSignedIn)
        {
            var who = login.SignedInName is { Length: > 0 } name
                ? login.SignedInEmail is { Length: > 0 } email ? $"{name} ({email})" : name
                : login.SignedInEmail is { Length: > 0 } onlyEmail ? onlyEmail : "your VortexDQ account";
            card.Children.Add(Body($"Signed in as {who}."));
            card.Children.Add(Body("You stay signed in between sessions; the login renews itself and is stored encrypted for your Windows account."));
            var signOut = ActionButton("Sign out", null);
            signOut.Click += async (_, _) =>
            {
                signOut.IsEnabled = false;
                try
                {
                    await login.SignOutAsync();
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException)
                {
                }

                OpenSettings("Accounts");
            };
            card.Children.Add(signOut);
            return;
        }

        card.Children.Add(Body("Sign in to your VortexDQ account with one click: your browser opens on vortexdq.com, you select Allow, and you are signed in. Nothing to type, copy or paste."));
        card.Children.Add(Body("An account is optional — the Studio, recording and streaming all work without one."));
        var status = Body("");
        status.Visibility = Visibility.Collapsed;
        var signIn = ActionButton("Sign in with VortexDQ", null, true);
        signIn.Click += async (_, _) =>
        {
            signIn.IsEnabled = false;
            status.Visibility = Visibility.Visible;
            status.Text = "Opening your browser — select Allow on vortexdq.com to finish signing in…";
            try
            {
                await login.SignInAsync();
                _ = App.EnsureRelayConnectedAsync(); // invites and guests work right after signing in
                try
                {
                    await login.GetUserAsync();
                }
                catch (VortexDQ.Studio.Auth.VortexDQAuthException)
                {
                }

                OpenSettings("Accounts");
            }
            catch (VortexDQ.Studio.Auth.VortexDQAuthException exception)
            {
                status.Text = exception.Message;
                signIn.IsEnabled = true;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or System.Net.Sockets.SocketException)
            {
                status.Text = $"Sign-in could not complete: {exception.Message}";
                signIn.IsEnabled = true;
            }
        };
        card.Children.Add(signIn);
        card.Children.Add(status);
    }
}
