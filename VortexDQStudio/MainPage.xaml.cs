using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VortexDQStudio.Models;
using VortexDQStudio.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace VortexDQStudio;

/// <summary>
/// The main content page displayed inside the application window.
/// </summary>
public sealed partial class MainPage : Page
{
    private sealed record CaptureDisplayChoice(string Label, CaptureDisplay? Display, bool UseWindowTitle)
    {
        public override string ToString() => Label;
    }

    private sealed record RecordingQualityChoice(string Label, int Width, int Height, int Fps)
    {
        public override string ToString() => Label;
    }

    private sealed record VideoResolutionChoice(string Label, int Width, int Height)
    {
        public override string ToString() => Label;
    }

    private sealed record VideoEncoderChoice(string Encoder, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record BroadcastProtocolChoice(string Protocol, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record BroadcastPlatformChoice(
        string Platform,
        string Label,
        string Protocol,
        string ServerUrl)
    {
        public override string ToString() => Label;
    }

    private sealed record YouTubeBroadcastChoice(string Id, string Title)
    {
        public override string ToString() => Title;
    }

    private sealed record YouTubePrivacyChoice(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record YouTubeCategoryChoice(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record SceneLayerTypeChoice(string Type, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record SceneTimerModeChoice(string Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private Image? _previewImage;
    private WriteableBitmap? _previewBitmap;
    private TextBlock? _previewPlaceholder;
    private TextBlock? _previewStatus;
    private bool _previewEditMode;
    private string _currentSection = "Studio";
    private InfoBar? _relayStatusBar;
    private TextBlock? _youtubeChatStatus;
    private TextBlock? _relayJoinStatusText;
    private TextBox? _relayClientIdField;
    private TextBox? _guestInviteField;
    private TextBox? _inviteText;
    private TextBlock? _inviteExpiryText;
    private Button? _generateInviteButton;
    private Button? _copyInviteButton;
    private Button? _revokeInviteButton;
    private bool _tutorialShown;
    private Button? _requestJoinButton;
    private StackPanel? _pendingRelayRequests;
    private int _previewFramePending;
    public MainPage()
    {
        InitializeComponent();
        StudioCanvasEditor.SceneCommitted += StudioCanvasEditor_SceneCommitted;
        StudioCanvasEditor.SourceAddRequested += StudioCanvasEditor_SourceAddRequested;
        Loaded += MainPage_Loaded;
    }

    internal async Task ShowQuickTutorialIfNeededAsync()
    {
        if (!App.StartupCompleted
            || _tutorialShown
            || App.Configuration is null
            || App.Configuration.QuickTutorialCompleted)
        {
            return;
        }

        _tutorialShown = true;
        await ShowQuickTutorialAsync(markCompleted: true);
    }

    private async Task ShowQuickTutorialAsync(bool markCompleted)
    {
        var dialog = new ContentDialog
        {
            Title = "Quick start",
            Content = new TextBlock
            {
                Text = "1. Studio: review the live preview, then start or end your broadcast.\n\n" +
                    "2. Use Quick Record or open chat from Studio. Configure recording and stream sources in Settings.\n\n" +
                    "3. Invites & Guests: connect with a relay-issued token, create a one-time invite, and approve guests.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 480,
            },
            PrimaryButtonText = "Got it",
            XamlRoot = Content.XamlRoot,
        };
        await dialog.ShowAsync();
        if (!markCompleted || App.Configuration is null || App.Configuration.QuickTutorialCompleted)
        {
            return;
        }

        App.Configuration.QuickTutorialCompleted = true;
        try
        {
            App.ConfigurationStore!.Save(App.Configuration);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AddMessage($"The tutorial was shown, but its completion could not be saved: {exception.Message}", InfoBarSeverity.Error);
        }
    }

    private void RelayInvitations_StatusChanged(string state, string detail)
    {
        App.DispatcherQueue.TryEnqueue(() =>
        {
            if (_relayStatusBar is not null)
            {
                var (title, severity) = state switch
                {
                    "connected" => ("Connected", InfoBarSeverity.Success),
                    "connecting" => ("Connecting…", InfoBarSeverity.Informational),
                    "reconnecting" => ("Reconnecting…", InfoBarSeverity.Warning),
                    "disconnected" => ("Disconnected", InfoBarSeverity.Informational),
                    "error" => ("Failed", InfoBarSeverity.Error),
                    _ => ("Relay status", InfoBarSeverity.Informational),
                };
                _relayStatusBar.Title = title;
                _relayStatusBar.Message = detail;
                _relayStatusBar.Severity = severity;
                _relayStatusBar.IsOpen = true;
            }

            if (_generateInviteButton is not null)
            {
                _generateInviteButton.IsEnabled = true;
            }

            UpdateGuestJoinState();
        });
    }

    private void RelayInvitations_PendingRequestsChanged(IReadOnlyList<PendingRelayJoin> requests)
    {
        App.DispatcherQueue.TryEnqueue(() =>
        {
            SetInvitationDisplay(App.RelayInvitations.CurrentInvitation);
            RenderPendingRelayRequests(requests);
        });
    }

    private void RelayInvitations_JoinStatusChanged(string state, string detail)
    {
        App.DispatcherQueue.TryEnqueue(() =>
        {
            // Pending or approved locks the join button; leaving, removal or an error frees it again.
            UpdateGuestJoinState();
            if (_relayJoinStatusText is not null)
            {
                _relayJoinStatusText.Text = detail;
            }
        });
    }

    private void RenderPendingRelayRequests(IReadOnlyList<PendingRelayJoin> requests)
    {
        if (_pendingRelayRequests is null)
        {
            return;
        }

        _pendingRelayRequests.Children.Clear();
        if (requests.Count == 0)
        {
            _pendingRelayRequests.Children.Add(Body("No guests are waiting for approval."));
            return;
        }

        foreach (var request in requests)
        {
            var row = new StackPanel { Spacing = 6 };
            row.Children.Add(Body($"{request.DisplayName} ({request.ClientId}) requested to join at {request.RequestedAt.LocalDateTime:t}."));
            var approve = ActionButton("Approve", null, true);
            var reject = ActionButton("Reject", null);
            approve.Click += async (_, _) => await ResolveRelayRequestAsync(request.RequestId, true);
            reject.Click += async (_, _) => await ResolveRelayRequestAsync(request.RequestId, false);
            row.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { approve, reject },
            });
            _pendingRelayRequests.Children.Add(row);
        }
    }

    private async Task ResolveRelayRequestAsync(string requestId, bool approved)
    {
        try
        {
            var request = App.RelayInvitations.PendingRequests.FirstOrDefault(pending => pending.RequestId == requestId);
            await App.RelayInvitations.ResolveRequestAsync(requestId, approved);
            if (!approved || request is null)
            {
                AddMessage("Guest request rejected.", InfoBarSeverity.Informational);
                return;
            }

            AddMessage(AssignApprovedGuest(request), InfoBarSeverity.Success);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or InvalidDataException or IOException
                or System.Net.WebSockets.WebSocketException)
        {
            AddMessage(exception.Message, InfoBarSeverity.Error);
        }
    }

    /// <summary>
    /// Gives an approved guest their own guest slot, linked to their relay identity, so their
    /// camera feed, audio channel and AutoDirector priority are independent of everyone else's.
    /// </summary>
    private static string AssignApprovedGuest(PendingRelayJoin request)
    {
        var configuration = App.Configuration!;
        var slot = configuration.Creators.FirstOrDefault(creator => string.Equals(creator.RelayClientId, request.ClientId, StringComparison.Ordinal))
            ?? configuration.Creators.FirstOrDefault(creator => string.IsNullOrWhiteSpace(creator.SrtUrl) && string.IsNullOrWhiteSpace(creator.RelayClientId));
        if (slot is null)
        {
            if (configuration.Creators.Count >= 16)
            {
                return $"{request.DisplayName} is approved, but all 16 guest slots are in use. Remove a guest in Settings › Guests to add them.";
            }

            slot = new CreatorConfiguration { Name = $"Guest {configuration.Creators.Count + 1}" };
            configuration.Creators.Add(slot);
        }

        var previousName = slot.Name;
        var name = request.DisplayName.Trim();
        if (name.Length > 0 && !configuration.Creators.Any(creator => !ReferenceEquals(creator, slot)
            && string.Equals(creator.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            RenameGuestReferences(configuration, previousName, name);
            slot.Name = name;
        }

        slot.RelayClientId = request.ClientId;
        try
        {
            configuration.Validate();
            App.ConfigurationStore!.Save(configuration);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return $"{request.DisplayName} is approved, but their guest slot could not be saved: {exception.Message}";
        }

        return string.IsNullOrWhiteSpace(slot.SrtUrl)
            ? $"{slot.Name} is approved and has their own guest slot. Add their camera feed address in Settings › Guests; it connects as soon as they start sending."
            : $"{slot.Name} is approved; their saved feed connects as soon as they start sending.";
    }

    private void RenderSection(string section)
    {
        string? settingsFocus = null;
        if (section.StartsWith("Settings:", StringComparison.Ordinal))
        {
            settingsFocus = section["Settings:".Length..];
            section = "Settings";
        }

        section = section switch
        {
            "Go Live" or "Live Production" => "Studio",
            "Stream Sources" or "Recording" or "Scene Manager" or "Audio Mixer" or "Creator Management" => "Settings",
            _ => section,
        };
        if (section is not ("Studio" or "Settings" or "Remote Sessions"))
        {
            section = "Studio";
        }

        _currentSection = section;
        UpdatePreviewVisibility();
        PageContent.Children.Clear();
        PageScrollViewer.Visibility = section == "Studio" ? Visibility.Collapsed : Visibility.Visible;
        StudioWorkspace.Visibility = section == "Studio" ? Visibility.Visible : Visibility.Collapsed;
        if (App.Configuration is null)
        {
            AddHeader("VortexDQ Studio needs attention", "The saved configuration could not be loaded.");
            AddMessage(App.StartupError ?? "No configuration is available.", InfoBarSeverity.Error);
            return;
        }

        if (section == "Studio")
        {
            RenderStudio();
            return;
        }

        if (section == "Settings")
        {
            AddHeader("Settings", "Everyday settings first. Technical options live under Advanced Settings.");
        }
        else
        {
            AddHeader("Invite your crew in seconds.", "Connect once, share a one-time code, then approve guests.");
        }

        switch (section)
        {
            case "Settings":
                RenderSettings(settingsFocus);
                break;
            case "Remote Sessions":
                RenderRemoteSessions();
                break;
        }
    }

    private async void StudioCanvasEditor_SourceAddRequested(
        object? sender,
        SceneLayerAddRequestedEventArgs args)
    {
        var configuration = App.Configuration!;
        var activeScene = configuration.Scenes.First(scene =>
            string.Equals(scene.Name, configuration.ActiveSceneName, StringComparison.OrdinalIgnoreCase));
        if (activeScene.Layers.Count >= 64)
        {
            AddMessage("A scene can contain at most 64 layers.", InfoBarSeverity.Warning);
            return;
        }

        var layer = new StudioSceneLayerConfiguration
        {
            Type = args.Type,
            Name = args.Type switch
            {
                "webcam" => CreateCanvasLayerName(activeScene.Layers, "Webcam"),
                "guest" => CreateCanvasLayerName(activeScene.Layers, "Guest"),
                "text" => CreateCanvasLayerName(activeScene.Layers, "Text"),
                "symbol" => CreateCanvasLayerName(activeScene.Layers, "Symbol"),
                "image" => CreateCanvasLayerName(activeScene.Layers, "Image"),
                "video" => CreateCanvasLayerName(activeScene.Layers, "Video"),
                "screen" => CreateCanvasLayerName(activeScene.Layers, "Screen capture"),
                "game" => CreateCanvasLayerName(activeScene.Layers, "Game capture"),
                "timer" => CreateCanvasLayerName(activeScene.Layers, "Timer"),
                _ => throw new ArgumentOutOfRangeException(nameof(args), "Unsupported canvas source type."),
            },
            X = args.Type == "webcam" ? 750 : 300,
            Y = args.Type == "webcam" ? 750 : 300,
            Width = args.Type == "webcam" ? 250 : 400,
            Height = args.Type == "webcam" ? 250 : 200,
            Text = args.Type switch
            {
                "text" => "Text",
                "symbol" => "+",
                _ => "",
            },
        };

        if (args.Type == "guest")
        {
            // Choose which guest this tile shows: connected guests first, then configured ones.
            var guestNames = (App.Production?.LiveGuests.Select(live => live.DisplayName) ?? [])
                .Concat(configuration.Creators.Where(creator => !string.IsNullOrWhiteSpace(creator.SrtUrl)).Select(creator => creator.Name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (guestNames.Count == 0)
            {
                AddMessage("No guest is connected yet. Invite a guest and approve them, then add the guest source and pick them.", InfoBarSeverity.Warning);
                return;
            }

            var guestName = guestNames[0];
            if (guestNames.Count > 1)
            {
                var choice = new ComboBox { Header = "Guest shown in this tile", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
                foreach (var candidate in guestNames)
                {
                    choice.Items.Add(candidate);
                }

                choice.SelectedIndex = 0;
                var pick = new ContentDialog
                {
                    Title = "Add a guest",
                    Content = choice,
                    PrimaryButtonText = "Add",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = Content.XamlRoot,
                };
                if (await pick.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                guestName = guestNames[Math.Max(0, choice.SelectedIndex)];
            }

            layer.SourceName = guestName;
        }
        else if (args.Type == "image")
        {
            var picker = new FileOpenPicker();
            foreach (var extension in new[] { ".png", ".jpg", ".jpeg", ".bmp", ".webp" })
            {
                picker.FileTypeFilter.Add(extension);
            }

            try
            {
                WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
                var file = await picker.PickSingleFileAsync();
                if (file is null)
                {
                    return;
                }

                var extension = Path.GetExtension(file.Name).ToLowerInvariant();
                var assetDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "VortexDQ",
                    "StudioAssets");
                Directory.CreateDirectory(assetDirectory);
                layer.ImagePath = Path.Combine(assetDirectory, $"{Guid.NewGuid():N}{extension}");
                File.Copy(file.Path, layer.ImagePath);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException
                    or InvalidOperationException or COMException)
            {
                AddMessage($"Could not import the image: {exception.Message}", InfoBarSeverity.Error);
                return;
            }
        }
        else if (args.Type == "video")
        {
            var picker = new FileOpenPicker();
            foreach (var extension in new[] { ".mp4", ".mov", ".mkv", ".webm", ".avi" })
            {
                picker.FileTypeFilter.Add(extension);
            }

            try
            {
                WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
                var file = await picker.PickSingleFileAsync();
                if (file is null)
                {
                    return;
                }

                layer.MediaPath = file.Path;
            }
            catch (Exception exception) when (
                exception is InvalidOperationException or COMException)
            {
                AddMessage($"Could not select the video: {exception.Message}", InfoBarSeverity.Error);
                return;
            }
        }
        else if (args.Type is "screen" or "game")
        {
            var isDesktopCapture = string.Equals(
                activeScene.CaptureTarget,
                "desktop",
                StringComparison.OrdinalIgnoreCase);
            if ((args.Type == "screen") != isDesktopCapture)
            {
                AddMessage(
                    args.Type == "screen"
                        ? "Choose desktop as the scene capture target before adding a screen-capture layer."
                        : "Choose a window as the scene capture target before adding a game/window-capture layer.",
                    InfoBarSeverity.Warning);
                return;
            }

            layer.SourceName = activeScene.CaptureTarget;
        }

        StudioCanvasEditor.AddLayer(layer);
    }

    private static string GetPublishTokenAccount(string host, int port, string streamName)
    {
        var normalized = $"{host.Trim().Trim('[', ']').ToLowerInvariant()}:{port}:{streamName}";
        return $"stream-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))}";
    }

    private static string GetSavedPublishToken(string host, int port, string streamName)
    {
        const string service = "VortexDQ Studio Media Publish Tokens";
        var account = GetPublishTokenAccount(host, port, streamName);
        var token = App.Credentials.Get(service, account);
        if (!string.IsNullOrWhiteSpace(token))
        {
            return token;
        }

        var legacyAccount = $"{host}:{port}:{streamName}";
        token = App.Credentials.Get(service, legacyAccount);
        if (!string.IsNullOrWhiteSpace(token))
        {
            App.Credentials.Set(service, account, token);
            App.Credentials.Delete(service, legacyAccount);
        }

        return token ?? "";
    }

    private void ShowOperationMessage(string message, InfoBarSeverity severity)
    {
        if (_currentSection == "Studio")
        {
            ShowStudioMessage(message, severity);
        }
        else
        {
            AddMessage(message, severity);
        }
    }

    private void ShowStudioMessage(string message, InfoBarSeverity severity)
    {
        // With status notifications off, only warnings and errors interrupt the Studio.
        if (App.Configuration?.Interface.Notifications == false
            && severity is InfoBarSeverity.Informational or InfoBarSeverity.Success)
        {
            return;
        }

        StudioInfoBar.Title = severity switch
        {
            InfoBarSeverity.Success => "Ready",
            InfoBarSeverity.Warning => "Check this",
            InfoBarSeverity.Error => "Action failed",
            _ => "Studio",
        };
        StudioInfoBar.Message = message;
        StudioInfoBar.Severity = severity;
        StudioInfoBar.IsOpen = true;
    }

    private async Task OpenChatAsync()
    {
        var messages = new StackPanel { Spacing = 8 };
        var transcript = new ScrollViewer
        {
            Content = messages,
            MaxHeight = 340,
            MinHeight = 180,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var status = Body("");
        var input = new TextBox
        {
            PlaceholderText = "Write a message (Enter sends, Shift+Enter for a new line)",
            AcceptsReturn = true,
            MaxLength = 1000,
            MinHeight = 54,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var send = ActionButton("Send", null, true);
        send.VerticalAlignment = VerticalAlignment.Bottom;
        // The message box takes the row's width (in a horizontal StackPanel it collapsed to nothing).
        var composer = new Grid { ColumnSpacing = 8, MinWidth = 420 };
        composer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        composer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(send, 1);
        composer.Children.Add(input);
        composer.Children.Add(send);
        var dialog = new ContentDialog
        {
            Title = "Live chat",
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    status,
                    transcript,
                    composer,
                },
            },
            PrimaryButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };

        void RefreshChat()
        {
            messages.Children.Clear();
            // Guest chat and YouTube chat together, oldest first. (This used to show the on-stream
            // overlay's copy, which is only filled while live, so messages never appeared.)
            var lines = App.RelayInvitations.ChatMessages
                .Select(message => new BroadcastChatLine(message.SenderName, message.Text, message.SentAt))
                .Concat(App.YouTubeChat.Messages)
                .OrderBy(message => message.SentAt)
                .TakeLast(200);
            foreach (var message in lines)
            {
                messages.Children.Add(new Border
                {
                    Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                    Padding = new Thickness(10),
                    Child = new TextBlock
                    {
                        Text = $"{message.SenderName}  ·  {message.SentAt.LocalDateTime:t}\n{message.Text}",
                        TextWrapping = TextWrapping.Wrap,
                    },
                });
            }

            var participants = App.RelayInvitations.ChatParticipants;
            var relayStatus = !App.RelayInvitations.IsConnected
                ? "Connect to the relay before sending messages."
                : participants.Count == 0
                    ? "Invite and approve a guest to start chatting."
                    : $"{participants.Count} relay participant(s) approved in this app session. Messages stay in memory only.";
            status.Text = $"{relayStatus}\n{App.YouTubeChat.Status}";
            send.IsEnabled = App.RelayInvitations.IsConnected && participants.Count > 0;
            transcript.ChangeView(null, transcript.ExtentHeight, null);
        }

        void OnChatMessagesChanged(IReadOnlyList<RelayChatMessage> _)
        {
            App.DispatcherQueue.TryEnqueue(RefreshChat);
        }

        void OnYouTubeMessagesChanged(IReadOnlyList<BroadcastChatLine> _)
        {
            App.DispatcherQueue.TryEnqueue(RefreshChat);
        }

        void OnChatParticipantsChanged(IReadOnlyList<RelayChatParticipant> _)
        {
            App.DispatcherQueue.TryEnqueue(RefreshChat);
        }

        void OnRelayStatusChanged(string _, string __)
        {
            App.DispatcherQueue.TryEnqueue(RefreshChat);
        }

        App.RelayInvitations.ChatMessagesChanged += OnChatMessagesChanged;
        App.RelayInvitations.ChatParticipantsChanged += OnChatParticipantsChanged;
        App.RelayInvitations.StatusChanged += OnRelayStatusChanged;
        App.YouTubeChat.MessagesChanged += OnYouTubeMessagesChanged;
        input.PreviewKeyDown += (_, keyArgs) =>
        {
            var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (keyArgs.Key == Windows.System.VirtualKey.Enter && !shift && send.IsEnabled)
            {
                keyArgs.Handled = true;
                SendNow();
            }
        };

        async void SendNow()
        {
            if (string.IsNullOrWhiteSpace(input.Text))
            {
                return;
            }

            send.IsEnabled = false;
            try
            {
                await App.RelayInvitations.SendChatMessageAsync(input.Text);
                input.Text = "";
                RefreshChat();
            }
            catch (Exception exception) when (
                exception is InvalidOperationException or InvalidDataException or IOException
                    or System.Net.WebSockets.WebSocketException)
            {
                status.Text = exception.Message;
            }
            finally
            {
                send.IsEnabled = App.RelayInvitations.IsConnected
                    && App.RelayInvitations.ChatParticipants.Count > 0;
            }
        }

        send.Click += (_, _) => SendNow();

        RefreshChat();
        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            App.RelayInvitations.ChatMessagesChanged -= OnChatMessagesChanged;
            App.RelayInvitations.ChatParticipantsChanged -= OnChatParticipantsChanged;
            App.RelayInvitations.StatusChanged -= OnRelayStatusChanged;
            App.YouTubeChat.MessagesChanged -= OnYouTubeMessagesChanged;
        }
    }

    private static StudioSceneLayerConfiguration CloneSceneLayer(StudioSceneLayerConfiguration layer) => new()
    {
        Id = layer.Id,
        Type = layer.Type,
        Name = layer.Name,
        X = layer.X,
        Y = layer.Y,
        Width = layer.Width,
        Height = layer.Height,
        RotationDegrees = layer.RotationDegrees,
        CropLeft = layer.CropLeft,
        CropTop = layer.CropTop,
        CropRight = layer.CropRight,
        CropBottom = layer.CropBottom,
        Text = layer.Text,
        SourceName = layer.SourceName,
        ImagePath = layer.ImagePath,
        MediaPath = layer.MediaPath,
        TimerMode = layer.TimerMode,
        DurationSeconds = layer.DurationSeconds,
    };

    private static string CreateCanvasLayerName(
        IReadOnlyCollection<StudioSceneLayerConfiguration> layers,
        string prefix)
    {
        var index = 1;
        var candidate = prefix;
        while (layers.Any(layer =>
            string.Equals(layer.Name, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            candidate = $"{prefix} {index++}";
        }

        return candidate.Length <= 64 ? candidate : candidate[..64];
    }

    private (Slider Gain, ToggleSwitch Mute, TextBlock Value) AddMixerChannel(
        Panel card,
        string title,
        int gainDb,
        bool muted,
        double minimum,
        double maximum)
    {
        var row = new StackPanel { Spacing = 6, Margin = new Thickness(0, 6, 0, 10) };
        row.Children.Add(Body(title));
        var slider = new Slider
        {
            Minimum = minimum,
            Maximum = maximum,
            StepFrequency = 1,
            Value = gainDb,
        };
        var value = Body($"{gainDb:+#;-#;0} dB");
        slider.ValueChanged += (_, args) => value.Text = $"{(int)Math.Round(args.NewValue):+#;-#;0} dB";
        var mute = new ToggleSwitch
        {
            Header = "Mute",
            IsOn = muted,
            OffContent = "On",
            OnContent = "Muted",
        };
        row.Children.Add(slider);
        row.Children.Add(value);
        row.Children.Add(mute);
        card.Children.Add(row);
        return (slider, mute, value);
    }

    private void RenderBroadcastSettings()
    {
        var broadcast = App.Configuration!.Broadcast;
        var advanced = App.Configuration!.Interface.ShowAdvancedSettings;
        var card = AddCard("Where to stream");
        card.Children.Add(Body(
            "Choose a platform, then either connect its account or paste a complete RTMP(S) publish URL. OAuth is optional when you provide the URL. Create the broadcast on the platform before going live."));
        var platforms = new[]
        {
            new BroadcastPlatformChoice("vortexdq", "VortexDQ relay", "srt", ""),
            new BroadcastPlatformChoice("youtube", "YouTube Live", "rtmps", "rtmps://a.rtmps.youtube.com/live2"),
            new BroadcastPlatformChoice("twitch", "Twitch", "rtmps", TwitchStreamingService.StreamServerUrl),
            new BroadcastPlatformChoice("custom", "Other RTMP platform", "rtmp", ""),
        };
        var platform = AddComboBox(card, "Streaming platform");
        foreach (var choice in platforms)
        {
            platform.Items.Add(choice);
        }

        var inferredPlatform = string.IsNullOrWhiteSpace(broadcast.Platform)
            ? broadcast.Protocol == "srt" ? "vortexdq" : "custom"
            : broadcast.Platform;
        platform.SelectedItem = platforms.First(choice =>
            string.Equals(choice.Platform, inferredPlatform, StringComparison.Ordinal));
        var protocol = AddComboBox(card, "Publishing protocol");
        protocol.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        var protocols = new[]
        {
            new BroadcastProtocolChoice("srt", "SRT · MediaMTX"),
            new BroadcastProtocolChoice("rtmp", "RTMP"),
            new BroadcastProtocolChoice("rtmps", "RTMPS · encrypted transport"),
        };
        foreach (var choice in protocols)
        {
            protocol.Items.Add(choice);
        }

        var initialProtocol = platform.SelectedItem is BroadcastPlatformChoice selectedPlatform
            ? selectedPlatform.Protocol
            : broadcast.Protocol;
        protocol.SelectedItem = protocols.First(choice =>
            string.Equals(choice.Protocol, initialProtocol, StringComparison.Ordinal));

        var srtFields = new StackPanel { Spacing = 14 };
        var host = new PasswordBox
        {
            Header = "Media server host",
            Password = App.Credentials.Get("VortexDQ Studio Media Server", "default") ?? "srt.vortexdq.com",
            PlaceholderText = "srt.vortexdq.com",
            PasswordRevealMode = PasswordRevealMode.Hidden,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        srtFields.Children.Add(host);
        var port = AddNumberField(srtFields, "SRT port", broadcast.Port, 1, 65535);
        var streamName = AddTextField(srtFields, "Stream name", broadcast.StreamName);
        var token = new PasswordBox
        {
            Header = "Publish-only token",
            PlaceholderText = "Leave empty to keep the saved token",
        };
        srtFields.Children.Add(token);
        srtFields.Children.Add(Body("SRT host and token are stored in Windows Credential Manager."));
        card.Children.Add(srtFields);

        var savedDirectUrl = "";
        var savedStreamKey = "";
        try
        {
            savedDirectUrl = GetSavedDirectCredential(
                "VortexDQ Studio Direct Stream URLs",
                inferredPlatform,
                legacyDirectCredentials: string.IsNullOrWhiteSpace(broadcast.Platform));
            savedStreamKey = GetSavedDirectCredential(
                "VortexDQ Studio Direct Stream Keys",
                inferredPlatform,
                legacyDirectCredentials: string.IsNullOrWhiteSpace(broadcast.Platform));
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            AddMessage($"Unable to read the saved direct-stream credentials: {exception.Message}", InfoBarSeverity.Error);
        }

        var directFields = new StackPanel { Spacing = 14 };
        var directEndpointFields = new StackPanel { Spacing = 14 };
        var directUrl = new PasswordBox
        {
            Header = "RTMP/RTMPS server URL",
            Password = savedDirectUrl,
            PlaceholderText = "rtmps://server.example/live",
            PasswordRevealMode = PasswordRevealMode.Hidden,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        directEndpointFields.Children.Add(directUrl);
        var streamKey = new PasswordBox
        {
            Header = "Stream key",
            Password = savedStreamKey,
            PlaceholderText = "Paste the key provided by the platform",
            PasswordRevealMode = PasswordRevealMode.Hidden,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        directEndpointFields.Children.Add(streamKey);
        directFields.Children.Add(directEndpointFields);
        var initialPlatformUrl = platform.SelectedItem is BroadcastPlatformChoice initialPlatform
            ? initialPlatform.ServerUrl
            : "";
        var hasSavedFullPublishUrl = string.IsNullOrWhiteSpace(savedStreamKey)
            && !string.IsNullOrWhiteSpace(savedDirectUrl)
            && !string.Equals(savedDirectUrl, initialPlatformUrl, StringComparison.OrdinalIgnoreCase);
        var fullPublishUrlToggle = new ToggleSwitch
        {
            Header = "Paste a complete stream URL (includes the key)",
            IsOn = hasSavedFullPublishUrl,
            OffContent = "Separate server and key",
            OnContent = "Complete URL",
        };
        directFields.Children.Add(fullPublishUrlToggle);
        var fullPublishUrl = new PasswordBox
        {
            Header = "Complete RTMP/RTMPS publish URL",
            PlaceholderText = "rtmps://server.example/live/your-stream-key",
            Password = hasSavedFullPublishUrl ? savedDirectUrl : "",
            PasswordRevealMode = PasswordRevealMode.Hidden,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = hasSavedFullPublishUrl ? Visibility.Visible : Visibility.Collapsed,
        };
        directEndpointFields.Visibility = fullPublishUrlToggle.IsOn
            ? Visibility.Collapsed
            : Visibility.Visible;
        directFields.Children.Add(fullPublishUrl);
        fullPublishUrlToggle.Toggled += (_, _) =>
        {
            directEndpointFields.Visibility = fullPublishUrlToggle.IsOn
                ? Visibility.Collapsed
                : Visibility.Visible;
            fullPublishUrl.Visibility = fullPublishUrlToggle.IsOn
                ? Visibility.Visible
                : Visibility.Collapsed;
        };
        directFields.Children.Add(Body(
            "Paste the complete URL once and save; VortexDQ securely remembers and reuses it, with no Google/Twitch OAuth. Or enter the server URL and key separately. Create the broadcast in the platform dashboard first. Credentials are hidden and stored in Windows Credential Manager, not config.json."));
        card.Children.Add(directFields);

        void SetProtocolFields()
        {
            var isSrt = protocol.SelectedItem is BroadcastProtocolChoice selected
                && selected.Protocol == "srt";
            srtFields.Visibility = isSrt ? Visibility.Visible : Visibility.Collapsed;
            directFields.Visibility = isSrt ? Visibility.Collapsed : Visibility.Visible;
        }

        protocol.SelectionChanged += (_, _) => SetProtocolFields();
        SetProtocolFields();

        var resolution = AddComboBox(card, "Broadcast resolution");
        resolution.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        var resolutions = new[]
        {
            new VideoResolutionChoice("720p", 1280, 720),
            new VideoResolutionChoice("1080p", 1920, 1080),
            new VideoResolutionChoice("1440p", 2560, 1440),
            new VideoResolutionChoice("4K", 3840, 2160),
        };
        foreach (var choice in resolutions)
        {
            resolution.Items.Add(choice);
        }

        // The saved values are always offered, so saving the stream setup never changes them.
        var savedResolution = resolutions.FirstOrDefault(choice =>
            choice.Width == broadcast.Width && choice.Height == broadcast.Height);
        if (savedResolution is null)
        {
            savedResolution = new VideoResolutionChoice($"{broadcast.Width}×{broadcast.Height} (custom)", broadcast.Width, broadcast.Height);
            resolution.Items.Add(savedResolution);
        }

        resolution.SelectedItem = savedResolution;
        var frameRate = AddComboBox(card, "Broadcast frame rate");
        frameRate.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        var frameRates = new[] { 30, 60, 120, 144, 165, 240 };
        foreach (var value in frameRates.Append(broadcast.Fps).Distinct().Order())
        {
            frameRate.Items.Add($"{value} fps");
        }

        frameRate.SelectedItem = $"{broadcast.Fps} fps";

        var bitrate = AddNumberField(card, "Video bitrate (kbps)", broadcast.VideoBitrateKbps, 2500, 50000);
        bitrate.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        if (advanced)
        {
            card.Children.Add(Body("Custom values replace the Stream quality preset. Actual performance depends on capture refresh rate, GPU/CPU load, platform limits and upload capacity."));
        }
        var chatOverlay = new ToggleSwitch
        {
            Header = "Show relay chat on the broadcast",
            IsOn = broadcast.ChatOverlayEnabled,
            OffContent = "Off",
            OnContent = "On",
        };
        card.Children.Add(chatOverlay);
        card.Children.Add(Body(
            "The latest invited-guest relay messages appear in a readable overlay at the lower-left of the outgoing video."));
        var includeYouTubeChat = new ToggleSwitch
        {
            Header = "Include YouTube Live chat on the broadcast",
            IsOn = broadcast.YouTubeChatEnabled,
            OffContent = "Off",
            OnContent = "On",
        };
        card.Children.Add(includeYouTubeChat);
        var youtubeClientId = AddTextField(
            card,
            "Developer override: Google OAuth client ID (leave empty to use VortexDQ's)",
            broadcast.YouTubeOAuthClientId);
        youtubeClientId.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        var youtubeSetup = new StackPanel { Spacing = 12 };
        var youtubeMode = AddComboBox(youtubeSetup, "YouTube broadcast");
        youtubeMode.Items.Add("Create a new broadcast");
        youtubeMode.Items.Add("Select an upcoming broadcast");
        youtubeMode.SelectedIndex = 0;

        var youtubeMetadata = new StackPanel { Spacing = 12 };
        var youtubeTitle = AddTextField(youtubeMetadata, "Title", "My Broadcast");
        var youtubeDescription = new TextBox
        {
            Header = "Description",
            AcceptsReturn = true,
            MinHeight = 84,
            MaxLength = 5000,
            TextWrapping = TextWrapping.Wrap,
        };
        youtubeMetadata.Children.Add(youtubeDescription);
        var youtubePrivacy = AddComboBox(youtubeMetadata, "Privacy");
        var privacyChoices = new[]
        {
            new YouTubePrivacyChoice("public", "Public"),
            new YouTubePrivacyChoice("unlisted", "Unlisted"),
            new YouTubePrivacyChoice("private", "Private"),
        };
        foreach (var choice in privacyChoices)
        {
            youtubePrivacy.Items.Add(choice);
        }

        youtubePrivacy.SelectedItem = privacyChoices[0];
        var youtubeCategory = AddComboBox(youtubeMetadata, "Category");
        var categoryChoices = new[]
        {
            new YouTubeCategoryChoice("20", "Gaming"),
            new YouTubeCategoryChoice("22", "People & Blogs"),
            new YouTubeCategoryChoice("24", "Entertainment"),
            new YouTubeCategoryChoice("10", "Music"),
            new YouTubeCategoryChoice("27", "Education"),
        };
        foreach (var choice in categoryChoices)
        {
            youtubeCategory.Items.Add(choice);
        }

        youtubeCategory.SelectedItem = categoryChoices[0];
        var madeForKids = new ToggleSwitch
        {
            Header = "This video is made for kids",
            IsOn = false,
            OffContent = "No",
            OnContent = "Yes",
        };
        youtubeMetadata.Children.Add(madeForKids);
        youtubeSetup.Children.Add(youtubeMetadata);

        var upcomingBroadcasts = AddComboBox(youtubeSetup, "Upcoming broadcast");
        upcomingBroadcasts.Visibility = Visibility.Collapsed;
        var youtubeStatus = Body(
            App.YouTubeLiveBroadcast.IsAuthorized
                ? "Google account connected for YouTube Live."
                : "Sign in with Google to create or prepare a YouTube broadcast.");
        youtubeSetup.Children.Add(youtubeStatus);
        var connectGoogle = ActionButton("Connect Google for YouTube Live", null);
        var loadUpcoming = ActionButton("Load upcoming broadcasts", null);
        var prepareYouTube = ActionButton("Create broadcast and prepare stream", null, true);
        var prepareExistingYouTube = ActionButton("Use selected broadcast", null, true);
        var youtubeActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { connectGoogle, loadUpcoming, prepareYouTube, prepareExistingYouTube },
        };
        youtubeSetup.Children.Add(youtubeActions);
        loadUpcoming.Visibility = Visibility.Collapsed;
        prepareExistingYouTube.Visibility = Visibility.Collapsed;
        youtubeMode.SelectionChanged += (_, _) =>
        {
            var useUpcoming = youtubeMode.SelectedIndex == 1;
            youtubeMetadata.Visibility = useUpcoming ? Visibility.Collapsed : Visibility.Visible;
            upcomingBroadcasts.Visibility = useUpcoming ? Visibility.Visible : Visibility.Collapsed;
            loadUpcoming.Visibility = useUpcoming ? Visibility.Visible : Visibility.Collapsed;
            prepareYouTube.Visibility = useUpcoming ? Visibility.Collapsed : Visibility.Visible;
            prepareExistingYouTube.Visibility = useUpcoming ? Visibility.Visible : Visibility.Collapsed;
        };
        card.Children.Add(youtubeSetup);

        var twitchSetup = new StackPanel { Spacing = 12 };
        var twitchClientId = AddTextField(
            twitchSetup,
            "Developer override: Twitch client ID (leave empty to use VortexDQ's)",
            broadcast.TwitchOAuthClientId);
        twitchClientId.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        twitchSetup.Children.Add(Body(
            "VortexDQ asks Twitch only for permission to read your stream key and keeps it in Windows Credential Manager."));
        var twitchStatus = Body(
            App.TwitchStreaming.IsConnected
                ? "Twitch account is connected."
                : "Sign in to Twitch to securely retrieve your channel's stream key.");
        twitchSetup.Children.Add(twitchStatus);
        var connectTwitch = ActionButton("Login with Twitch and prepare stream", null, true);
        var disconnectTwitch = ActionButton("Disconnect Twitch", null);
        twitchSetup.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { connectTwitch, disconnectTwitch },
        });
        card.Children.Add(twitchSetup);

        var platformGuidance = Body("");
        card.Children.Add(platformGuidance);
        _youtubeChatStatus = Body(App.YouTubeChat.Status);
        card.Children.Add(_youtubeChatStatus);
        var connectYouTube = ActionButton("Connect YouTube chat", null);
        connectYouTube.Click += async (_, _) =>
        {
            try
            {
                broadcast.YouTubeOAuthClientId = youtubeClientId.Text.Trim();
                broadcast.YouTubeChatEnabled = includeYouTubeChat.IsOn;
                App.Configuration!.Validate();
                App.ConfigurationStore!.Save(App.Configuration);
                await App.YouTubeChat.AuthorizeAsync(VortexDQStudio.Accounts.OAuthClients.Google(broadcast.YouTubeOAuthClientId));
                _youtubeChatStatus.Text = App.YouTubeChat.Status;
                AddMessage("YouTube Live chat authorized and ready for an active broadcast.", InfoBarSeverity.Success);
            }
            catch (Exception exception) when (
                exception is ArgumentException or InvalidDataException or InvalidOperationException
                    or HttpRequestException or IOException or UnauthorizedAccessException
                    or System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                _youtubeChatStatus.Text = exception.Message;
                AddMessage(exception.Message, InfoBarSeverity.Error);
            }
        };
        var disconnectYouTube = ActionButton("Disconnect YouTube chat", null);
        disconnectYouTube.Click += async (_, _) =>
        {
            try
            {
                await App.YouTubeChat.DisconnectAsync();
                _youtubeChatStatus.Text = App.YouTubeChat.Status;
                AddMessage("YouTube account disconnected.", InfoBarSeverity.Success);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                _youtubeChatStatus.Text = exception.Message;
                AddMessage(exception.Message, InfoBarSeverity.Error);
            }
        };
        card.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { connectYouTube, disconnectYouTube },
        });
        var currentDirectPlatform = (string?)null;
        var currentPlatformHasFullPublishUrl = false;

        void SetPlatformFields()
        {
            if (currentDirectPlatform is not null
                && (currentDirectPlatform is "youtube" or "twitch" or "custom"))
            {
                var previousAccount = GetDirectCredentialAccount(currentDirectPlatform);
                if (fullPublishUrlToggle.IsOn)
                {
                    SaveDirectCredential(
                        "VortexDQ Studio Direct Stream URLs",
                        previousAccount,
                        fullPublishUrl.Password.Trim());
                    App.Credentials.Delete("VortexDQ Studio Direct Stream Keys", previousAccount);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(directUrl.Password))
                    {
                        SaveDirectCredential(
                            "VortexDQ Studio Direct Stream URLs",
                            previousAccount,
                            directUrl.Password.Trim());
                    }

                    if (!string.IsNullOrWhiteSpace(streamKey.Password))
                    {
                        SaveDirectCredential(
                            "VortexDQ Studio Direct Stream Keys",
                            previousAccount,
                            streamKey.Password.Trim());
                    }
                    else if (currentPlatformHasFullPublishUrl)
                    {
                        App.Credentials.Delete("VortexDQ Studio Direct Stream Keys", previousAccount);
                    }
                }
            }

            if (platform.SelectedItem is not BroadcastPlatformChoice selectedPlatform)
            {
                return;
            }

            currentDirectPlatform = selectedPlatform.Platform;
            protocol.SelectedItem = protocols.First(choice =>
                string.Equals(choice.Protocol, selectedPlatform.Protocol, StringComparison.Ordinal));
            directUrl.PlaceholderText = selectedPlatform.Platform switch
            {
                "youtube" => "rtmps://a.rtmps.youtube.com/live2",
                "twitch" => TwitchStreamingService.StreamServerUrl,
                _ => "rtmps://server.example/live",
            };
            var platformUrl = GetSavedDirectCredential(
                "VortexDQ Studio Direct Stream URLs",
                selectedPlatform.Platform,
                legacyDirectCredentials: selectedPlatform.Platform == inferredPlatform
                    && string.IsNullOrWhiteSpace(broadcast.Platform));
            var platformKey = GetSavedDirectCredential(
                "VortexDQ Studio Direct Stream Keys",
                selectedPlatform.Platform,
                legacyDirectCredentials: selectedPlatform.Platform == inferredPlatform
                    && string.IsNullOrWhiteSpace(broadcast.Platform));
            var hasFullPublishUrl = string.IsNullOrWhiteSpace(platformKey)
                && !string.IsNullOrWhiteSpace(platformUrl)
                && !string.Equals(platformUrl, selectedPlatform.ServerUrl, StringComparison.OrdinalIgnoreCase);
            currentPlatformHasFullPublishUrl = hasFullPublishUrl;
            fullPublishUrlToggle.IsOn = hasFullPublishUrl;
            fullPublishUrl.Password = hasFullPublishUrl ? platformUrl : "";
            directUrl.Password = platformUrl;
            streamKey.Password = platformKey;
            if (!hasFullPublishUrl && string.IsNullOrWhiteSpace(directUrl.Password))
            {
                directUrl.Password = selectedPlatform.ServerUrl;
            }

            youtubeSetup.Visibility = selectedPlatform.Platform == "youtube"
                ? Visibility.Visible
                : Visibility.Collapsed;
            twitchSetup.Visibility = selectedPlatform.Platform == "twitch"
                ? Visibility.Visible
                : Visibility.Collapsed;
            platformGuidance.Text = selectedPlatform.Platform switch
            {
                "youtube" => "Connect Google to create/select a broadcast here, or paste a complete publish URL from YouTube Studio without signing in. Create and prepare the broadcast before going live.",
                "twitch" => "Log in to fetch your stream key, or paste a complete publish URL without signing in. Twitch starts the broadcast when VortexDQ begins sending video.",
                "custom" => "Create the broadcast on your platform, then paste its complete publish URL or enter the server URL and key separately.",
                _ => "The VortexDQ relay uses an SRT publish token configured below.",
            };
            SetProtocolFields();
        }

        platform.SelectionChanged += (_, _) =>
        {
            try
            {
                SetPlatformFields();
            }
            catch (Exception exception) when (
                exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                AddMessage($"Could not switch platform credentials: {exception.Message}", InfoBarSeverity.Error);
            }
        };
        SetPlatformFields();

        card.Children.Add(Body(
            "More platforms: stream to YouTube, Twitch, Kick, Facebook and more at the same time. Pick the platform and paste its stream key; nothing else is needed. One platform failing never stops the others, and a platform without a key is simply skipped. Every platform uses your upload: allow the stream's bitrate once per platform."));
        var destinationRowsPanel = new StackPanel { Spacing = 12 };
        var destinationRows = new List<MultistreamRow>();
        var savedDestinationIds = broadcast.AdditionalDestinations
            .Select(destination => destination.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        void AddDestinationRow(BroadcastDestinationConfiguration destination)
        {
            string savedUrl;
            try
            {
                savedUrl = App.Credentials.Get(
                    "VortexDQ Studio Multistream URLs",
                    GetMultistreamCredentialAccount(destination.Id)) ?? "";
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                AddMessage($"Unable to read the saved stream key for {destination.Name}: {exception.Message}", InfoBarSeverity.Error);
                savedUrl = "";
            }

            // Destinations saved before platforms existed: work out the platform from the URL.
            if (destination.Platform == VortexDQStudio.Studio.StreamingPlatforms.Custom && savedUrl.Length > 0)
            {
                destination.Platform = VortexDQStudio.Studio.StreamingPlatforms.Detect(savedUrl);
            }

            var (savedServer, savedKey) = VortexDQStudio.Studio.StreamingPlatforms.Split(savedUrl, destination.Platform);
            var row = new StackPanel { Spacing = 8 };
            var platformPicker = new ComboBox { Header = "Platform", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var choice in VortexDQStudio.Studio.StreamingPlatforms.All)
            {
                platformPicker.Items.Add(choice.Name);
            }

            var catalog = VortexDQStudio.Studio.StreamingPlatforms.All;
            platformPicker.SelectedIndex = Math.Max(0, catalog.ToList().FindIndex(choice => choice.Id == destination.Platform));
            var name = new TextBox { Header = "Name shown in Studio", Text = destination.Name, MaxLength = 64, HorizontalAlignment = HorizontalAlignment.Stretch };
            var key = new PasswordBox
            {
                Header = "Stream key",
                Password = savedKey,
                PlaceholderText = "Paste the stream key from the platform",
                PasswordRevealMode = PasswordRevealMode.Peek,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            var server = new TextBox
            {
                Header = "Server URL (from the platform)",
                Text = savedServer,
                PlaceholderText = "rtmp://… or rtmps://…",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            var help = Body("");
            var enabled = new ToggleSwitch { Header = "Stream to this platform", IsOn = destination.Enabled };
            var remove = ActionButton("Remove", null);
            row.Children.Add(platformPicker);
            row.Children.Add(key);
            row.Children.Add(server);
            row.Children.Add(help);
            row.Children.Add(name);
            row.Children.Add(enabled);
            row.Children.Add(remove);
            var entry = new MultistreamRow(destination, platformPicker, name, key, server, enabled, row);

            void ShowPlatform()
            {
                var choice = catalog[Math.Max(0, platformPicker.SelectedIndex)];
                server.Visibility = choice.NeedsServerUrl ? Visibility.Visible : Visibility.Collapsed;
                help.Text = $"Where to find it: {choice.KeyHelp}.";
                // Keep a name the creator typed; otherwise follow the platform, numbered when the
                // same platform is in the list twice ("YouTube", "YouTube 2"): names must be unique.
                var current = name.Text.Trim();
                var automatic = current.Length == 0
                    || current.StartsWith("Platform ", StringComparison.Ordinal)
                    || catalog.Any(other => current.Equals(other.Name, StringComparison.Ordinal)
                        || (current.StartsWith(other.Name + " ", StringComparison.Ordinal) && int.TryParse(current[(other.Name.Length + 1)..], out _)));
                if (automatic)
                {
                    bool Taken(string candidate) => destinationRows.Any(other => !ReferenceEquals(other, entry)
                        && string.Equals(other.Name.Text.Trim(), candidate, StringComparison.OrdinalIgnoreCase));
                    var unique = choice.Name;
                    for (var number = 2; Taken(unique); number++)
                    {
                        unique = $"{choice.Name} {number}";
                    }

                    name.Text = unique;
                }
            }

            platformPicker.SelectionChanged += (_, _) => ShowPlatform();
            destinationRows.Add(entry);
            ShowPlatform();
            destinationRowsPanel.Children.Add(row);
            remove.Click += (_, _) =>
            {
                destinationRows.Remove(entry);
                destinationRowsPanel.Children.Remove(row);
            };
        }

        foreach (var destination in broadcast.AdditionalDestinations)
        {
            AddDestinationRow(destination);
        }

        card.Children.Add(destinationRowsPanel);
        // One click per platform: the row arrives with the platform chosen; only the key is left.
        var quickAdd = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var choice in VortexDQStudio.Studio.StreamingPlatforms.All.Where(option => option.Id is "youtube" or "twitch" or "kick" or "facebook" or "tiktok" or VortexDQStudio.Studio.StreamingPlatforms.Custom))
        {
            var add = ActionButton(choice.Id == VortexDQStudio.Studio.StreamingPlatforms.Custom ? "+ Other" : $"+ {choice.Name}", null);
            add.Click += (_, _) => AddDestinationRow(new BroadcastDestinationConfiguration { Name = choice.Name, Platform = choice.Id });
            quickAdd.Children.Add(add);
        }

        card.Children.Add(new ScrollViewer
        {
            Content = quickAdd,
            HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
        });

        async Task AuthorizeGoogleAsync()
        {
            broadcast.YouTubeOAuthClientId = youtubeClientId.Text.Trim();
            App.Configuration!.Validate();
            App.ConfigurationStore!.Save(App.Configuration);
            await App.YouTubeLiveBroadcast.AuthorizeAsync(VortexDQStudio.Accounts.OAuthClients.Google(broadcast.YouTubeOAuthClientId));
            youtubeStatus.Text = "Google account connected. You can create a broadcast or load an upcoming one.";
        }

        void SaveDirectDestination(string platformId, string serverUrl, string key, string selectedProtocol)
        {
            FfmpegService.ValidateDirectDestination(selectedProtocol, serverUrl, key);
            var account = GetDirectCredentialAccount(platformId);
            SaveDirectCredential("VortexDQ Studio Direct Stream URLs", account, serverUrl);
            SaveDirectCredential("VortexDQ Studio Direct Stream Keys", account, key);
            broadcast.Platform = platformId;
            broadcast.Protocol = selectedProtocol;
            App.Configuration!.Validate();
            App.ConfigurationStore!.Save(App.Configuration);
        }

        async Task PrepareYouTubeAsync(string? existingBroadcastId, string? existingTitle)
        {
            try
            {
                if (resolution.SelectedItem is not VideoResolutionChoice selectedResolution
                    || frameRate.SelectedItem is not string selectedFrameRate
                    || !int.TryParse(selectedFrameRate.Replace(" fps", "", StringComparison.Ordinal), out var fps))
                {
                    throw new InvalidOperationException("Choose a supported broadcast resolution and frame rate first.");
                }

                broadcast.YouTubeOAuthClientId = youtubeClientId.Text.Trim();
                var clientId = VortexDQStudio.Accounts.OAuthClients.Google(broadcast.YouTubeOAuthClientId);
                App.Configuration!.Validate();
                App.ConfigurationStore!.Save(App.Configuration);
                var destination = existingBroadcastId is null
                    ? await App.YouTubeLiveBroadcast.CreateBroadcastAndStreamAsync(
                        clientId,
                        youtubeTitle.Text.Trim(),
                        youtubeDescription.Text,
                        (youtubePrivacy.SelectedItem as YouTubePrivacyChoice)?.Value ?? "public",
                        (youtubeCategory.SelectedItem as YouTubeCategoryChoice)?.Id ?? "20",
                        madeForKids.IsOn,
                        selectedResolution.Width,
                        selectedResolution.Height,
                        fps)
                    : await App.YouTubeLiveBroadcast.CreateStreamAndBindAsync(
                        clientId,
                        existingBroadcastId,
                        existingTitle ?? "YouTube Live",
                        selectedResolution.Width,
                        selectedResolution.Height,
                        fps);
                var protocolForDestination = Uri.TryCreate(
                    destination.ServerUrl,
                    UriKind.Absolute,
                    out var ingestUri)
                    ? ingestUri.Scheme
                    : "";
                SaveDirectDestination("youtube", destination.ServerUrl, destination.StreamKey, protocolForDestination);
                directUrl.Password = destination.ServerUrl;
                streamKey.Password = "";
                fullPublishUrl.Password = "";
                fullPublishUrlToggle.IsOn = false;
                youtubeStatus.Text =
                    $"Broadcast “{destination.Title}” is prepared. Return to Studio and choose Go live; YouTube auto-starts when its stream receives video.";
                AddMessage(youtubeStatus.Text, InfoBarSeverity.Success);
            }
            catch (Exception exception) when (
                exception is ArgumentException or InvalidDataException or InvalidOperationException
                    or HttpRequestException or JsonException or IOException or UnauthorizedAccessException
                    or System.ComponentModel.Win32Exception or HttpListenerException or TimeoutException
                    or OperationCanceledException)
            {
                youtubeStatus.Text = exception.Message;
                AddMessage(exception.Message, InfoBarSeverity.Error);
            }
        }

        connectGoogle.Click += async (_, _) =>
        {
            connectGoogle.IsEnabled = false;
            try
            {
                await AuthorizeGoogleAsync();
            }
            catch (Exception exception) when (
                exception is ArgumentException or InvalidDataException or InvalidOperationException
                    or HttpRequestException or JsonException or IOException or UnauthorizedAccessException
                    or System.ComponentModel.Win32Exception or HttpListenerException or TimeoutException
                    or OperationCanceledException)
            {
                youtubeStatus.Text = exception.Message;
                AddMessage(exception.Message, InfoBarSeverity.Error);
            }
            finally
            {
                connectGoogle.IsEnabled = true;
            }
        };
        loadUpcoming.Click += async (_, _) =>
        {
            try
            {
                broadcast.YouTubeOAuthClientId = youtubeClientId.Text.Trim();
                upcomingBroadcasts.Items.Clear();
                foreach (var item in await App.YouTubeLiveBroadcast.ListUpcomingBroadcastsAsync(
                    VortexDQStudio.Accounts.OAuthClients.Google(broadcast.YouTubeOAuthClientId)))
                {
                    upcomingBroadcasts.Items.Add(new YouTubeBroadcastChoice(item.Id, item.Title));
                }

                if (upcomingBroadcasts.Items.Count > 0)
                {
                    upcomingBroadcasts.SelectedIndex = 0;
                    youtubeStatus.Text = $"Loaded {upcomingBroadcasts.Items.Count} upcoming broadcast(s).";
                }
                else
                {
                    youtubeStatus.Text = "No upcoming broadcasts were found for this Google account.";
                }
            }
            catch (Exception exception) when (
                exception is ArgumentException or InvalidOperationException or HttpRequestException
                    or JsonException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                youtubeStatus.Text = exception.Message;
                AddMessage(exception.Message, InfoBarSeverity.Error);
            }
        };
        prepareYouTube.Click += async (_, _) =>
        {
            prepareYouTube.IsEnabled = false;
            try
            {
                await PrepareYouTubeAsync(null, null);
            }
            finally
            {
                prepareYouTube.IsEnabled = true;
            }
        };
        prepareExistingYouTube.Click += async (_, _) =>
        {
            if (upcomingBroadcasts.SelectedItem is not YouTubeBroadcastChoice selectedBroadcast)
            {
                youtubeStatus.Text = "Load and select an upcoming broadcast first.";
                return;
            }

            prepareExistingYouTube.IsEnabled = false;
            try
            {
                await PrepareYouTubeAsync(selectedBroadcast.Id, selectedBroadcast.Title);
            }
            finally
            {
                prepareExistingYouTube.IsEnabled = true;
            }
        };
        connectTwitch.Click += async (_, _) =>
        {
            connectTwitch.IsEnabled = false;
            try
            {
                broadcast.TwitchOAuthClientId = twitchClientId.Text.Trim();
                App.Configuration!.Validate();
                App.ConfigurationStore!.Save(App.Configuration);
                if (!App.TwitchStreaming.IsConnected)
                {
                    await App.TwitchStreaming.ConnectAsync(VortexDQStudio.Accounts.OAuthClients.Twitch(broadcast.TwitchOAuthClientId));
                }

                var signedIn = await App.TwitchStreaming.GetStreamKeyAsync(VortexDQStudio.Accounts.OAuthClients.Twitch(broadcast.TwitchOAuthClientId));
                SaveDirectDestination(
                    "twitch",
                    TwitchStreamingService.StreamServerUrl,
                    signedIn.Key,
                    "rtmps");
                directUrl.Password = TwitchStreamingService.StreamServerUrl;
                streamKey.Password = "";
                fullPublishUrl.Password = "";
                fullPublishUrlToggle.IsOn = false;
                twitchStatus.Text = $"Connected as {signedIn.Login}. Stream key secured in Windows Credential Manager.";
                AddMessage("Twitch is ready. Return to Studio and select Go live.", InfoBarSeverity.Success);
            }
            catch (Exception exception) when (
                exception is ArgumentException or InvalidDataException or InvalidOperationException
                    or HttpRequestException or JsonException or IOException or UnauthorizedAccessException
                    or System.ComponentModel.Win32Exception or HttpListenerException or TimeoutException
                    or OperationCanceledException)
            {
                twitchStatus.Text = exception.Message;
                AddMessage(exception.Message, InfoBarSeverity.Error);
            }
            finally
            {
                connectTwitch.IsEnabled = true;
            }
        };
        disconnectTwitch.Click += async (_, _) =>
        {
            try
            {
                await App.TwitchStreaming.DisconnectAsync();
                twitchStatus.Text = "Twitch account disconnected and saved stream key removed.";
                streamKey.Password = "";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                twitchStatus.Text = exception.Message;
                AddMessage(exception.Message, InfoBarSeverity.Error);
            }
        };
        var save = ActionButton("Save stream setup", null, true);
        save.Click += (_, _) =>
        {
            try
            {
                if (protocol.SelectedItem is not BroadcastProtocolChoice selectedProtocol)
                {
                    throw new InvalidOperationException("Choose a publishing protocol.");
                }

                if (platform.SelectedItem is not BroadcastPlatformChoice selectedPlatform)
                {
                    throw new InvalidOperationException("Choose a streaming platform.");
                }

                broadcast.Platform = selectedPlatform.Platform;
                broadcast.Protocol = selectedProtocol.Protocol;
                broadcast.Port = checked((int)port.Value);
                broadcast.StreamName = streamName.Text.Trim();

                // Resolution, frame rate and bitrate are only shown (and only changed) with
                // Advanced Settings; otherwise the Stream quality preset above owns them.
                if (advanced)
                {
                    if (resolution.SelectedItem is VideoResolutionChoice selectedResolution)
                    {
                        broadcast.Width = selectedResolution.Width;
                        broadcast.Height = selectedResolution.Height;
                    }

                    if (frameRate.SelectedItem is string selectedFrameRate
                        && int.TryParse(selectedFrameRate.Replace(" fps", "", StringComparison.Ordinal), out var fps))
                    {
                        broadcast.Fps = fps;
                    }

                    if (!double.IsFinite(bitrate.Value))
                    {
                        throw new InvalidOperationException("Enter a video bitrate.");
                    }

                    broadcast.VideoBitrateKbps = checked((int)bitrate.Value);
                    broadcast.QualityPreset = VortexDQStudio.Studio.QualityPresets.DetectStreaming(broadcast);
                }
                broadcast.ChatOverlayEnabled = chatOverlay.IsOn;
                broadcast.YouTubeChatEnabled = includeYouTubeChat.IsOn;
                broadcast.YouTubeOAuthClientId = youtubeClientId.Text.Trim();
                var updatedDestinations = new List<(BroadcastDestinationConfiguration Configuration, string Url)>();
                foreach (var row in destinationRows)
                {
                    var choice = VortexDQStudio.Studio.StreamingPlatforms.All[Math.Max(0, row.Platform.SelectedIndex)];
                    var name = string.IsNullOrWhiteSpace(row.Name.Text) ? choice.Name : row.Name.Text.Trim();
                    var key = row.Key.Password.Trim();
                    var url = "";
                    if (key.Length == 0 && choice.NeedsServerUrl)
                    {
                        // A complete publish URL pasted into the server box still counts.
                        try
                        {
                            url = PublishTargetsValidate(row.Server.Text);
                        }
                        catch (ArgumentException)
                        {
                            url = "";
                        }
                    }
                    else if (key.Length > 0)
                    {
                        try
                        {
                            url = VortexDQStudio.Studio.StreamingPlatforms.BuildPublishUrl(choice.Id, choice.NeedsServerUrl ? row.Server.Text : null, key);
                        }
                        catch (ArgumentException exception)
                        {
                            throw new InvalidOperationException($"{name}: {exception.Message}");
                        }
                    }

                    name = name.Length > 64 ? name[..64] : name;
                    if (updatedDestinations.Any(other => string.Equals(other.Configuration.Name, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new InvalidOperationException($"Two platforms are named “{name}”. Give one of them another name.");
                    }

                    row.Configuration.Name = name;
                    row.Configuration.Platform = choice.Id;
                    row.Configuration.Enabled = row.Enabled.IsOn;
                    updatedDestinations.Add((row.Configuration, url));
                }

                broadcast.AdditionalDestinations = updatedDestinations
                    .Select(destination => destination.Configuration)
                    .ToList();
                App.Configuration!.Validate();
                if (broadcast.Protocol == "srt")
                {
                    var serverHost = host.Password.Trim();
                    if (string.IsNullOrWhiteSpace(serverHost) && !App.Login.IsSignedIn && !broadcast.AdditionalDestinations.Any(destination => destination.Enabled))
                    {
                        throw new InvalidOperationException("Sign in to your VortexDQ account (it fills in the media server) or set the SRT media server host.");
                    }

                    if (!string.IsNullOrWhiteSpace(token.Password)
                        && string.IsNullOrWhiteSpace(broadcast.StreamName))
                    {
                        throw new InvalidOperationException("Set a stream name before saving a publish token.");
                    }

                    App.ConfigurationStore!.Save(App.Configuration);
                    if (!string.IsNullOrWhiteSpace(serverHost))
                    {
                        App.Credentials.Set("VortexDQ Studio Media Server", "default", serverHost);
                    }
                    else
                    {
                        // Cleared: forget the hand-entered server and its token, so Go Live uses the
                        // server and fresh token from the signed-in VortexDQ account.
                        var previousHost = App.Credentials.Get("VortexDQ Studio Media Server", "default");
                        if (!string.IsNullOrWhiteSpace(previousHost) && !string.IsNullOrWhiteSpace(broadcast.StreamName))
                        {
                            App.Credentials.Delete("VortexDQ Studio Media Publish Tokens",
                                GetPublishTokenAccount(previousHost, broadcast.Port, broadcast.StreamName));
                        }

                        App.Credentials.Delete("VortexDQ Studio Media Server", "default");
                    }

                    if (!string.IsNullOrWhiteSpace(token.Password) && !string.IsNullOrWhiteSpace(serverHost))
                    {
                        App.Credentials.Set(
                            "VortexDQ Studio Media Publish Tokens",
                            GetPublishTokenAccount(serverHost, broadcast.Port, broadcast.StreamName),
                            token.Password.Trim());
                        token.Password = "";
                    }
                }
                else
                {
                    var account = GetDirectCredentialAccount(selectedPlatform.Platform);
                    var urlValue = fullPublishUrlToggle.IsOn
                        ? fullPublishUrl.Password.Trim()
                        : directUrl.Password.Trim();
                    var keyValue = fullPublishUrlToggle.IsOn ? "" : streamKey.Password.Trim();
                    FfmpegService.ValidateDirectDestination(broadcast.Protocol, urlValue, keyValue);
                    App.ConfigurationStore!.Save(App.Configuration);
                    SaveDirectCredential("VortexDQ Studio Direct Stream URLs", account, urlValue);
                    SaveDirectCredential("VortexDQ Studio Direct Stream Keys", account, keyValue);
                    currentPlatformHasFullPublishUrl = fullPublishUrlToggle.IsOn;
                }

                foreach (var destination in updatedDestinations)
                {
                    var account = GetMultistreamCredentialAccount(destination.Configuration.Id);
                    if (destination.Url.Length > 0)
                    {
                        App.Credentials.Set("VortexDQ Studio Multistream URLs", account, destination.Url);
                    }
                    else
                    {
                        App.Credentials.Delete("VortexDQ Studio Multistream URLs", account);
                    }
                }

                var remainingDestinationIds = updatedDestinations
                    .Select(destination => destination.Configuration.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var removedId in savedDestinationIds.Where(id => !remainingDestinationIds.Contains(id)))
                {
                    App.Credentials.Delete(
                        "VortexDQ Studio Multistream URLs",
                        GetMultistreamCredentialAccount(removedId));
                }

                savedDestinationIds.Clear();
                savedDestinationIds.UnionWith(remainingDestinationIds);
                AddMessage("Broadcast settings saved. Destination credentials are protected by Windows Credential Manager.", InfoBarSeverity.Success);
            }
            catch (Exception exception) when (
                exception is ArgumentException or InvalidDataException or InvalidOperationException
                    or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
                    or OverflowException or NotSupportedException)
            {
                AddMessage(exception.Message, InfoBarSeverity.Error);
            }
        };
        card.Children.Add(save);
    }

    private void RelayChatMessagesChanged(IReadOnlyList<RelayChatMessage> messages)
    {
        try
        {
            App.ChatOverlay.SetRelayMessages(messages.Select(message =>
                new BroadcastChatLine(message.SenderName, message.Text, message.SentAt)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            App.DispatcherQueue.TryEnqueue(() =>
                ShowStudioMessage($"Could not update the broadcast chat overlay: {exception.Message}", InfoBarSeverity.Warning));
        }
    }

    private void YouTubeChatMessagesChanged(IReadOnlyList<BroadcastChatLine> messages)
    {
        try
        {
            App.ChatOverlay.SetYouTubeMessages(messages);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            App.DispatcherQueue.TryEnqueue(() =>
                ShowStudioMessage($"Could not update the broadcast chat overlay: {exception.Message}", InfoBarSeverity.Warning));
        }
    }

    private void YouTubeChatStatusChanged(string state, string detail)
    {
        App.DispatcherQueue.TryEnqueue(() =>
        {
            if (_youtubeChatStatus is not null)
            {
                _youtubeChatStatus.Text = detail;
            }

            if (state == "error")
            {
                ShowStudioMessage(detail, InfoBarSeverity.Warning);
            }
        });
    }

    private static string GetDefaultRecordingDirectory()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrWhiteSpace(videos))
        {
            videos = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Videos");
        }

        return Path.Combine(videos, "VortexDQ Studio");
    }

    private void RenderRemoteSessions()
    {
        var configuration = App.Configuration!;
        var configurationStore = App.ConfigurationStore!;
        if (string.IsNullOrWhiteSpace(configuration.RemoteSessions.ClientId))
        {
            configuration.RemoteSessions.ClientId = $"studio-{Guid.NewGuid():N}";
            try
            {
                configuration.Validate();
                configurationStore.Save(configuration);
            }
            catch (Exception exception) when (
                exception is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                AddMessage($"A client ID was created, but could not be saved: {exception.Message}", InfoBarSeverity.Error);
            }
        }

        var accountRelay = RelayControlClient.ValidateEndpoint(configuration.RemoteSessions.RelayEndpoint);
        var card = AddCard("Step 1 · Connect your studio");
        var relayMode = AddComboBox(card, "Relay");
        relayMode.Items.Add("VortexDQ account relay (sign in, no token to paste)");
        relayMode.Items.Add("Another relay (token from its administrator)");
        relayMode.SelectedIndex = configuration.RemoteSessions.RelayMode == RemoteSessionConfiguration.CustomRelayMode ? 1 : 0;
        bool UsesAccountRelay() => relayMode.SelectedIndex == 0;

        var clientId = AddTextField(card, "Client ID", configuration.RemoteSessions.ClientId);
        _relayClientIdField = clientId;
        clientId.TextChanged += (_, _) => UpdateGuestJoinState();

        // Account relay: the account service issues this studio's relay tokens and renews them.
        var accountPanel = new StackPanel { Spacing = 10 };
        card.Children.Add(accountPanel);
        if (App.Login.IsSignedIn)
        {
            var who = App.Login.SignedInName is { Length: > 0 } name
                ? App.Login.SignedInEmail is { Length: > 0 } email ? $"{name} ({email})" : name
                : App.Login.SignedInEmail is { Length: > 0 } onlyEmail ? onlyEmail : "your VortexDQ account";
            accountPanel.Children.Add(Body($"Signed in as {who}."));
            accountPanel.Children.Add(Body($"Connect gets a relay token for this studio and renews it while you stay connected. Relay: {accountRelay}"));
        }
        else
        {
            accountPanel.Children.Add(Body(
                "Sign in to your VortexDQ account under Settings › Accounts, then select Connect. No token to paste. Or choose “Another relay” below and paste a token."));
            var openAccounts = ActionButton("Sign in", null);
            openAccounts.Click += (_, _) => ((MainWindow)App.Window).NavigateToSettingsSection("Accounts");
            accountPanel.Children.Add(openAccounts);
        }

        // Another relay: an administrator signs a token for this client ID.
        var customPanel = new StackPanel { Spacing = 14 };
        card.Children.Add(customPanel);
        customPanel.Children.Add(Body("Copy your client ID to the relay administrator, then paste the signed token they issue for this ID."));
        var relay = AddTextField(customPanel, "Secure relay endpoint", configuration.RemoteSessions.RelayEndpoint);
        var copyClientId = ActionButton("Copy client ID", null);
        copyClientId.Click += (_, _) =>
        {
            var package = new DataPackage();
            package.SetText(clientId.Text.Trim());
            Clipboard.SetContent(package);
            AddMessage("Client ID copied.", InfoBarSeverity.Success);
        };
        var copyAccessRequest = ActionButton("Copy relay access request", null);
        copyAccessRequest.Click += (_, _) =>
        {
            var package = new DataPackage();
            package.SetText(
                $"Please issue a relay token for VortexDQ Studio.\nClient ID: {clientId.Text.Trim()}\nRelay: {relay.Text.Trim()}");
            Clipboard.SetContent(package);
            AddMessage("Relay access request copied. Send it to your relay administrator.", InfoBarSeverity.Success);
        };
        customPanel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { copyClientId, copyAccessRequest },
        });
        var token = new PasswordBox
        {
            Header = "Relay token from your administrator",
            PlaceholderText = "Paste the signed token for this client ID",
        };
        customPanel.Children.Add(token);
        customPanel.Children.Add(Body(
            "A token cannot be generated by the app. It is signed by the relay server; Connect saves a pasted token in Windows Credential Manager for later."));

        void ShowRelayMode()
        {
            accountPanel.Visibility = UsesAccountRelay() ? Visibility.Visible : Visibility.Collapsed;
            customPanel.Visibility = UsesAccountRelay() ? Visibility.Collapsed : Visibility.Visible;
        }

        void SaveRelaySettings()
        {
            configuration.RemoteSessions.RelayMode = UsesAccountRelay()
                ? RemoteSessionConfiguration.AccountRelayMode
                : RemoteSessionConfiguration.CustomRelayMode;
            configuration.RemoteSessions.RelayEndpoint = relay.Text.Trim();
            configuration.RemoteSessions.ClientId = clientId.Text.Trim();
            configuration.RemoteSessions.Validate();
            configurationStore.Save(configuration);
        }

        ShowRelayMode();
        relayMode.SelectionChanged += (_, _) =>
        {
            ShowRelayMode();
            try
            {
                SaveRelaySettings();
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                AddMessage($"The relay choice could not be saved: {exception.Message}", InfoBarSeverity.Error);
            }
        };

        var connection = AddCard("Relay connection");
        var (statusTitle, statusSeverity) = App.RelayInvitations.State switch
        {
            RelayConnectionState.Connected => ("Connected", InfoBarSeverity.Success),
            RelayConnectionState.Connecting => ("Connecting…", InfoBarSeverity.Informational),
            RelayConnectionState.Reconnecting => ("Reconnecting…", InfoBarSeverity.Warning),
            RelayConnectionState.Failed => ("Failed", InfoBarSeverity.Error),
            _ => ("Not connected", InfoBarSeverity.Informational),
        };
        _relayStatusBar = new InfoBar
        {
            Title = statusTitle,
            Message = App.RelayInvitations.Status,
            Severity = statusSeverity,
            IsOpen = true,
            IsClosable = false,
        };
        connection.Children.Add(_relayStatusBar);
        void ShowRelayProblem(string title, string message, InfoBarSeverity severity)
        {
            if (_relayStatusBar is null)
            {
                AddMessage(message, severity);
                return;
            }

            _relayStatusBar.Title = title;
            _relayStatusBar.Message = message;
            _relayStatusBar.Severity = severity;
            _relayStatusBar.IsOpen = true;
        }

        var connect = ActionButton("Connect to Relay", null, true);
        var disconnect = ActionButton("Disconnect", null);
        connect.Click += async (_, _) =>
        {
            connect.IsEnabled = false;
            try
            {
                SaveRelaySettings();
                var id = clientId.Text.Trim();
                if (UsesAccountRelay())
                {
                    if (!App.Login.IsSignedIn)
                    {
                        ShowRelayProblem("Sign in first",
                            "Sign in with your VortexDQ account under Settings › Accounts, then try Connect.",
                            InfoBarSeverity.Warning);
                        return;
                    }

                    await App.RelayInvitations.ConnectWithCredentialsAsync(
                        accountRelay.AbsoluteUri,
                        id,
                        cancellation => App.Login.GetRelayTokenAsync(id, cancellation));
                    return;
                }

                var relayToken = token.Password.Trim();
                var tokenWasPasted = !string.IsNullOrWhiteSpace(relayToken);
                if (!tokenWasPasted)
                {
                    relayToken = App.Credentials.Get("VortexDQ Studio Relay Tokens", id) ?? "";
                }

                if (string.IsNullOrWhiteSpace(relayToken))
                {
                    ShowRelayProblem("Relay authorization required",
                        "No token is saved for this client ID. Copy the relay access request and ask the relay's administrator for a signed token, or switch to the VortexDQ account relay.",
                        InfoBarSeverity.Warning);
                    return;
                }

                // A pasted value is checked before it is sent anywhere, and saved only after the
                // relay accepted it, so a wrong value never becomes the saved token.
                RelayControlClient.ValidateTokenFormat(relayToken);
                var pasted = tokenWasPasted ? relayToken : null;
                await App.RelayInvitations.ConnectAsync(
                    relay.Text.Trim(),
                    id,
                    () => pasted ?? App.Credentials.Get("VortexDQ Studio Relay Tokens", id));
                if (tokenWasPasted)
                {
                    App.Credentials.Set("VortexDQ Studio Relay Tokens", id, relayToken);
                    token.Password = "";
                    pasted = null;
                }
            }
            catch (Exception exception) when (
                exception is InvalidDataException or InvalidOperationException or IOException
                    or UnauthorizedAccessException or System.ComponentModel.Win32Exception
                    or System.Net.WebSockets.WebSocketException or OperationCanceledException
                    or VortexDQStudio.Accounts.AccountException or VortexDQ.Studio.Auth.VortexDQAuthException)
            {
                ShowRelayProblem("Failed", exception.Message, InfoBarSeverity.Error);

                // A saved token that the relay refuses is useless: offer to remove it (the user decides).
                var savedToken = App.Credentials.Get("VortexDQ Studio Relay Tokens", clientId.Text.Trim());
                if (!UsesAccountRelay()
                    && App.RelayInvitations.LastFailure is RelayFailure.TokenRejected or RelayFailure.TokenExpired or RelayFailure.InvalidToken
                    && !string.IsNullOrEmpty(savedToken)
                    && string.IsNullOrWhiteSpace(token.Password))
                {
                    var remove = ActionButton("Remove the saved token", null);
                    remove.Click += (_, _) =>
                    {
                        App.Credentials.Delete("VortexDQ Studio Relay Tokens", clientId.Text.Trim());
                        remove.IsEnabled = false;
                        AddMessage("The saved relay token was removed from Windows Credential Manager. Paste the new token to connect.", InfoBarSeverity.Success);
                    };
                    connection.Children.Add(Body("The token saved on this PC was refused by the relay. Paste a new token above and select Connect, or remove the saved one."));
                    connection.Children.Add(remove);
                }
            }
            finally
            {
                connect.IsEnabled = true;
                UpdateGuestJoinState();
            }
        };
        disconnect.Click += async (_, _) =>
        {
            try
            {
                await App.RelayInvitations.DisconnectAsync();
            }
            catch (Exception exception) when (exception is IOException or System.Net.WebSockets.WebSocketException)
            {
                AddMessage(exception.Message, InfoBarSeverity.Error);
            }
        };
        connection.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { connect, disconnect },
        });
        connection.Children.Add(Body(
            "With the account relay, Connect is all it takes, and your invites let guests connect too. With another relay, use Connect once after pasting your token (it is reused later); every guest then needs their own token for the same room."));

        var createCard = AddCard("Step 2 · Generate and send an invite");
        createCard.Children.Add(Body(
            "Create and copy an invite, keep this studio connected, and approve the request when it arrives. Generating a replacement disables the previous code."));
        _inviteText = new TextBox
        {
            Header = "Invite code",
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            PlaceholderText = "Generate a one-time invite to share",
            MinHeight = 72,
            FontFamily = new FontFamily("Consolas"),
        };
        createCard.Children.Add(_inviteText);
        _inviteExpiryText = Body("No active invite. Generate one to invite a guest.");
        createCard.Children.Add(_inviteExpiryText);
        _generateInviteButton = ActionButton("Generate & copy invite", null, true);
        _generateInviteButton.IsEnabled = true;
        _copyInviteButton = ActionButton("Copy invite", null);
        _revokeInviteButton = ActionButton("Revoke invite", null);
        _copyInviteButton.IsEnabled = false;
        _revokeInviteButton.IsEnabled = false;
        _generateInviteButton.Click += async (_, _) =>
        {
            var button = _generateInviteButton;
            button.IsEnabled = false;
            try
            {
                if (UsesAccountRelay())
                {
                    if (!App.Login.IsSignedIn || !App.RelayInvitations.IsConnected)
                    {
                        AddMessage("Connect to the VortexDQ account relay first (Step 1): your guest connects through it with the invite.", InfoBarSeverity.Warning);
                        return;
                    }

                    var hostId = App.RelayInvitations.ClientId;
                    var invitation = await App.RelayInvitations.CreateAccountInvitationAsync(
                        hostId,
                        accountRelay,
                        (digest, expires, cancellation) => App.Login.RegisterRelayInviteAsync(hostId, digest, expires, cancellation));
                    SetInvitationDisplay(invitation);
                }
                else
                {
                    var invitation = App.RelayInvitations.CreateInvitation(clientId.Text.Trim());
                    SetInvitationDisplay(
                        invitation,
                        App.RelayInvitations.IsConnected
                            ? null
                            : "Invite created locally · connect to the relay before your guest requests access");
                }

                CopyCurrentInvite();
            }
            catch (Exception exception) when (
                exception is InvalidOperationException or InvalidDataException
                    or VortexDQStudio.Accounts.AccountException or VortexDQ.Studio.Auth.VortexDQAuthException)
            {
                AddMessage(exception.Message, InfoBarSeverity.Error);
            }
            finally
            {
                button.IsEnabled = true;
            }
        };
        _copyInviteButton.Click += (_, _) => CopyCurrentInvite();
        _revokeInviteButton.Click += async (_, _) =>
        {
            try
            {
                if (_inviteText is null || string.IsNullOrWhiteSpace(_inviteText.Text))
                {
                    AddMessage("There is no active invite to revoke.", InfoBarSeverity.Informational);
                    return;
                }

                var invite = RelayInvitationManager.ParseInvite(_inviteText.Text);
                App.RelayInvitations.RevokeInvitation(_inviteText.Text);
                SetInvitationDisplay(null, "Invite revoked. You can generate a new one at any time.");
                if (invite.RelayEndpoint is not null && App.Login.IsSignedIn)
                {
                    await App.Login.RevokeRelayInviteAsync(RelayInvitationManager.Digest(invite.Code));
                }
            }
            catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
            {
                AddMessage(exception.Message, InfoBarSeverity.Error);
            }
            catch (VortexDQStudio.Accounts.AccountException exception)
            {
                AddMessage($"The invite is revoked here (a request with it will not be approved), but the relay could not be told: {exception.Message}", InfoBarSeverity.Warning);
            }
            catch (VortexDQ.Studio.Auth.VortexDQAuthException exception)
            {
                AddMessage($"The invite is revoked here (a request with it will not be approved), but the relay could not be told: {exception.Message}", InfoBarSeverity.Warning);
            }
        };
        createCard.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _generateInviteButton, _copyInviteButton, _revokeInviteButton },
        });
        createCard.Children.Add(Body(
            "Each invite works once and expires after one hour. When you approve a guest, their camera and microphone join your show automatically; nothing to set up."));

        var joinCard = AddCard("Guest · Join with an invite");
        joinCard.Children.Add(Body(
            "Paste the host's invite and select Request to join. That's all: when the host approves, your camera and microphone are sent to the show automatically. No account, token or stream address needed."));
        var shareText = AddTextField(joinCard, "Paste invite code", "");
        _guestInviteField = shareText;
        shareText.TextChanged += (_, _) => UpdateGuestJoinState();
        var displayName = AddTextField(joinCard, "Your name (optional)", "");
        _relayJoinStatusText = Body(App.RelayInvitations.JoinStatus);
        joinCard.Children.Add(_relayJoinStatusText);
        _requestJoinButton = ActionButton("Request to join", null, true);
        _requestJoinButton.IsEnabled = App.RelayInvitations.IsConnected;
        _requestJoinButton.Click += async (_, _) =>
        {
            var button = _requestJoinButton;
            button.IsEnabled = false;
            try
            {
                var name = !string.IsNullOrWhiteSpace(displayName.Text)
                    ? displayName.Text.Trim()
                    : App.Login.SignedInName is { Length: > 0 } accountName ? accountName : Environment.UserName;
                if (RelayInvitationManager.ParseInvite(shareText.Text).RelayEndpoint is not null)
                {
                    await App.RelayInvitations.JoinWithInviteAsync(
                        shareText.Text,
                        name,
                        (_, code, guestId, cancellation) =>
                            App.Login.GetGuestRelayTokenAsync(code, guestId, cancellation));
                }
                else
                {
                    await App.RelayInvitations.RequestToJoinAsync(shareText.Text, name);
                }
            }
            catch (Exception exception) when (
                exception is InvalidDataException or InvalidOperationException or IOException
                    or System.Net.WebSockets.WebSocketException or OperationCanceledException
                    or VortexDQStudio.Accounts.AccountException or VortexDQ.Studio.Auth.VortexDQAuthException)
            {
                AddMessage(exception.Message, InfoBarSeverity.Error);
            }
            finally
            {
                UpdateGuestJoinState();
            }
        };
        joinCard.Children.Add(_requestJoinButton);
        UpdateGuestJoinState();

        RenderGuestShareCard();

        var requestsCard = AddCard("Step 3 · Approve guests");
        _pendingRelayRequests = new StackPanel { Spacing = 10 };
        requestsCard.Children.Add(_pendingRelayRequests);
        SetInvitationDisplay(App.RelayInvitations.CurrentInvitation);
        RenderPendingRelayRequests(App.RelayInvitations.PendingRequests);
    }

    private Action<byte[]>? _guestPreviewHandler;
    private Action<string, string>? _guestStateHandler;

    /// <summary>
    /// Guest side: choose what the host sees (a camera or a screen), watch a preview of what is
    /// being sent, and leave the show. Switching works while on the show, without leaving.
    /// </summary>
    private void RenderGuestShareCard()
    {
        var card = AddCard("While you're a guest · What to share");
        card.Children.Add(Body("Choose what the host sees. You can switch at any time while you're on their show; your preview shows exactly what is sent."));
        var choice = AddComboBox(card, "Share");
        var options = new List<VortexDQStudio.Services.GuestShare>();
        var preview = new Image { Width = VortexDQStudio.Services.GuestCameraPublisher.PreviewWidth, Height = VortexDQStudio.Services.GuestCameraPublisher.PreviewHeight, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };
        var previewBitmap = new WriteableBitmap(VortexDQStudio.Services.GuestCameraPublisher.PreviewWidth, VortexDQStudio.Services.GuestCameraPublisher.PreviewHeight);
        preview.Source = previewBitmap;
        card.Children.Add(new Border
        {
            Child = preview,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
        });
        var state = Body(App.GuestCameraState.Detail);
        card.Children.Add(state);
        var leave = ActionButton("Leave show", null);
        leave.IsEnabled = App.GuestCamera.IsRunning;
        card.Children.Add(leave);

        // One subscription at a time: this card is rebuilt whenever the page is shown.
        if (_guestPreviewHandler is not null) App.GuestCamera.PreviewFrame -= _guestPreviewHandler;
        if (_guestStateHandler is not null) App.GuestCameraStateChanged -= _guestStateHandler;
        _guestPreviewHandler = frame => DispatcherQueue.TryEnqueue(() =>
        {
            if (_currentSection != "Remote Sessions")
            {
                return;
            }

            using (var pixels = previewBitmap.PixelBuffer.AsStream())
            {
                pixels.Write(frame, 0, frame.Length);
            }

            previewBitmap.Invalidate();
        });
        _guestStateHandler = (_, detail) =>
        {
            state.Text = detail;
            leave.IsEnabled = App.GuestCamera.IsRunning;
        };
        App.GuestCamera.PreviewFrame += _guestPreviewHandler;
        App.GuestCameraStateChanged += _guestStateHandler;

        leave.Click += async (_, _) =>
        {
            leave.IsEnabled = false;
            try
            {
                await App.RelayInvitations.LeaveShowAsync();
                await App.GuestCamera.EndAsync();
                state.Text = "You left the show. Paste an invite to join again.";
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or System.Net.WebSockets.WebSocketException)
            {
                AddMessage(exception.Message, InfoBarSeverity.Error);
            }
        };

        var loading = true;
        choice.SelectionChanged += async (_, _) =>
        {
            if (loading || choice.SelectedIndex < 0 || choice.SelectedIndex >= options.Count)
            {
                return;
            }

            App.GuestShareChoice = options[choice.SelectedIndex];
            if (App.GuestCamera.IsRunning)
            {
                try
                {
                    await App.GuestCamera.SwitchAsync(App.GuestShareChoice);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                {
                    AddMessage(exception.Message, InfoBarSeverity.Error);
                }
            }
            else
            {
                // Approved but not sending yet (for example no camera): start with this choice.
                await App.StartGuestSendingAsync(App.GuestShareChoice);
            }
        };

        _ = LoadShareOptionsAsync();

        async Task LoadShareOptionsAsync()
        {
            var microphone = App.Configuration?.Capture.MicrophoneDevice;
            try
            {
                var devices = await FfmpegService.ListDirectShowDevicesAsync();
                if (string.IsNullOrWhiteSpace(microphone))
                {
                    microphone = devices.Audio.FirstOrDefault();
                }

                foreach (var camera in devices.Video)
                {
                    options.Add(VortexDQStudio.Services.GuestShare.Camera(camera, microphone));
                    choice.Items.Add($"Camera: {camera}");
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException
                or FileNotFoundException or System.ComponentModel.Win32Exception)
            {
                state.Text = $"Cameras could not be listed: {exception.Message}";
            }

            foreach (var display in CaptureDisplayService.GetDisplays())
            {
                options.Add(VortexDQStudio.Services.GuestShare.ScreenOf(new ScreenCaptureRegion(display.X, display.Y, display.Width, display.Height), microphone));
                choice.Items.Add($"Screen: {display.DisplayName} ({display.Width}×{display.Height})");
            }

            var current = App.GuestShareChoice ?? App.GuestCamera.CurrentShare;
            var index = current is null ? 0 : options.FindIndex(option => option == current);
            choice.SelectedIndex = options.Count == 0 ? -1 : Math.Max(0, index);
            loading = false;
            // What the box shows is what is shared: the first entry counts as a choice too.
            if (choice.SelectedIndex >= 0 && App.GuestShareChoice is null)
            {
                App.GuestShareChoice = options[choice.SelectedIndex];
                if (!App.GuestCamera.IsRunning)
                {
                    await App.StartGuestSendingAsync(App.GuestShareChoice);
                }
            }
        }
    }

    private void UpdateGuestJoinState()
    {
        if (_currentSection != "Remote Sessions"
            || _requestJoinButton is null
            || _relayJoinStatusText is null
            || _relayClientIdField is null
            || _guestInviteField is null)
        {
            return;
        }

        _requestJoinButton.IsEnabled = false;
        var inviteText = _guestInviteField.Text.Trim();
        if (string.IsNullOrWhiteSpace(inviteText))
        {
            _relayJoinStatusText.Text = "Paste the complete invite code shared by the host.";
            return;
        }

        RelayInvite invitation;
        try
        {
            invitation = RelayInvitationManager.ParseInvite(inviteText);
        }
        catch (InvalidDataException)
        {
            _relayJoinStatusText.Text = "Invite format is invalid. Paste the complete code shared by the host.";
            return;
        }

        if (invitation.RelayEndpoint is not null)
        {
            // Already in this show (waiting or approved): joining again would end that session.
            if (App.RelayInvitations.IsInShow(inviteText))
            {
                _requestJoinButton.Content = "Joined";
                _relayJoinStatusText.Text = App.RelayInvitations.JoinStatus;
                return;
            }

            _requestJoinButton.Content = "Request to join";
            if (App.RelayInvitations.IsConnected
                && string.Equals(invitation.HostClientId, App.RelayInvitations.ClientId, StringComparison.Ordinal))
            {
                _relayJoinStatusText.Text = "This is this studio's own invite. Send it to your guest.";
                return;
            }

            _requestJoinButton.IsEnabled = true;
            _relayJoinStatusText.Text =
                $"Invite from {invitation.HostClientId} on the relay at {invitation.RelayEndpoint.Host}. Request to join connects you there with this invite"
                + (App.RelayInvitations.IsConnected ? " (this ends your current relay connection)" : "")
                + " and waits for the host to approve.";
            return;
        }

        var localClientId = App.RelayInvitations.IsConnected
            ? App.RelayInvitations.ClientId
            : _relayClientIdField.Text.Trim();
        if (string.Equals(invitation.HostClientId, localClientId, StringComparison.Ordinal))
        {
            _relayJoinStatusText.Text = App.RelayInvitations.IsConnected
                ? "This invite belongs to the connected client. Join from a separate guest client ID with its own relay-issued token."
                : "This is your own invite. A guest needs a different client ID and token; this Studio is also disconnected.";
            return;
        }

        if (!App.RelayInvitations.IsConnected)
        {
            _relayJoinStatusText.Text =
                "This invite is for a relay that needs a token. Connect this guest's client ID with its relay-issued token in Step 1, then request access.";
            return;
        }

        _requestJoinButton.IsEnabled = true;
        _relayJoinStatusText.Text =
            $"Invite targets {invitation.HostClientId}. Request access and wait for the host to approve it.";
    }

    private void SetInvitationDisplay(RelayInvitation? invitation, string? message = null)
    {
        if (_inviteText is null || _inviteExpiryText is null)
        {
            return;
        }

        if (invitation is null || invitation.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _inviteText.Text = "";
            _inviteExpiryText.Text = message ?? "No active invite. Generate one to invite a guest.";
            if (_copyInviteButton is not null)
            {
                _copyInviteButton.IsEnabled = false;
            }

            if (_revokeInviteButton is not null)
            {
                _revokeInviteButton.IsEnabled = false;
            }

            return;
        }

        _inviteText.Text = invitation.ShareText;
        _inviteExpiryText.Text = message
            ?? (App.RelayInvitations.IsConnected
                ? $"Ready to share · expires {invitation.ExpiresAt.LocalDateTime:g} · one use"
                : $"Created on this device · connect to the relay before the guest requests access · expires {invitation.ExpiresAt.LocalDateTime:g}");
        if (_copyInviteButton is not null)
        {
            _copyInviteButton.IsEnabled = true;
        }

        if (_revokeInviteButton is not null)
        {
            _revokeInviteButton.IsEnabled = true;
        }
    }

    private void CopyCurrentInvite()
    {
        var invitation = App.RelayInvitations.CurrentInvitation;
        if (invitation is null || _inviteText is null)
        {
            SetInvitationDisplay(null);
            AddMessage("Generate a fresh invite before copying.", InfoBarSeverity.Informational);
            return;
        }

        try
        {
            var package = new DataPackage();
            package.SetText(invitation.ShareText);
            Clipboard.SetContent(package);
            SetInvitationDisplay(
                invitation,
                App.RelayInvitations.IsConnected
                    ? $"Copied to clipboard · expires {invitation.ExpiresAt.LocalDateTime:g} · one use"
                    : $"Copied · connect to the relay before the guest requests access · expires {invitation.ExpiresAt.LocalDateTime:g}");
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException)
        {
            AddMessage($"Could not copy the invite: {exception.Message}", InfoBarSeverity.Error);
        }
    }

    private void AddHeader(string title, string subtitle)
    {
        PageContent.Children.Add(new TextBlock
        {
            Text = title,
            Style = (Style)Application.Current.Resources["TitleTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap,
        });
        PageContent.Children.Add(new TextBlock
        {
            Text = subtitle,
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap,
        });
    }

    private StackPanel AddCard(string title)
    {
        var content = new StackPanel { Spacing = 14 };
        content.Children.Add(new TextBlock
        {
            Text = title,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
        });
        var border = new Border
        {
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(20),
            Child = content,
        };
        PageContent.Children.Add(border);
        return content;
    }

    private InfoBar AddMessage(string message, InfoBarSeverity severity)
    {
        var info = new InfoBar
        {
            Message = message,
            Severity = severity,
            IsOpen = true,
            IsClosable = true,
        };
        PageContent.Children.Add(info);
        return info;
    }

    private static TextBlock Body(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
    };

    private static TextBox AddTextField(Panel container, string label, string value)
    {
        var field = new TextBox
        {
            Header = label,
            Text = value,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        container.Children.Add(field);
        return field;
    }

    private static NumberBox AddNumberField(Panel container, string label, double value, double minimum, double maximum)
    {
        var field = new NumberBox
        {
            Header = label,
            Value = value,
            Minimum = minimum,
            Maximum = maximum,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
        };
        container.Children.Add(field);
        return field;
    }

    private static ComboBox AddComboBox(Panel container, string label)
    {
        var field = new ComboBox
        {
            Header = label,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        container.Children.Add(field);
        return field;
    }

    private Button ActionButton(string text, string? destination, bool accent = false)
    {
        var button = new Button
        {
            Content = text,
            Style = accent ? (Style)Application.Current.Resources["AccentButtonStyle"] : null,
        };
        if (destination is not null)
        {
            button.Click += (_, _) => ((MainWindow)App.Window).NavigateTo(destination);
        }

        return button;
    }

    private Button StudioActionButton(
        string text,
        string? destination,
        string? glyph,
        bool accent = false,
        bool destructive = false,
        bool compact = false)
    {
        // Accent buttons use the system text-on-accent colour so the label stays readable.
        var foreground = (Brush)Application.Current.Resources[
            accent ? "TextOnAccentFillColorPrimaryBrush" : destructive ? "VortexDangerTextBrush" : "VortexTextPrimaryBrush"];
        var button = new Button
        {
            Style = accent ? (Style)Application.Current.Resources["AccentButtonStyle"] : null,
            Foreground = foreground,
            MinWidth = compact ? 76 : 108,
            MinHeight = compact ? 32 : 42,
            Padding = new Thickness(compact ? 6 : 12, 0, compact ? 6 : 12, 0),
            CornerRadius = new CornerRadius(10),
            FontSize = compact ? 12 : 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        if (!accent)
        {
            button.Background = (Brush)Application.Current.Resources[
                destructive ? "VortexDangerButtonBrush" : "VortexActionButtonBrush"];
            button.BorderBrush = (Brush)Application.Current.Resources[
                destructive ? "VortexDangerButtonStrokeBrush" : "VortexActionButtonStrokeBrush"];
            button.BorderThickness = new Thickness(1);
        }

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = compact ? 5 : 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (glyph is not null)
        {
            content.Children.Add(new FontIcon
            {
                Glyph = glyph,
                FontSize = compact ? 12 : 14,
                Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        content.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = compact ? 12 : 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = foreground,
            VerticalAlignment = VerticalAlignment.Center,
        });
        button.Content = content;
        if (destination is not null)
        {
            button.Click += (_, _) => ((MainWindow)App.Window).NavigateTo(destination);
        }

        return button;
    }

    private static void ConfigureStudioIconButton(Button button, string accessibleName, double width = 36)
    {
        button.Width = width;
        button.MinWidth = width;
        button.MinHeight = 32;
        button.Padding = new Thickness(0);
        if (button.Content is StackPanel content
            && content.Children.LastOrDefault() is TextBlock label)
        {
            label.FontSize = 18;
        }

        ToolTipService.SetToolTip(button, accessibleName);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, accessibleName);
    }

    private static void SetStudioButtonLabel(Button? button, string text)
    {
        if (button?.Content is StackPanel content
            && content.Children.LastOrDefault() is TextBlock label)
        {
            label.Text = text;
        }
    }

    private static string GetEffectiveBroadcastPlatform(BroadcastConfiguration broadcast) =>
        string.IsNullOrWhiteSpace(broadcast.Platform)
            ? broadcast.Protocol == "srt" ? "vortexdq" : "custom"
            : broadcast.Platform;

    private static string GetDirectCredentialAccount(string platformId) => $"platform-{platformId}";

    private static string PublishTargetsValidate(string url) => VortexDQStudio.Studio.PublishTargets.ValidatePublishUrl(url);

    /// <summary>One "more platforms" row in Settings › Streaming.</summary>
    private sealed record MultistreamRow(
        BroadcastDestinationConfiguration Configuration,
        ComboBox Platform,
        TextBox Name,
        PasswordBox Key,
        TextBox Server,
        ToggleSwitch Enabled,
        StackPanel Panel);

    private static string GetMultistreamCredentialAccount(string destinationId) =>
        $"multistream-{destinationId}";

    private static string GetSavedDirectCredential(
        string service,
        string platformId,
        bool legacyDirectCredentials = false)
    {
        var saved = App.Credentials.Get(service, GetDirectCredentialAccount(platformId));
        if (saved is null && legacyDirectCredentials)
        {
            saved = App.Credentials.Get(service, "default");
        }

        return saved ?? "";
    }

    private static void SaveDirectCredential(string service, string account, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            App.Credentials.Delete(service, account);
            return;
        }

        App.Credentials.Set(service, account, value);
    }

}
