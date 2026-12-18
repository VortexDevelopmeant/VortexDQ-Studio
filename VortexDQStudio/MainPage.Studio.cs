using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using VortexDQStudio.Direction;
using VortexDQStudio.Models;
using VortexDQStudio.Production;
using VortexDQStudio.Production.Audio;
using VortexDQStudio.Production.Outputs;
using VortexDQStudio.Production.Runtime;
using VortexDQStudio.Services;
using VortexDQStudio.Studio;

namespace VortexDQStudio;

/// <summary>
/// The Studio workspace: one live preview of the program, the controls to go live and record
/// at the same time, scene selection and layout editing, the AutoDirector, guests, audio and
/// outputs. Everything here talks to <see cref="App.Production"/>; nothing opens devices.
/// </summary>
public sealed partial class MainPage
{
    private readonly Dictionary<string, AudioChannelLevel> _levels = new(StringComparer.Ordinal);
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _studioTimer;
    private SystemUsageSampler? _usageSampler;
    private SystemUsage? _lastUsage;
    private Button? _previewButton;
    private Button? _goLiveButton;
    private Button? _recordButton;
    private Button? _cameraButton;
    private Button? _micButton;
    private Button? _breakButton;
    private Button? _layoutButton;
    private StackPanel? _scenesList;
    private StackPanel? _guestsList;
    private StackPanel? _outputsList;
    private StackPanel? _audioList;
    private TextBlock? _directorStatus;
    private TextBlock? _directorDecision;
    private Button? _resumeDirectorButton;
    private ToggleSwitch? _directorSwitch;
    private bool _studioOperation;
    private bool _studioEventsAttached;

