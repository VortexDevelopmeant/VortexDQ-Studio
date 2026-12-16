using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using VortexDQStudio.Studio;

namespace VortexDQStudio;

/// <summary>
/// Settings › Quick fixes: one place for the problems people actually hit, each with a test or a
/// one-click fix, plus debug mode for when something still does not work.
/// </summary>
public sealed partial class MainPage
{
    private void RenderQuickFixes()
    {
        // Guests can't connect: test every link a camera's stream passes through.
        var guests = AddCard("Guests can't connect");
        guests.Children.Add(Body("Checks the path a guest's camera takes: the media server's address, your sign-in, a test pass, and a 4-second test stream from this computer to the media server. Run it on the host's and on the guest's computer."));
        var results = new StackPanel { Spacing = 8 };
        var run = ActionButton("Run connection test", null, true);
        var flush = ActionButton("Flush DNS cache", null);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(run);
        buttons.Children.Add(flush);
        guests.Children.Add(buttons);
        guests.Children.Add(results);
        run.Click += async (_, _) =>
        {
            run.IsEnabled = false;
            results.Children.Clear();
            results.Children.Add(Body("Testing…"));
            var checks = new List<ConnectionCheck>
            {
                await ConnectionTest.CheckNameAsync(ConnectionTest.DefaultSrtHost),
                App.Login.IsSignedIn
                    ? new ConnectionCheck("VortexDQ account", true, $"Signed in as {App.Login.SignedInName ?? App.Login.SignedInEmail ?? "your account"}.")
                    : new ConnectionCheck("VortexDQ account", false, "Not signed in.", "Sign in under Settings › Accounts (the host must be signed in; a guest only needs the invite)."),
                new ConnectionCheck("Relay", App.RelayInvitations.IsConnected,
                    App.RelayInvitations.IsConnected ? "Connected to the relay." : "Not connected to the relay right now.",
                    App.RelayInvitations.IsConnected ? null : "Hosts: Invites & Guests › Connect. Guests: paste the invite and select Request to join."),
            };
            if (App.Login.IsSignedIn)
            {
                checks.Add(await ConnectionTest.CheckSrtPublishAsync(cancellation => App.Login.GetMediaCredentialsAsync([("connection-test", "publish")], cancellation)));
            }
            else
            {
                checks.Add(new ConnectionCheck("Test stream to the media server", false, "Skipped: a test pass needs a signed-in account.", "Sign in, or run this test on the host's computer."));
            }

            results.Children.Clear();
            foreach (var check in checks)
            {
                results.Children.Add(CheckRow(check));
                App.WriteDebugLog($"connection test: {check.Name}: {(check.Passed ? "passed" : "failed")}: {check.Detail}");
            }

            run.IsEnabled = true;
        };
        flush.Click += async (_, _) =>
        {
            flush.IsEnabled = false;
            try
            {
                var startInfo = new System.Diagnostics.ProcessStartInfo("ipconfig", "/flushdns") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                using var process = System.Diagnostics.Process.Start(startInfo);
                if (process is not null)
                {
                    await process.WaitForExitAsync();
                }

                AddMessage("DNS cache flushed. Run the connection test again.", InfoBarSeverity.Success);
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                AddMessage($"The DNS cache could not be flushed: {exception.Message}", InfoBarSeverity.Error);
            }
            finally
            {
                flush.IsEnabled = true;
            }
        };

        // Camera or microphone busy: free them from this app's preview and guest sending.
        var devices = AddCard("Camera or microphone in use");
        devices.Children.Add(Body("A camera can only be used by one program at a time. This stops the Studio preview and anything you are sending as a guest, so another app (or a fresh start) can use them."));
        var release = ActionButton("Release camera and microphone", null);
        release.Click += async (_, _) =>
        {
            release.IsEnabled = false;
            try
            {
                if (App.Production is { Engine.IsRunning: true } production)
                {
                    await production.StopPreviewAsync();
                }

                await App.GuestCamera.StopAsync();
                AddMessage("Camera and microphone released.", InfoBarSeverity.Success);
            }
            finally
            {
                release.IsEnabled = true;
            }
        };
        devices.Children.Add(release);

        // The relay is stuck: drop the connection so Connect starts clean.
        var relay = AddCard("Invites or chat stopped working");
        relay.Children.Add(Body("Disconnects from the relay. Connect again under Invites & Guests; pending invites stay valid."));
        var reconnect = ActionButton("Disconnect from the relay", null);
        reconnect.Click += async (_, _) =>
        {
            await App.RelayInvitations.DisconnectAsync();
            AddMessage("Disconnected from the relay. Select Connect under Invites & Guests.", InfoBarSeverity.Informational);
        };
        relay.Children.Add(reconnect);

        // Stream buffers for viewers: back to the recommended quality.
        var quality = AddCard("Viewers see buffering");
        quality.Children.Add(Body("Resets the stream to High (1080p60, 12 Mb/s) and turns on Match quality to my upload, so the app checks your upload when you go live."));
        var reset = ActionButton("Use the recommended stream quality", null);
        reset.Click += async (_, _) =>
        {
            var broadcast = App.Configuration!.Broadcast;
            var before = (broadcast.Width, broadcast.Height, broadcast.Fps, broadcast.VideoBitrateKbps, broadcast.QualityPreset, broadcast.MatchQualityToUpload);
            await SaveSettingAsync(() =>
                {
                    QualityPresets.ApplyStreaming(broadcast, "high");
                    broadcast.MatchQualityToUpload = true;
                },
                () => (broadcast.Width, broadcast.Height, broadcast.Fps, broadcast.VideoBitrateKbps, broadcast.QualityPreset, broadcast.MatchQualityToUpload) = before,
                "Stream quality set to High with Match quality to my upload on.");
        };
        quality.Children.Add(reset);

        // Debug mode: everything the app knows, in the log and next to guests.
        var debug = AddCard("Debug mode");
        debug.Children.Add(Body("Writes full FFmpeg and relay messages to the app log and shows each guest's last error in the Studio. Turn it on, reproduce the problem, then copy the diagnostics and send them to support."));
        var configuration = App.Configuration!;
        SettingToggle(debug, "Debug mode", configuration.Interface.DebugLogging, "On", "Off",
            value => SaveSettingAsync(() => configuration.Interface.DebugLogging = value, () => configuration.Interface.DebugLogging = !value,
                value ? "Debug mode is on." : "Debug mode is off."));
        var copy = ActionButton("Copy diagnostics", null);
        var openLogs = ActionButton("Open log folder", null);
        var debugButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        debugButtons.Children.Add(copy);
        debugButtons.Children.Add(openLogs);
        debug.Children.Add(debugButtons);
        copy.Click += (_, _) =>
        {
            var text = string.Join(Environment.NewLine,
                $"VortexDQ Studio {App.CurrentVersion}",
                $"Signed in: {App.Login.IsSignedIn}; relay connected: {App.RelayInvitations.IsConnected}",
                $"Guest sending: {App.GuestCameraState.State} ({App.GuestCameraState.Detail})",
                $"Guest FFmpeg: {App.GuestCamera.LastDiagnostics}",
                $"Live guests: {string.Join(", ", App.Production?.LiveGuests.Select(live => live.DisplayName) ?? [])}",
                $"Guests: {string.Join(" | ", App.Production?.Roster.Guests.Select(guest => $"{guest.Name}: {guest.Connection} {guest.LastError}") ?? [])}");
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            AddMessage("Diagnostics copied. Paste them into a message to support.", InfoBarSeverity.Success);
        };
        openLogs.Click += (_, _) =>
        {
            Directory.CreateDirectory(App.LogDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{App.LogDirectory}\"") { UseShellExecute = true });
        };
    }

    private static StackPanel CheckRow(ConnectionCheck check)
    {
        var row = new StackPanel { Spacing = 2 };
        row.Children.Add(new TextBlock
        {
            Text = $"{(check.Passed ? "Passed" : "Failed")} · {check.Name}",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources[check.Passed ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush"],
        });
        row.Children.Add(Body(check.Detail));
        if (!check.Passed && check.Fix is { Length: > 0 } fix)
        {
            row.Children.Add(Body($"Fix: {fix}"));
        }

        return row;
    }
}