    private static ProductionController? Production => App.Production;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        App.RelayInvitations.StatusChanged -= RelayInvitations_StatusChanged;
        App.RelayInvitations.StatusChanged += RelayInvitations_StatusChanged;
        App.RelayInvitations.ChatMessagesChanged -= RelayChatMessagesChanged;
        App.RelayInvitations.ChatMessagesChanged += RelayChatMessagesChanged;
        RelayChatMessagesChanged(App.RelayInvitations.ChatMessages);
        App.YouTubeChat.MessagesChanged -= YouTubeChatMessagesChanged;
        App.YouTubeChat.MessagesChanged += YouTubeChatMessagesChanged;
        YouTubeChatMessagesChanged(App.YouTubeChat.Messages);
        App.YouTubeChat.StatusChanged -= YouTubeChatStatusChanged;
        App.YouTubeChat.StatusChanged += YouTubeChatStatusChanged;
        App.RelayInvitations.PendingRequestsChanged -= RelayInvitations_PendingRequestsChanged;
        App.RelayInvitations.PendingRequestsChanged += RelayInvitations_PendingRequestsChanged;
        App.RelayInvitations.JoinStatusChanged -= RelayInvitations_JoinStatusChanged;
        App.RelayInvitations.JoinStatusChanged += RelayInvitations_JoinStatusChanged;
        App.GuestReportsChanged -= OnGuestReportsChanged;
        App.GuestReportsChanged += OnGuestReportsChanged;
        AttachStudioEvents();
        RenderSection(e.Parameter as string ?? "Studio");
    }

    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        DetachStudioEvents();
        App.RelayInvitations.StatusChanged -= RelayInvitations_StatusChanged;
        App.RelayInvitations.ChatMessagesChanged -= RelayChatMessagesChanged;
        App.YouTubeChat.MessagesChanged -= YouTubeChatMessagesChanged;
        App.YouTubeChat.StatusChanged -= YouTubeChatStatusChanged;
        App.RelayInvitations.PendingRequestsChanged -= RelayInvitations_PendingRequestsChanged;
        App.RelayInvitations.JoinStatusChanged -= RelayInvitations_JoinStatusChanged;
        App.GuestReportsChanged -= OnGuestReportsChanged;
        base.OnNavigatingFrom(e);
    }

    private async void MainPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (App.StartupCompleted && _currentSection == "Studio")
        {
            await StartStudioPreviewOnLaunchAsync();
        }

        await ShowQuickTutorialIfNeededAsync();
        await CheckForUpdatesOnLaunchAsync();
    }

    private static bool _updateCheckStarted;

    private async Task CheckForUpdatesOnLaunchAsync()
    {
        if (_updateCheckStarted || !App.StartupCompleted)
        {
            return;
        }

        _updateCheckStarted = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var update = App.PendingUpdate ?? await App.CheckForUpdatesAsync(quiet: true, timeout.Token);
        if (update is not null)
        {
            ShowOperationMessage(
                $"VortexDQ Studio {update.Version} is available. Open Settings › Advanced › App updates to install it.",
                InfoBarSeverity.Informational);
        }
    }

    public async Task StartStudioPreviewOnLaunchAsync()
    {
        if (_currentSection == "Studio"
            && App.StartupCompleted
            && App.Configuration?.Capture.AutoStartPreview == true
            && Production is { Engine.IsRunning: false })
        {
            await StartPreviewAsync();
        }
    }

    private void AttachStudioEvents()
    {
        if (_studioEventsAttached || Production is not { } production)
        {
            return;
        }

        _studioEventsAttached = true;
        production.Engine.PreviewFrameReady += OnPreviewFrame;
        production.Engine.PreviewConsumerReady = TryReservePreviewFrame;
        production.Engine.StateChanged += OnEngineState;
        production.Engine.OutputChanged += OnOutputChanged;
        production.Engine.EventLogged += OnEngineEvent;
        production.ProgramChanged += OnProgramChanged;
        production.Notice += OnProductionNotice;
        production.Roster.Changed += OnRosterChanged;
        production.Director.DecisionLogged += OnDirectorDecision;
        _usageSampler ??= new SystemUsageSampler();
        _studioTimer = DispatcherQueue.CreateTimer();
        _studioTimer.Interval = TimeSpan.FromSeconds(1);
        _studioTimer.Tick += (_, _) =>
        {
            GuardStreamHealth();
            RefreshStudioStatus();
        };
        _studioTimer.Start();
    }

    private void DetachStudioEvents()
    {
        _studioTimer?.Stop();
        _studioTimer = null;
        _usageSampler?.Dispose();
        _usageSampler = null;
        if (!_studioEventsAttached || Production is not { } production)
        {
            return;
        }

        _studioEventsAttached = false;
        production.Engine.PreviewFrameReady -= OnPreviewFrame;
        production.Engine.PreviewConsumerReady = null;
        production.Engine.StateChanged -= OnEngineState;
        production.Engine.OutputChanged -= OnOutputChanged;
        production.Engine.EventLogged -= OnEngineEvent;
        production.ProgramChanged -= OnProgramChanged;
        production.Notice -= OnProductionNotice;
        production.Roster.Changed -= OnRosterChanged;
        production.Director.DecisionLogged -= OnDirectorDecision;
        if (production.Engine.Mixer is { } mixer)
        {
            mixer.LevelsUpdated -= OnLevels;
        }
    }

    // ------------------------------------------------------------------ layout

    private void RenderStudio()
    {
        StudioActions.Children.Clear();
        StudioSidebar.Children.Clear();
        _previewImage = StudioPreviewImage;
        _previewPlaceholder = StudioPreviewPlaceholder;
        _previewStatus = StudioStatusText;
        StudioInfoBar.IsOpen = false;
        StudioPreviewImage.Source = null;
        StudioPreviewImage.Visibility = Visibility.Collapsed;
        StudioPreviewPlaceholder.Visibility = Visibility.Visible;
        StudioPreviewPlaceholder.Text = Production is null
            ? "FFmpeg was not found. Install FFmpeg 8 or newer (for example: winget install Gyan.FFmpeg) and restart VortexDQ Studio."
            : Production.Engine.IsRunning
                ? "Waiting for the next preview frame…"
                : "The preview is off. Select Start preview to open your camera, microphone and screen.";

        var configuration = App.Configuration!;
        var activeScene = ActiveScene(configuration);
        StudioCanvasEditor.LoadScene(activeScene.Layers, configuration.Capture.PreviewWidth, configuration.Capture.PreviewHeight);
        StudioCanvasEditor.Visibility = _previewEditMode ? Visibility.Visible : Visibility.Collapsed;
        StudioCanvasEditor.IsHitTestVisible = _previewEditMode;

        _previewButton = StudioActionButton("Start preview", null, "", compact: true);
        _goLiveButton = StudioActionButton("Go live", null, "", accent: true, compact: true);
        _recordButton = StudioActionButton("Record", null, "", compact: true);
        _cameraButton = StudioActionButton("Camera", null, "", compact: true);
        _micButton = StudioActionButton("Mic", null, "", compact: true);
        _breakButton = StudioActionButton("Take a break", null, "", compact: true);
        _layoutButton = StudioActionButton("Edit layout", null, "", compact: true);
        var chat = StudioActionButton("Chat", null, "", compact: true);
        var invite = StudioActionButton("Invite guests", "Remote Sessions", "", compact: true);
        var settings = StudioActionButton("Settings", "Settings", "", compact: true);

        _previewButton.Click += async (_, _) => await TogglePreviewAsync();
        _goLiveButton.Click += async (_, _) => await ToggleBroadcastAsync();
        _recordButton.Click += async (_, _) => await ToggleRecordingAsync();
        _cameraButton.Click += async (_, _) => await ToggleCameraAsync();
        _micButton.Click += (_, _) => ToggleMicrophone();
        _breakButton.Click += async (_, _) => await ToggleBreakAsync();
        _layoutButton.Click += (_, _) => ToggleLayoutEditor();
        chat.Click += async (_, _) => await OpenChatAsync();

        foreach (var button in new[] { _previewButton, _goLiveButton, _recordButton, _cameraButton, _micButton, _breakButton, _layoutButton, chat, invite, settings })
        {
            StudioActions.Children.Add(button);
        }

        RenderSidebar();
        UpdateStudioButtons();
        RefreshStudioStatus();
    }

    private void RenderSidebar()
    {
        var scenes = SidebarCard("Scenes", "Select a scene to put it on air. Edit layout changes the selected scene.");
        _scenesList = new StackPanel { Spacing = 6 };
        scenes.Children.Add(_scenesList);
        var sceneActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var addScene = ActionButton("New", null);
        var duplicateScene = ActionButton("Duplicate", null);
        var renameScene = ActionButton("Rename", null);
        var deleteScene = ActionButton("Delete", null);
        addScene.Click += (_, _) => AddScene(duplicate: false);
        duplicateScene.Click += (_, _) => AddScene(duplicate: true);
        renameScene.Click += async (_, _) => await RenameSceneAsync();
        deleteScene.Click += async (_, _) => await DeleteSceneAsync();
        foreach (var button in new[] { addScene, duplicateScene, renameScene, deleteScene })
        {
            button.Padding = new Thickness(8, 3, 8, 3);
            sceneActions.Children.Add(button);
        }

        scenes.Children.Add(sceneActions);
        RenderSceneList();

        var director = SidebarCard("AutoDirector", "Chooses who is on screen from who speaks, joins, leaves or shares a screen. Selecting a scene by hand takes over until you resume.");
        _directorSwitch = new ToggleSwitch
        {
            Header = "Automatic directing",
            IsOn = App.Configuration!.Director.Enabled,
            OnContent = "On",
            OffContent = "Off",
        };
        _directorSwitch.Toggled += async (_, _) => await SetDirectorEnabledAsync(_directorSwitch.IsOn);
        director.Children.Add(_directorSwitch);
        var behavior = new ComboBox { Header = "Switching behavior", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var option in new[] { ("calm", "Calm · fewer, longer shots"), ("balanced", "Balanced"), ("active", "Active · follows every speaker") })
        {
            behavior.Items.Add(new ComboBoxItem { Content = option.Item2, Tag = option.Item1 });
        }

        behavior.SelectedItem = behavior.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == App.Configuration.Director.Behavior)
            ?? behavior.Items[1];
        behavior.SelectionChanged += async (_, _) =>
        {
            if (behavior.SelectedItem is ComboBoxItem { Tag: string value })
            {
                App.Configuration.Director.Behavior = value;
                await SaveAndApplyAsync("Switching behavior saved.");
            }
        };
        director.Children.Add(behavior);
        _directorStatus = Body("");
        _directorDecision = Body("");
        _directorDecision.Opacity = 0.75;
        director.Children.Add(_directorStatus);
        director.Children.Add(_directorDecision);
        _resumeDirectorButton = ActionButton("Resume automatic directing", null, true);
        _resumeDirectorButton.Click += (_, _) =>
        {
            Production?.ResumeAutomaticDirecting();
            ShowStudioMessage("The AutoDirector is choosing shots again.", InfoBarSeverity.Success);
        };
        director.Children.Add(_resumeDirectorButton);

        var guests = SidebarCard("Guests", null);
        _guestsList = new StackPanel { Spacing = 8 };
        guests.Children.Add(_guestsList);
        RenderGuests(Production?.Roster.Guests ?? []);

        var audio = SidebarCard("Audio", "Levels after your mixer settings. Faders are in Settings › Audio.");
        _audioList = new StackPanel { Spacing = 6 };
        audio.Children.Add(_audioList);

        var outputs = SidebarCard("Outputs", null);
        _outputsList = new StackPanel { Spacing = 8 };
        outputs.Children.Add(_outputsList);
    }

    private StackPanel SidebarCard(string title, string? subtitle)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        if (subtitle is not null)
        {
            var body = Body(subtitle);
            body.FontSize = 12;
            body.Opacity = 0.75;
            panel.Children.Add(body);
        }

        StudioSidebar.Children.Add(new Border
        {
            Background = (Brush)Application.Current.Resources["VortexCardBrush"],
            BorderBrush = (Brush)Application.Current.Resources["VortexCardStrokeBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12, 14, 12),
            Child = panel,
        });
        return panel;
    }

    private void RenderSceneList()
    {
        if (_scenesList is null)
        {
            return;
        }

        var configuration = App.Configuration!;
        _scenesList.Children.Clear();
        foreach (var scene in configuration.Scenes)
        {
            var isActive = string.Equals(scene.Name, configuration.ActiveSceneName, StringComparison.OrdinalIgnoreCase);
            var button = new Button
            {
                Content = isActive ? $"● {scene.Name}" : scene.Name,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Style = isActive ? (Style)Application.Current.Resources["AccentButtonStyle"] : null,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, isActive ? $"{scene.Name}, selected" : $"Put {scene.Name} on air");
            var name = scene.Name;
            button.Click += async (_, _) => await SelectSceneAsync(name);
            _scenesList.Children.Add(button);
        }
    }

    // ------------------------------------------------------------------ actions

    private async Task TogglePreviewAsync()
    {
        if (Production is not { } production || _studioOperation)
        {
            return;
        }

        if (production.Engine.IsRunning)
        {
            if (production.Engine.IsBroadcasting || production.Engine.IsRecording)
            {
                ShowStudioMessage("End the stream and the recording before turning the preview off; they use the same capture.", InfoBarSeverity.Warning);
                return;
            }

            await RunStudioOperationAsync(async () => await production.StopPreviewAsync(), "Preview stopped. Your camera and microphone are closed.");
            return;
        }

        await StartPreviewAsync();
    }

    private async Task StartPreviewAsync()
    {
        if (Production is not { } production || production.Engine.IsRunning)
        {
            return;
        }

        StudioPreviewPlaceholder.Text = "Opening your screen, camera and microphone…";
        await RunStudioOperationAsync(async () =>
        {
            await EnsureDevicesSelectedAsync();
            await production.StartPreviewAsync();
            if (production.Engine.Mixer is { } mixer)
            {
                mixer.LevelsUpdated -= OnLevels;
                mixer.LevelsUpdated += OnLevels;
            }
        }, null);
    }

    private async Task ToggleBroadcastAsync()
    {
        if (Production is not { } production || _studioOperation)
        {
            return;
        }

        if (production.Engine.IsBroadcasting)
        {
            if (App.Configuration!.Interface.ConfirmBeforeEndingStream)
            {
                var dialog = new ContentDialog
                {
                    Title = "End the stream?",
                    Content = production.Engine.IsRecording
                        ? "Viewers will see the stream end. Your recording keeps running."
                        : "Viewers will see the stream end.",
                    PrimaryButtonText = "End stream",
                    CloseButtonText = "Keep streaming",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = Content.XamlRoot,
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }
            }

            await RunStudioOperationAsync(async () =>
            {
                await production.Engine.StopBroadcastAsync();
                await App.YouTubeChat.StopAsync();
            }, "The stream has ended. The preview keeps running.");
            return;
        }

        // Collected during Go Live and shown after it, so "Connecting…" cannot cover them.
        var targetWarnings = new List<string>();
        var broadcastStarted = false;
        await RunStudioOperationAsync(async () =>
        {
            var targets = await BuildBroadcastTargetsAsync(App.Configuration!, targetWarnings);
            if (!production.Engine.IsRunning)
            {
                await EnsureDevicesSelectedAsync();
                await production.StartPreviewAsync();
            }

            App.ChatOverlay.SetYouTubeMessages([]);
            App.ChatOverlay.SetRelayMessages(App.RelayInvitations.ChatMessages.Select(message =>
                new BroadcastChatLine(message.SenderName, message.Text, message.SentAt)));
            await FfmpegService.ValidateVideoEncoderAsync(App.Configuration!.Capture.VideoEncoder);
            await MatchQualityToUploadAsync(production, targets.Count, targetWarnings);
            await production.Engine.StartBroadcastAsync(targets);
            broadcastStarted = true;
            App.EventStore?.Record("info", $"Started broadcast to {string.Join(", ", targets.Select(target => target.Name))}");

            if (App.Configuration.Recording.AutoRecordWithStream && !production.Engine.IsRecording)
            {
                await production.Engine.StartRecordingAsync($"VortexDQ-{DateTime.Now:yyyyMMdd-HHmmss}");
            }
            if (App.Configuration.Broadcast.YouTubeChatEnabled)
            {
                try
                {
                    await App.YouTubeChat.StartAsync(VortexDQStudio.Accounts.OAuthClients.Google(App.Configuration.Broadcast.YouTubeOAuthClientId));
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException
                    or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    targetWarnings.Add($"YouTube chat could not connect: {exception.Message}");
                }
            }
        }, "Connecting to your destinations…");

        if (broadcastStarted && targetWarnings.Count > 0)
        {
            ShowStudioMessage("Live, with notes: " + string.Join(" ", targetWarnings), InfoBarSeverity.Warning);
        }
    }

    /// <summary>
    /// Measures the upload and, when the chosen quality would not fit once per platform, lowers it
    /// for this stream to the best preset that does (a smooth 1080p beats a buffering 1440p).
    /// The saved choice is untouched; the next Go Live starts from it again.
    /// </summary>
    private async Task MatchQualityToUploadAsync(ProductionController production, int platforms, List<string> notes)
    {
        var broadcast = App.Configuration!.Broadcast;
        if (production.StreamQualityOverride is not null && !production.Engine.IsBroadcasting)
        {
            // A fresh Go Live starts from the saved quality again.
            production.StreamQualityOverride = null;
            await production.ApplyConfigurationAsync();
        }

        if (!broadcast.MatchQualityToUpload || production.Engine.IsBroadcasting)
        {
            return;
        }

        int uploadKbps;
        try
        {
            ShowStudioMessage("Checking your upload speed…", InfoBarSeverity.Informational);
            uploadKbps = await UploadSpeedTest.MeasureAsync();
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or OperationCanceledException or IOException)
        {
            notes.Add("Your upload speed could not be measured, so the stream uses your chosen quality.");
            return;
        }

        var measured = $"{uploadKbps / 1000.0:0.#} Mb/s";
        if (QualityPresets.FitToUpload(broadcast, uploadKbps, platforms) is not { } preset)
        {
            App.EventStore?.Record("info", $"Upload {measured}: chosen quality fits {platforms} platform(s).");
            return;
        }

        var before = $"{broadcast.Height}p{broadcast.Fps} at {broadcast.VideoBitrateKbps / 1000.0:0.#} Mb/s";
        production.StreamQualityOverride = preset;
        await production.ApplyConfigurationAsync();
        var platformText = platforms == 1 ? "1 platform" : $"{platforms} platforms";
        notes.Add($"Your upload is {measured}, too little for {before} to {platformText}, so this stream uses {preset.Label} ({preset.Height}p{preset.Fps}) to stay smooth for viewers.");
        if (QualityPresets.RequiredUploadKbps(preset.BitrateKbps, platforms) > uploadKbps)
        {
            notes.Add("Even that is more than your upload can carry: stream to fewer platforms at once.");
        }
    }

    private async Task ToggleRecordingAsync()
    {
        if (Production is not { } production || _studioOperation)
        {
            return;
        }

        if (production.Engine.IsRecording)
        {
            await RunStudioOperationAsync(async () => await production.Engine.StopRecordingAsync(), null);
            return;
        }

        await RunStudioOperationAsync(async () =>
        {
            if (!production.Engine.IsRunning)
            {
                await EnsureDevicesSelectedAsync();
                await production.StartPreviewAsync();
            }

            await FfmpegService.ValidateVideoEncoderAsync(App.Configuration!.Capture.VideoEncoder);
            var output = await production.Engine.StartRecordingAsync($"VortexDQ-{DateTime.Now:yyyyMMdd-HHmmss}");
            ShowStudioMessage($"Recording to {output.FilePath ?? production.Engine.Settings?.Recording.Directory}.", InfoBarSeverity.Success);
        }, null);
    }

    private async Task ToggleCameraAsync()
    {
        var capture = App.Configuration!.Capture;
        if (string.IsNullOrWhiteSpace(capture.WebcamDevice) && !capture.WebcamEnabled)
        {
            await EnsureDevicesSelectedAsync();
            if (string.IsNullOrWhiteSpace(capture.WebcamDevice))
            {
                ShowStudioMessage("No camera was found. Connect one, then choose it in Settings › Video.", InfoBarSeverity.Warning);
                return;
            }
        }

        capture.WebcamEnabled = !capture.WebcamEnabled;
        ActiveScene(App.Configuration).WebcamEnabled = capture.WebcamEnabled;
        await SaveAndApplyAsync(capture.WebcamEnabled ? "Camera on." : "Camera off and closed. Streams stay connected.");
    }

    private void ToggleMicrophone()
    {
        var configuration = App.Configuration!;
        configuration.AudioMixer.Microphone.Muted = !configuration.AudioMixer.Microphone.Muted;
        try
        {
            App.ConfigurationStore!.Save(configuration);
            Production?.ApplyMixer(configuration);
            ShowStudioMessage(configuration.AudioMixer.Microphone.Muted ? "Microphone muted." : "Microphone on.", InfoBarSeverity.Informational);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowStudioMessage($"Could not save the microphone setting: {exception.Message}", InfoBarSeverity.Error);
        }

        UpdateStudioButtons();
    }

    private async Task ToggleBreakAsync()
    {
        var capture = App.Configuration!.Capture;
        capture.LocalOnBreak = !capture.LocalOnBreak;
        await SaveAndApplyAsync(capture.LocalOnBreak
            ? "You're on a break: your camera and microphone are off the program."
            : "Welcome back: your camera and microphone are on the program again.");
    }

    private async Task SetDirectorEnabledAsync(bool enabled)
    {
        App.Configuration!.Director.Enabled = enabled;
        await SaveAndApplyAsync(enabled ? "Automatic directing is on." : "Automatic directing is off. Select scenes by hand.");
    }

    private async Task SelectSceneAsync(string name)
    {
        if (Production is not { } production)
        {
            // No streaming engine yet (FFmpeg missing): still remember the choice and show it.
            var configuration = App.Configuration!;
            if (configuration.Scenes.FirstOrDefault(scene => string.Equals(scene.Name, name, StringComparison.OrdinalIgnoreCase)) is { } chosen)
            {
                configuration.ActiveSceneName = chosen.Name;
                try
                {
                    App.ConfigurationStore!.Save(configuration);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    ShowStudioMessage(exception.Message, InfoBarSeverity.Error);
                }

                RenderSceneList();
            }

            return;
        }

        try
        {
            production.SelectScene(name);
            App.ConfigurationStore!.Save(App.Configuration!);
            RenderSceneList();
            if (_previewEditMode)
            {
                var scene = ActiveScene(App.Configuration!);
                StudioCanvasEditor.LoadScene(scene.Layers, App.Configuration!.Capture.PreviewWidth, App.Configuration.Capture.PreviewHeight);
            }

            ShowStudioMessage(production.Director.Preferences.Enabled
                ? $"{name} is on air. The AutoDirector waits until you resume it."
                : $"{name} is on air.", InfoBarSeverity.Informational);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowStudioMessage(exception.Message, InfoBarSeverity.Error);
        }

        await Task.CompletedTask;
    }

    private void AddScene(bool duplicate)
    {
        var configuration = App.Configuration!;
        if (configuration.Scenes.Count >= 32)
        {
            ShowStudioMessage("A maximum of 32 scenes is supported.", InfoBarSeverity.Warning);
            return;
        }

        var current = ActiveScene(configuration);
        var scene = new StudioSceneConfiguration
        {
            Name = UniqueSceneName(configuration.Scenes, duplicate ? $"{current.Name} copy" : "Scene"),
            CaptureTarget = current.CaptureTarget,
            WebcamEnabled = current.WebcamEnabled,
            PartyMode = current.PartyMode,
            Layers = duplicate ? current.Layers.Select(layer => CloneSceneLayer(layer) is var copy ? WithNewId(copy) : copy).ToList() : [],
        };
        configuration.Scenes.Insert(configuration.Scenes.IndexOf(current) + 1, scene);
        try
        {
            configuration.Validate();
            App.ConfigurationStore!.Save(configuration);
            RenderSceneList();
            ShowStudioMessage($"Added {scene.Name}. Select it, then Edit layout to design it.", InfoBarSeverity.Success);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            configuration.Scenes.Remove(scene);
            ShowStudioMessage(exception.Message, InfoBarSeverity.Error);
        }
    }

    private async Task RenameSceneAsync()
    {
        var configuration = App.Configuration!;
        var scene = ActiveScene(configuration);
        var box = new TextBox { Text = scene.Name, MaxLength = 64 };
        var dialog = new ContentDialog
        {
            Title = "Rename scene",
            Content = box,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var name = box.Text.Trim();
        if (name.Length == 0 || configuration.Scenes.Any(candidate => !ReferenceEquals(candidate, scene)
            && string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowStudioMessage("Choose a name that no other scene uses.", InfoBarSeverity.Warning);
            return;
        }

        var previous = scene.Name;
        scene.Name = name;
        configuration.ActiveSceneName = name;
        if (string.Equals(configuration.Director.FallbackScene, previous, StringComparison.OrdinalIgnoreCase))
        {
            configuration.Director.FallbackScene = name;
        }

        try
        {
            configuration.Validate();
            App.ConfigurationStore!.Save(configuration);
            RenderSceneList();
            if (Production is { Engine.IsRunning: true } production && production.Mode == DirectingMode.Manual)
            {
                // The scene on air was renamed: put it back on air under its new name.
                production.SelectScene(name);
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            scene.Name = previous;
            configuration.ActiveSceneName = previous;
            ShowStudioMessage(exception.Message, InfoBarSeverity.Error);
        }
    }

    private async Task DeleteSceneAsync()
    {
        var configuration = App.Configuration!;
        if (configuration.Scenes.Count == 1)
        {
            ShowStudioMessage("Keep at least one scene.", InfoBarSeverity.Warning);
            return;
        }

        var scene = ActiveScene(configuration);
        var dialog = new ContentDialog
        {
            Title = $"Delete {scene.Name}?",
            Content = "The scene and its layout are removed. Imported images stay on disk.",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var index = configuration.Scenes.IndexOf(scene);
        configuration.Scenes.Remove(scene);
        var next = configuration.Scenes[Math.Min(index, configuration.Scenes.Count - 1)];
        var previousFallback = configuration.Director.FallbackScene;
        if (string.Equals(previousFallback, scene.Name, StringComparison.OrdinalIgnoreCase))
        {
            // The AutoDirector must not keep falling back to a scene that no longer exists.
            configuration.Director.FallbackScene = "";
        }

        try
        {
            configuration.ActiveSceneName = next.Name;
            configuration.Validate();
            App.ConfigurationStore!.Save(configuration);
            await SelectSceneAsync(next.Name);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            configuration.Scenes.Insert(index, scene);
            configuration.ActiveSceneName = scene.Name;
            configuration.Director.FallbackScene = previousFallback;
            ShowStudioMessage(exception.Message, InfoBarSeverity.Error);
        }
    }

    private void ToggleLayoutEditor()
    {
        _previewEditMode = !_previewEditMode;
        var configuration = App.Configuration!;
        var scene = ActiveScene(configuration);
        StudioCanvasEditor.LoadScene(scene.Layers, configuration.Capture.PreviewWidth, configuration.Capture.PreviewHeight);
        StudioCanvasEditor.Visibility = _previewEditMode ? Visibility.Visible : Visibility.Collapsed;
        StudioCanvasEditor.IsHitTestVisible = _previewEditMode;
        SetStudioButtonLabel(_layoutButton, _previewEditMode ? "Done editing" : "Edit layout");
        ShowStudioMessage(
            _previewEditMode
                ? $"Editing {scene.Name}: drag to move, drag the top handle to rotate, Shift-drag a corner to crop, right-click a layer for more. Changes go on air without reconnecting your stream."
                : "Layout editing is off.",
            InfoBarSeverity.Informational);
    }

    private async void StudioCanvasEditor_SceneCommitted(object? sender, SceneCanvasChangedEventArgs args)
    {
        var configuration = App.Configuration!;
        var scene = ActiveScene(configuration);
        var previous = scene.Layers.Select(CloneSceneLayer).ToList();
        scene.Layers = args.Layers.Select(CloneSceneLayer).ToList();
        try
        {
            configuration.Validate();
            App.ConfigurationStore!.Save(configuration);
            if (Production is { Engine.IsRunning: true } production)
            {
                if (production.Mode == DirectingMode.Manual)
                {
                    production.SelectScene(scene.Name);
                }
                else
                {
                    await production.ApplyConfigurationAsync();
                }
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException)
        {
            scene.Layers = previous;
            StudioCanvasEditor.LoadScene(scene.Layers, configuration.Capture.PreviewWidth, configuration.Capture.PreviewHeight);
            ShowStudioMessage($"Could not apply the layout change: {exception.Message}", InfoBarSeverity.Error);
        }
    }

    private async Task SaveAndApplyAsync(string successMessage)
    {
        var configuration = App.Configuration!;
        try
        {
            configuration.Validate();
            App.ConfigurationStore!.Save(configuration);
            if (Production is { } production)
            {
                await production.ApplyConfigurationAsync();
            }

            ShowOperationMessage(successMessage, InfoBarSeverity.Success);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            ShowOperationMessage(exception.Message, InfoBarSeverity.Error);
        }

        UpdateStudioButtons();
    }

    private async Task RunStudioOperationAsync(Func<Task> operation, string? message)
    {
        _studioOperation = true;
        UpdateStudioButtons();
        try
        {
            await operation();
            if (message is not null)
            {
                ShowStudioMessage(message, InfoBarSeverity.Informational);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or InvalidDataException
            or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException
            or FileNotFoundException or VortexDQ.Studio.Auth.VortexDQAuthException)
        {
            ShowStudioMessage(exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _studioOperation = false;
            UpdateStudioButtons();
        }
    }

    /// <summary>Finds a camera and microphone the first time so the preview never starts blind.</summary>
    private async Task EnsureDevicesSelectedAsync()
    {
        var capture = App.Configuration!.Capture;
        if (!string.IsNullOrWhiteSpace(capture.WebcamDevice) && !string.IsNullOrWhiteSpace(capture.MicrophoneDevice))
        {
            return;
        }

        try
        {
            var devices = await FfmpegService.ListDirectShowDevicesAsync();
            var changed = false;
            if (string.IsNullOrWhiteSpace(capture.WebcamDevice) && devices.Video.Count > 0)
            {
                capture.WebcamDevice = devices.Video[0];
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(capture.MicrophoneDevice) && devices.Audio.Count > 0)
            {
                capture.MicrophoneDevice = devices.Audio[0];
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(capture.WebcamDevice) && capture.WebcamEnabled)
            {
                capture.WebcamEnabled = false;
                changed = true;
                ShowStudioMessage("No camera was found, so the preview starts without one.", InfoBarSeverity.Warning);
            }

            if (changed)
            {
                App.ConfigurationStore!.Save(App.Configuration);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException
            or FileNotFoundException or System.ComponentModel.Win32Exception)
        {
            ShowStudioMessage($"Could not list cameras and microphones: {exception.Message}", InfoBarSeverity.Warning);
        }
    }

    /// <summary>Destinations from the saved stream setup (keys come from Windows Credential Manager).</summary>
    private static async Task<List<BroadcastTarget>> BuildBroadcastTargetsAsync(StudioConfiguration configuration, List<string> warnings)
    {
        var broadcast = configuration.Broadcast;
        broadcast.Validate();
        var targets = new List<BroadcastTarget>();
        var platform = GetEffectiveBroadcastPlatform(broadcast);
        if (broadcast.Protocol == "srt")
        {
            var host = App.Credentials.Get("VortexDQ Studio Media Server", "default") ?? "";
            var token = string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(broadcast.StreamName)
                ? null
                : GetSavedPublishToken(host, broadcast.Port, broadcast.StreamName);
            if (!string.IsNullOrWhiteSpace(token))
            {
                targets.Add(new BroadcastTarget("primary", "VortexDQ media server", "srt",
                    PublishTargets.BuildSrtUrl(host, broadcast.Port, broadcast.StreamName, token, broadcast.SrtLatencyMilliseconds), platform));
            }
            else if (App.Login.IsSignedIn)
            {
                // Nothing entered by hand: the signed-in VortexDQ account provides the media
                // server, the stream name (in this account's room) and a fresh publish token.
                var media = await App.Login.GetMediaCredentialsAsync([("program", "publish")]);
                var credential = media.Credentials.Single();
                targets.Add(new BroadcastTarget("primary", "VortexDQ media server", "srt",
                    PublishTargets.BuildSrtUrl(media.SrtHost, media.SrtPort, credential.Name, credential.Token, broadcast.SrtLatencyMilliseconds), platform));
            }
            else if (broadcast.AdditionalDestinations.Any(destination => destination.Enabled))
            {
                // Multistream still goes ahead; only the VortexDQ media server is left out.
                warnings.Add("Not sending to the VortexDQ media server: sign in under Settings › Accounts to include it. Your other platforms are live.");
            }
            else
            {
                throw new InvalidOperationException("Sign in to your VortexDQ account (Settings › Accounts) and the media server is filled in for you, or enter it in Settings › Streaming.");
            }
        }
        else
        {
            var legacy = string.IsNullOrWhiteSpace(broadcast.Platform) && platform == "custom";
            var server = GetSavedDirectCredential("VortexDQ Studio Direct Stream URLs", platform, legacy);
            var key = GetSavedDirectCredential("VortexDQ Studio Direct Stream Keys", platform, legacy);
            if (string.IsNullOrWhiteSpace(server))
            {
                throw new InvalidOperationException("Finish your stream setup first: Settings › Streaming needs a server and stream key.");
            }

            var name = platform switch
            {
                "youtube" => "YouTube",
                "twitch" => "Twitch",
                _ => "Your platform",
            };
            targets.Add(new BroadcastTarget("primary", name, broadcast.Protocol, PublishTargets.BuildRtmpUrl(broadcast.Protocol, server, key), platform));
        }

        foreach (var destination in broadcast.AdditionalDestinations.Where(destination => destination.Enabled))
        {
            // One unfinished platform never blocks the others: it is skipped with a note.
            var url = App.Credentials.Get("VortexDQ Studio Multistream URLs", GetMultistreamCredentialAccount(destination.Id));
            try
            {
                url = PublishTargets.ValidatePublishUrl(url ?? "");
            }
            catch (ArgumentException)
            {
                warnings.Add($"Skipped {destination.Name}: paste its stream key in Settings › Streaming › More platforms.");
                continue;
            }

            var scheme = new Uri(url).Scheme;
            targets.Add(new BroadcastTarget(destination.Id, destination.Name, scheme, url, destination.Platform));
        }

        if (targets.Count == 0)
        {
            throw new InvalidOperationException("No platform is ready to stream to. Add a stream key in Settings › Streaming.");
        }

        // Every platform gets the same encode. Twitch refuses or stutters above about 8 Mb/s.
        if (broadcast.VideoBitrateKbps > 8000
            && targets.Any(target => target.Platform == "twitch" || target.PublishUrl.Contains("live-video.net", StringComparison.OrdinalIgnoreCase) || target.PublishUrl.Contains("twitch.tv", StringComparison.OrdinalIgnoreCase)))
        {
            warnings.Add($"Twitch is in your list and the stream is {broadcast.VideoBitrateKbps / 1000} Mb/s. Twitch viewers may buffer above 8 Mb/s: choose the Balanced quality (6 Mb/s) when Twitch is included.");
        }

        return targets;
    }

    // ------------------------------------------------------------------ events

    private void OnPreviewFrame(PreviewFrame frame)
    {
        if (!DispatcherQueue.TryEnqueue(() => ApplyPreviewFrame(frame)))
        {
            frame.Dispose();
            Interlocked.Exchange(ref _previewFramePending, 0);
        }
    }

    private bool TryReservePreviewFrame() => Interlocked.CompareExchange(ref _previewFramePending, 1, 0) == 0;

    private void ApplyPreviewFrame(PreviewFrame frame)
    {
        try
        {
            if (_previewImage is null || _currentSection != "Studio")
            {
                return;
            }

            // Raw BGRA frames go straight into a reused WriteableBitmap: no decode, no allocation.
            if (_previewBitmap is null || _previewBitmap.PixelWidth != frame.Width || _previewBitmap.PixelHeight != frame.Height)
            {
                _previewBitmap = new WriteableBitmap(frame.Width, frame.Height);
            }

            using (var pixels = _previewBitmap.PixelBuffer.AsStream())
            {
                pixels.Write(frame.Pixels.Span);
            }

            _previewBitmap.Invalidate();
            if (!ReferenceEquals(_previewImage.Source, _previewBitmap))
            {
                _previewImage.Source = _previewBitmap;
            }

            _previewImage.Visibility = Visibility.Visible;
            if (_previewPlaceholder is not null)
            {
                _previewPlaceholder.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or COMException or ObjectDisposedException)
        {
            if (_previewStatus is not null)
            {
                _previewStatus.Text = $"A preview frame could not be shown: {exception.Message}";
            }
        }
        finally
        {
            frame.Dispose();
            Interlocked.Exchange(ref _previewFramePending, 0);
        }
    }

    private void OnEngineState(EngineState state, string detail) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_currentSection != "Studio")
        {
            return;
        }

        if (state == EngineState.Stopped)
        {
            StudioPreviewImage.Source = null;
            StudioPreviewImage.Visibility = Visibility.Collapsed;
            StudioPreviewPlaceholder.Text = "The preview is off. Select Start preview to open your camera, microphone and screen.";
            StudioPreviewPlaceholder.Visibility = Visibility.Visible;
        }
        else if (state == EngineState.Recovering)
        {
            ShowStudioMessage("The composition stopped unexpectedly and is restarting. Your stream and recording stay connected.", InfoBarSeverity.Warning);
        }

        UpdateStudioButtons();
    });

    private void OnOutputChanged(OutputStatus status) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_currentSection != "Studio")
        {
            return;
        }

        switch (status.State)
        {
            case OutputState.Failed:
                ShowStudioMessage(status.Detail, InfoBarSeverity.Error);
                break;
            case OutputState.Reconnecting:
                ShowStudioMessage(status.Detail, InfoBarSeverity.Warning);
                break;
            case OutputState.Live when status.Kind == OutputKind.Broadcast:
                ShowStudioMessage(status.Detail, InfoBarSeverity.Success);
                break;
            case OutputState.Stopped when status.Kind == OutputKind.Recording:
                ShowStudioMessage(status.Detail, InfoBarSeverity.Success);
                break;
        }

        UpdateStudioButtons();
        RenderOutputs();
    });

    private void OnEngineEvent(EngineEvent engineEvent)
    {
        App.EventStore?.Record(engineEvent.Severity, engineEvent.Message);
    }

    private void OnProgramChanged(ProgramComposition program, string reason) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_currentSection == "Studio")
        {
            StudioProgramText.Text = $"· {program.SceneName}";
            RenderDirectorStatus();
        }
    });

    private void OnProductionNotice(string message, bool isError) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_currentSection == "Studio")
        {
            ShowStudioMessage(message, isError ? InfoBarSeverity.Error : InfoBarSeverity.Warning);
        }
    });

    private void OnRosterChanged(IReadOnlyList<GuestStatus> guests) => DispatcherQueue.TryEnqueue(() => RenderGuests(guests));

    // Already on the UI thread (App raises it through the dispatcher).
    private void OnGuestReportsChanged() => RenderGuests(App.Production?.Roster.Guests ?? []);

    private void OnDirectorDecision(DirectorDecision decision)
    {
        if (!decision.Switched)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_directorDecision is not null)
            {
                _directorDecision.Text = $"{decision.At.ToLocalTime():T} · {decision.Chosen} · {decision.Reason}";
            }
        });
    }

    private void OnLevels(IReadOnlyList<AudioChannelLevel> levels)
    {
        lock (_levels)
        {
            foreach (var level in levels)
            {
                _levels[level.ChannelId] = level;
            }
        }
    }

    // ------------------------------------------------------------------ status

    private void UpdateStudioButtons()
    {
        var production = Production;
        var running = production?.Engine.IsRunning == true;
        var live = production?.Engine.IsBroadcasting == true;
        var recording = production?.Engine.IsRecording == true;
        var configuration = App.Configuration!;
        var busy = _studioOperation || production is null;

        if (_previewButton is not null)
        {
            SetStudioButtonLabel(_previewButton, running ? "Stop preview" : "Start preview");
            _previewButton.IsEnabled = !busy && !(running && (live || recording));
            ToolTipService.SetToolTip(_previewButton, running && (live || recording)
                ? "The stream and recording use this capture; end them first."
                : running ? "Close the camera, microphone and screen capture." : "Open your camera, microphone and screen.");
        }

        if (_goLiveButton is not null)
        {
            SetStudioButtonLabel(_goLiveButton, live ? "End stream" : "Go live");
            _goLiveButton.IsEnabled = !busy;
        }

        if (_recordButton is not null)
        {
            SetStudioButtonLabel(_recordButton, recording ? "Stop recording" : "Record");
            _recordButton.IsEnabled = !busy;
        }

        if (_cameraButton is not null)
        {
            SetStudioButtonLabel(_cameraButton, configuration.Capture.WebcamEnabled ? "Camera on" : "Camera off");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_cameraButton, configuration.Capture.WebcamEnabled ? "Turn camera off" : "Turn camera on");
            _cameraButton.IsEnabled = !busy;
        }

        if (_micButton is not null)
        {
            var muted = configuration.AudioMixer.Microphone.Muted;
            SetStudioButtonLabel(_micButton, muted ? "Mic muted" : "Mic on");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_micButton, muted ? "Unmute microphone" : "Mute microphone");
        }

        if (_breakButton is not null)
        {
            SetStudioButtonLabel(_breakButton, configuration.Capture.LocalOnBreak ? "End break" : "Take a break");
            _breakButton.IsEnabled = !busy;
        }

        StudioStateBadge.Text = live && recording ? "LIVE · REC" : live ? "LIVE" : recording ? "REC" : running ? "Preview" : "Off";
        StudioStateDot.Fill = (Brush)Application.Current.Resources[live || recording ? "VortexDangerTextBrush" : "VortexSuccessBrush"];
    }

    private bool _windowMinimized;
    private bool _previewVisibilityHooked;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _previewVisibilityDebounce;

    /// <summary>
    /// Drops the preview to a low rate while it cannot be seen (window minimized or another page
    /// open) and restores it when the Studio is visible again. Debounced so quick page flips do
    /// not restart the composer each time.
    /// </summary>
    private void UpdatePreviewVisibility()
    {
        if (!_previewVisibilityHooked && App.Window?.AppWindow is { } appWindow)
        {
            _previewVisibilityHooked = true;
            appWindow.Changed += (sender, _) =>
            {
                var minimized = sender.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
                if (minimized != _windowMinimized)
                {
                    _windowMinimized = minimized;
                    UpdatePreviewVisibility();
                }
            };
        }

        _previewVisibilityDebounce ??= DispatcherQueue.CreateTimer();
        _previewVisibilityDebounce.Stop();
        _previewVisibilityDebounce.Interval = TimeSpan.FromMilliseconds(1500);
        _previewVisibilityDebounce.IsRepeating = false;
        _previewVisibilityDebounce.Tick -= ApplyPreviewVisibility;
        _previewVisibilityDebounce.Tick += ApplyPreviewVisibility;
        _previewVisibilityDebounce.Start();
    }

    private async void ApplyPreviewVisibility(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (Production is not { } production)
        {
            return;
        }

        var background = _windowMinimized || _currentSection != "Studio";
        if (production.PreviewInBackground == background)
        {
            return;
        }

        production.PreviewInBackground = background;
        App.WriteDebugLog(background ? "preview: background (low rate)" : "preview: visible (full rate)");
        if (production.Engine.IsRunning)
        {
            try
            {
                await production.ApplyConfigurationAsync();
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException or InvalidDataException)
            {
                App.WriteDebugLog($"preview: rate change failed: {exception.Message}");
            }
        }
    }

    private StreamHealthGuard? _healthGuard;
    private DateTimeOffset _lastHealthSample = DateTimeOffset.MinValue;
    private bool _healthAdjusting;

    /// <summary>
    /// "Keep my stream smooth": while live, samples the stream's health every 2 s and, when it
    /// stays unhealthy, moves this stream to the next lower preset (the saved choice is kept).
    /// Runs on every page, not only while the Studio is shown.
    /// </summary>
    private async void GuardStreamHealth()
    {
        if (Production is not { } production || !production.Engine.IsBroadcasting || App.Configuration is not { } configuration)
        {
            _healthGuard = null;
            return;
        }

        var broadcast = configuration.Broadcast;
        var now = DateTimeOffset.UtcNow;
        if (!broadcast.KeepStreamSmooth || _healthAdjusting || now - _lastHealthSample < TimeSpan.FromSeconds(2))
        {
            return;
        }

        _lastHealthSample = now;
        _healthGuard ??= new StreamHealthGuard(production.StreamQualityOverride
            ?? QualityPresets.Streaming.Where(preset => preset.BitrateKbps <= broadcast.VideoBitrateKbps).OrderByDescending(preset => preset.BitrateKbps).FirstOrDefault()
            ?? QualityPresets.Streaming[0]);
        var metrics = production.Engine.Metrics;
        var composer = metrics.ComposerMetrics;
        var broadcasts = metrics.Outputs.Where(output => output.Kind == VortexDQStudio.Production.Outputs.OutputKind.Broadcast).ToList();
        var sample = new StreamHealthSample(
            now,
            composer?.Speed,
            composer?.DroppedFrames ?? 0,
            composer?.DuplicatedFrames ?? 0,
            Math.Min(60, _healthGuard.Current.Fps),
            broadcasts.Count == 0 ? 0 : broadcasts.Max(output => output.QueuedMilliseconds),
            broadcasts.Sum(output => output.Resyncs));
        if (_healthGuard.Observe(sample) is not { } action)
        {
            return;
        }

        App.WriteDebugLog($"stream health: {action.Reason} -> {action.Preset.Id}");
        if (action.Preset == production.StreamQualityOverride || (production.StreamQualityOverride is null && action.Preset.BitrateKbps >= broadcast.VideoBitrateKbps))
        {
            ShowStudioMessage(action.Reason, InfoBarSeverity.Warning);
            return;
        }

        _healthAdjusting = true;
        try
        {
            production.StreamQualityOverride = action.Preset;
            await production.ApplyConfigurationAsync();
            ShowStudioMessage($"Stream lowered to {action.Preset.Label} ({action.Preset.Height}p{action.Preset.Fps}) to stay smooth. {action.Reason}", InfoBarSeverity.Warning);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException or InvalidDataException)
        {
            ShowStudioMessage($"The stream quality could not be lowered automatically: {exception.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            _healthAdjusting = false;
        }
    }

    private void RefreshStudioStatus()
    {
        if (_currentSection != "Studio" || Production is not { } production)
        {
            return;
        }

        try
        {
            _lastUsage = _usageSampler?.Sample();
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _lastUsage = null;
        }

        var metrics = production.Engine.Metrics;
        StudioMetricsPanel.Visibility = production.Engine.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        StudioMetricsText.Text = DescribeMetrics(metrics, _lastUsage);
        RenderOutputs();
        RenderAudioLevels();
        RenderDirectorStatus();
        RenderGuests(production.Roster.Guests);
    }

    internal static string DescribeMetrics(ProductionMetrics metrics, SystemUsage? usage)
    {
        var parts = new List<string>();
        if (metrics.ComposerMetrics is { } composer)
        {
            parts.Add($"Preview {composer.PreviewFramesPerSecond:0} fps");
            if (composer.CaptureToPreview.Average is { } preview)
            {
                parts.Add($"preview {preview:0} ms after capture (p95 {composer.CaptureToPreview.P95:0})");
            }
        }

        if (metrics.CaptureToEncode.Average is { } encode && metrics.Outputs.Count > 0)
        {
            parts.Add($"encoded {encode:0} ms after capture");
        }

        foreach (var output in metrics.Outputs.Where(output => output.State is OutputState.Live or OutputState.Reconnecting))
        {
            parts.Add($"{output.Name} {output.BitrateKbps / 1000:0.0} Mb/s"
                + (output.QueuedMilliseconds > 500 ? $", {output.QueuedMilliseconds:0} ms queued" : "")
                + (output.Resyncs > 0 ? $", {output.Resyncs} drops" : ""));
        }

        if (metrics.ComposerMetrics is { DroppedFrames: > 0 } dropping)
        {
            parts.Add($"{dropping.DroppedFrames} frames dropped");
        }

        if (usage is not null)
        {
            parts.Add($"CPU app {usage.AppCpuPercent:0}% · media {usage.MediaCpuPercent:0}%");
            if (usage.Gpu3dPercent is { } gpu)
            {
                parts.Add($"GPU {gpu:0}%" + (usage.GpuEncodePercent is { } nvenc ? $" · encoder {nvenc:0}%" : ""));
            }

            parts.Add($"RAM {(usage.AppMemoryBytes + usage.MediaMemoryBytes) / 1024d / 1024d:0} MB");
        }

        parts.Add("Network latency to platforms cannot be measured over RTMP; SRT uses its configured latency.");
        return string.Join(" · ", parts);
    }

    private void RenderDirectorStatus()
    {
        if (Production is not { } production || _directorStatus is null || _resumeDirectorButton is null)
        {
            return;
        }

        var enabled = production.Director.Preferences.Enabled;
        var overridden = production.Director.IsOverridden;
        _directorStatus.Text = !enabled
            ? $"Off · on air: {production.ProgramDescription}"
            : !production.Director.IsHealthy
                ? $"Unavailable · holding {production.ProgramDescription}"
                : overridden
                    ? $"Manual control · on air: {production.ProgramDescription}"
                    : $"Automatic · on air: {production.ProgramDescription}";
        _resumeDirectorButton.Visibility = enabled && overridden ? Visibility.Visible : Visibility.Collapsed;
        if (_directorSwitch is not null && _directorSwitch.IsOn != enabled)
        {
            _directorSwitch.IsOn = enabled;
        }
    }

    private void RenderGuests(IReadOnlyList<GuestStatus> guests)
    {
        if (_guestsList is null || _currentSection != "Studio")
        {
            return;
        }

        _guestsList.Children.Clear();
        if (guests.Count == 0)
        {
            _guestsList.Children.Add(Body("No guests yet. Select Invite guests to send an invite; approved guests appear here."));
            return;
        }

        var breaks = App.Configuration!.Capture.BreakParticipants;
        foreach (var guest in guests)
        {
            var row = new StackPanel { Spacing = 3 };
            var state = guest.Connection switch
            {
                ParticipantConnection.Connected => guest.Speaking ? "Speaking" : "Connected",
                ParticipantConnection.Connecting => "Connecting…",
                ParticipantConnection.Reconnecting => "Reconnecting…",
                ParticipantConnection.Failed => "Failed",
                _ => "Not connected",
            };
            var onBreak = breaks.Contains(guest.Name, StringComparer.OrdinalIgnoreCase);
            row.Children.Add(new TextBlock
            {
                Text = $"{guest.Name} · {(onBreak ? "On break" : state)}" + (guest.ScreenLive ? " · sharing screen" : ""),
                FontWeight = guest.Speaking ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            });
            row.Children.Add(new ProgressBar
            {
                Minimum = -60,
                Maximum = 0,
                Value = Math.Clamp(guest.LevelDbfs, -60, 0),
                Height = 4,
            });
            // An invited guest's own report beats guessing from this side's read error ("no stream"
            // only says nothing arrived, not why).
            var report = App.Production?.LiveGuests.FirstOrDefault(live => string.Equals(live.DisplayName, guest.Name, StringComparison.OrdinalIgnoreCase)) is { } reporting
                && App.GuestReports.TryGetValue(reporting.GuestClientId, out var reported)
                    ? reported
                    : ((string State, string Detail, DateTimeOffset At)?)null;
            var detail = guest.Connection == ParticipantConnection.Connected
                ? $"{guest.FramesPerSecond:0} fps · audio buffer {guest.AudioBufferedMilliseconds} ms" + (guest.Reconnects > 0 ? $" · {guest.Reconnects} reconnects" : "")
                : report is { } fromGuest && fromGuest.Detail.Length > 0
                    ? $"{guest.Name}'s app ({fromGuest.At.ToLocalTime():HH:mm:ss}): {fromGuest.Detail}"
                : guest.LastError is { Length: > 0 } lastError
                    ? GuestCameraPublisher.Explain(lastError, GuestShareKind.Camera)
                    : "Waiting for the guest's camera.";
            var info = Body(detail);
            info.FontSize = 11;
            info.Opacity = 0.7;
            row.Children.Add(info);
            var breakSwitch = new ToggleSwitch { Header = "Break", IsOn = onBreak, OnContent = "On break (muted)", OffContent = "Off", MinWidth = 0 };
            var name = guest.Name;
            breakSwitch.Toggled += async (_, _) =>
            {
                var list = App.Configuration!.Capture.BreakParticipants;
                list.RemoveAll(entry => string.Equals(entry, name, StringComparison.OrdinalIgnoreCase));
                if (breakSwitch.IsOn)
                {
                    list.Add(name);
                }

                await SaveAndApplyAsync(breakSwitch.IsOn ? $"{name} is on a break and muted." : $"{name} is back on air.");
            };
            row.Children.Add(breakSwitch);

            // Guests who joined with an invite: pick them for the screen, rename or remove them.
            if (App.Production?.LiveGuests.FirstOrDefault(live => string.Equals(live.DisplayName, guest.Name, StringComparison.OrdinalIgnoreCase)) is { } live)
            {
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var automatic = App.Configuration!.Director.Enabled;
                var show = new Button { Content = "On screen", IsEnabled = !automatic && guest.CameraLive };
                ToolTipService.SetToolTip(show, automatic
                    ? "The AutoDirector chooses who is on screen. Turn Automatic directing off to pick guests yourself."
                    : "Put this guest on air, large.");
                show.Click += (_, _) =>
                {
                    try
                    {
                        App.Production?.ShowGuest(name);
                        ShowStudioMessage($"{name} is on air.", InfoBarSeverity.Informational);
                    }
                    catch (InvalidOperationException exception)
                    {
                        ShowStudioMessage(exception.Message, InfoBarSeverity.Warning);
                    }
                };
                var rename = new Button { Content = "Rename" };
                rename.Click += async (_, _) => await RenameLiveGuestAsync(live.GuestClientId, name);
                var remove = new Button { Content = "Remove" };
                remove.Click += async (_, _) => await RemoveLiveGuestAsync(live.GuestClientId, name);
                actions.Children.Add(show);
                actions.Children.Add(rename);
                actions.Children.Add(remove);
                row.Children.Add(actions);
            }

            if (App.DebugMode && guest.LastError is { Length: > 0 } error)
            {
                var debug = Body($"Debug: {error}");
                debug.FontSize = 11;
                debug.IsTextSelectionEnabled = true;
                row.Children.Add(debug);
            }

            _guestsList.Children.Add(row);
        }
    }

    private async Task RenameLiveGuestAsync(string guestClientId, string currentName)
    {
        var box = new TextBox { Text = currentName, MaxLength = 64 };
        var dialog = new ContentDialog
        {
            Title = $"Rename {currentName}",
            Content = box,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || App.Production is not { } production)
        {
            return;
        }

        try
        {
            var newName = box.Text.Trim();
            // Scene tiles that showed this guest follow the new name.
            foreach (var layer in App.Configuration!.Scenes.SelectMany(scene => scene.Layers)
                .Where(layer => layer.Type == "guest" && string.Equals(layer.SourceName, currentName, StringComparison.OrdinalIgnoreCase)))
            {
                layer.SourceName = newName;
            }

            await production.RenameLiveGuestAsync(guestClientId, newName);
            App.ConfigurationStore!.Save(App.Configuration);
            ShowStudioMessage($"{currentName} is now {newName}.", InfoBarSeverity.Success);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or InvalidDataException)
        {
            ShowStudioMessage(exception.Message, InfoBarSeverity.Error);
        }
    }

    private async Task RemoveLiveGuestAsync(string guestClientId, string name)
    {
        var dialog = new ContentDialog
        {
            Title = $"Remove {name}?",
            Content = "They leave the show and their app stops sending. They can join again with a new invite.",
            PrimaryButtonText = "Remove",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            await App.RelayInvitations.RemoveGuestAsync(guestClientId);
            if (App.Production is { } production)
            {
                await production.RemoveLiveGuestAsync(guestClientId);
            }

            ShowStudioMessage($"{name} was removed from the show.", InfoBarSeverity.Informational);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or System.Net.WebSockets.WebSocketException)
        {
            ShowStudioMessage(exception.Message, InfoBarSeverity.Error);
        }
    }

    private void RenderAudioLevels()
    {
        if (_audioList is null)
        {
            return;
        }

        AudioChannelLevel[] levels;
        lock (_levels)
        {
            levels = _levels.Values.OrderBy(level => level.ChannelId == "mic" ? 0 : 1).ThenBy(level => level.ChannelId, StringComparer.Ordinal).ToArray();
        }

        _audioList.Children.Clear();
        if (levels.Length == 0)
        {
            _audioList.Children.Add(Body(Production?.Engine.IsRunning == true ? "No audio sources yet." : "Start the preview to see levels."));
            return;
        }

        foreach (var level in levels)
        {
            var name = level.ChannelId == "mic" ? "Microphone" : level.ChannelId.StartsWith("guest:", StringComparison.Ordinal) ? level.ChannelId[6..] : level.ChannelId;
            var label = Body($"{name}{(level.Muted ? " · muted" : level.Speaking ? " · speaking" : "")} · {Math.Max(-60, level.PeakDbfs):0} dB");
            label.FontSize = 12;
            _audioList.Children.Add(label);
            _audioList.Children.Add(new ProgressBar { Minimum = -60, Maximum = 0, Value = Math.Clamp(level.PeakDbfs, -60, 0), Height = 4 });
        }
    }

    private void RenderOutputs()
    {
        if (_outputsList is null || Production is not { } production)
        {
            return;
        }

        var outputs = production.Engine.Metrics.Outputs;
        _outputsList.Children.Clear();
        if (outputs.Count == 0)
        {
            _outputsList.Children.Add(Body("Not streaming or recording. Go live and Record can run at the same time."));
            return;
        }

        foreach (var output in outputs)
        {
            var row = new StackPanel { Spacing = 4 };
            var state = output.State switch
            {
                OutputState.Live => output.Kind == OutputKind.Recording ? "Recording" : "Live",
                OutputState.Connecting => "Connecting…",
                OutputState.Reconnecting => "Reconnecting…",
                OutputState.Stopping => "Finishing…",
                OutputState.Failed => "Failed",
                _ => output.State.ToString(),
            };
            var since = output.LiveSince is { } liveSince ? $" · {DateTimeOffset.UtcNow - liveSince:hh\\:mm\\:ss}" : "";
            row.Children.Add(new TextBlock { Text = $"{output.Name} · {state}{since}", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var detail = Body(output.Kind == OutputKind.Recording && output.FilePath is not null
                ? $"{output.FilePath} · {output.BytesWritten / 1024d / 1024d:0} MB"
                : $"{output.BitrateKbps / 1000:0.0} Mb/s" + (output.Restarts > 0 ? $" · {output.Restarts} reconnects" : ""));
            detail.FontSize = 11;
            detail.Opacity = 0.75;
            row.Children.Add(detail);
            if (output.Kind == OutputKind.Broadcast && output.State is OutputState.Live or OutputState.Connecting or OutputState.Reconnecting)
            {
                var stop = ActionButton($"Stop {output.Name}", null);
                var id = output.OutputId;
                stop.Click += async (_, _) => await RunStudioOperationAsync(
                    async () => await production.Engine.StopBroadcastAsync(id),
                    "That destination stopped; the others keep streaming.");
                row.Children.Add(stop);
            }

            _outputsList.Children.Add(row);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static StudioSceneConfiguration ActiveScene(StudioConfiguration configuration) =>
        configuration.Scenes.First(scene => string.Equals(scene.Name, configuration.ActiveSceneName, StringComparison.OrdinalIgnoreCase));

    private static StudioSceneLayerConfiguration WithNewId(StudioSceneLayerConfiguration layer)
    {
        layer.Id = Guid.NewGuid().ToString("N");
        return layer;
    }

    private static string UniqueSceneName(IReadOnlyCollection<StudioSceneConfiguration> scenes, string prefix)
    {
        var candidate = prefix.Length <= 64 ? prefix : prefix[..64];
        var index = 2;
        while (scenes.Any(scene => string.Equals(scene.Name, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            var suffix = $" {index++}";
            candidate = (prefix.Length + suffix.Length <= 64 ? prefix : prefix[..(64 - suffix.Length)]) + suffix;
        }

        return candidate;
    }
}
