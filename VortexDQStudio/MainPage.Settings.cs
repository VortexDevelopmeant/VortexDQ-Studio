using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using VortexDQStudio.Models;
using VortexDQStudio.Production.Runtime;
using VortexDQStudio.Services;
using VortexDQStudio.Studio;
using Windows.Storage.Pickers;

namespace VortexDQStudio;

/// <summary>
/// Settings: everyday options in eight Standard categories; technical options only under
/// Advanced Settings, which stays hidden until the user opens it. Search covers both levels and
/// labels Advanced results.
/// </summary>
public sealed partial class MainPage
{
    private static string _settingsCategory = "General";
    private InfoBar? _settingsInfo;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _mixerSaveTimer;

    private void RenderSettings(string? focus)
    {
        var configuration = App.Configuration!;
        var category = focus is not null && (SettingsCatalog.Categories.Contains(focus) || focus == "Advanced")
            ? focus
            : _settingsCategory;
        if (category == "Advanced" && !configuration.Interface.ShowAdvancedSettings)
        {
            category = "General";
        }

        _settingsCategory = category;
        RenderSettingsNavigation(category);
        switch (category)
        {
            case "Video":
                RenderVideoSettings();
                break;
            case "Audio":
                RenderAudioSettings();
                break;
            case "Streaming":
                RenderStreamingSettings();
                break;
            case "Recording":
                RenderRecordingSettings();
                break;
            case "Guests":
                RenderGuestSettings();
                break;
            case "AutoDirector":
                RenderDirectorSettings();
                break;
            case "Accounts":
                RenderAccountSettings();
                break;
            case "Quick fixes":
                RenderQuickFixes();
                break;
            case "Advanced":
                RenderAdvancedSettings();
                break;
            default:
                RenderGeneralSettings();
                break;
        }
    }

    private void OpenSettings(string category, string? highlight = null)
    {
        RenderSection($"Settings:{category}");
        if (highlight is not null)
        {
            DispatcherQueue.TryEnqueue(() => BringSettingIntoView(highlight));
        }
    }

    private void RenderSettingsNavigation(string current)
    {
        var configuration = App.Configuration!;
        var search = new AutoSuggestBox
        {
            PlaceholderText = "Search settings",
            QueryIcon = new SymbolIcon(Symbol.Find),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxWidth = 520,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(search, "Search settings");
        IReadOnlyList<SettingDescriptor> results = [];
        search.TextChanged += (sender, args) =>
        {
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
            {
                return;
            }

            results = SettingsCatalog.Search(sender.Text);
            sender.ItemsSource = results.Count == 0
                ? new[] { "No matching settings" }
                : results.Select(result => $"{result.Title} — {(result.Advanced ? "Advanced Settings" : result.Category)}").ToArray();
        };
        search.QuerySubmitted += (_, args) =>
        {
            var chosen = args.ChosenSuggestion as string;
            var setting = results.FirstOrDefault(result => chosen is not null && chosen.StartsWith(result.Title + " —", StringComparison.Ordinal))
                ?? (chosen is null ? results.FirstOrDefault() : null);
            if (setting is null)
            {
                return;
            }

            if (setting.Advanced && !configuration.Interface.ShowAdvancedSettings)
            {
                // Opening an Advanced result is an explicit choice to show Advanced Settings.
                configuration.Interface.ShowAdvancedSettings = true;
                TrySaveConfiguration();
            }

            OpenSettings(setting.Category, setting.Heading);
        };
        PageContent.Children.Add(search);

        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var category in SettingsCatalog.Categories)
        {
            var button = new Button
            {
                Content = category,
                Style = category == current ? (Style)Application.Current.Resources["AccentButtonStyle"] : null,
            };
            button.Click += (_, _) => OpenSettings(category);
            tabs.Children.Add(button);
        }

        var advanced = new Button
        {
            Content = "Advanced Settings",
            Style = current == "Advanced" ? (Style)Application.Current.Resources["AccentButtonStyle"] : null,
        };
        ToolTipService.SetToolTip(advanced, "Encoder, network, relay, diagnostics and AutoDirector tuning");
        advanced.Click += (_, _) =>
        {
            configuration.Interface.ShowAdvancedSettings = true;
            TrySaveConfiguration();
            OpenSettings("Advanced");
        };
        tabs.Children.Add(advanced);
        PageContent.Children.Add(new ScrollViewer
        {
            Content = tabs,
            HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });

        _settingsInfo = new InfoBar { IsOpen = false, IsClosable = true };
        PageContent.Children.Add(_settingsInfo);
    }

    private void BringSettingIntoView(string title)
    {
        foreach (var child in PageContent.Children)
        {
            if (child is Border { Child: StackPanel panel }
                && panel.Children.FirstOrDefault() is TextBlock heading
                && string.Equals(heading.Text, title, StringComparison.OrdinalIgnoreCase))
            {
                child.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.1 });
                return;
            }
        }
    }

    private void SettingsMessage(string message, InfoBarSeverity severity)
    {
        if (_settingsInfo is null)
        {
            AddMessage(message, severity);
            return;
        }

        _settingsInfo.Message = message;
        _settingsInfo.Severity = severity;
        _settingsInfo.IsOpen = true;
        _settingsInfo.StartBringIntoView();
    }

    private bool TrySaveConfiguration()
    {
        try
        {
            App.Configuration!.Validate();
            App.ConfigurationStore!.Save(App.Configuration);
            return true;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            SettingsMessage(exception.Message, InfoBarSeverity.Error);
            return false;
        }
    }

    /// <summary>
    /// Applies a change, saves it and hands it to the running production (no reconnects).
    /// Returns false, with the change undone, when it could not be saved.
    /// </summary>
    private async Task<bool> SaveSettingAsync(Action apply, Action rollback, string success, bool restartsPreviewSources = false)
    {
        apply();
        if (!TrySaveConfiguration())
        {
            rollback();
            return false;
        }

        try
        {
            if (App.Production is { } production)
            {
                await production.ApplyConfigurationAsync();
            }

            SettingsMessage(restartsPreviewSources && App.Production?.Engine.IsBroadcasting == true
                ? $"{success} Applied without reconnecting your stream."
                : success, InfoBarSeverity.Success);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IOException
            or TimeoutException or System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            SettingsMessage($"Saved. It could not be applied to the running preview yet: {exception.Message}", InfoBarSeverity.Warning);
        }

        return true;
    }

    private ToggleSwitch SettingToggle(Panel card, string header, bool value, string on, string off, Func<bool, Task<bool>> changed)
    {
        var toggle = new ToggleSwitch { Header = header, IsOn = value, OnContent = on, OffContent = off };
        var reverting = false;
        toggle.Toggled += async (_, _) =>
        {
            if (reverting)
            {
                return;
            }

            if (!await changed(toggle.IsOn))
            {
                // Not saved: show the value that is still in effect.
                reverting = true;
                toggle.IsOn = !toggle.IsOn;
                reverting = false;
            }
        };
        card.Children.Add(toggle);
        return toggle;
    }

    private ComboBox PresetPicker(Panel card, string header, IReadOnlyList<QualityPreset> presets, string current, Func<string, Task<bool>> changed)
    {
        var combo = AddComboBox(card, header);
        foreach (var preset in presets)
        {
            combo.Items.Add(new ComboBoxItem { Content = $"{preset.Label} · {preset.Description}", Tag = preset.Id });
        }

        if (current == QualityPresets.Custom)
        {
            combo.Items.Add(new ComboBoxItem { Content = "Custom · your own values (change them in Advanced Settings)", Tag = QualityPresets.Custom });
        }

        ComboBoxItem? Item(string id) => combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == id);
        combo.SelectedItem = Item(current);
        combo.SelectionChanged += async (_, _) =>
        {
            if (combo.SelectedItem is ComboBoxItem { Tag: string id } && id != QualityPresets.Custom && id != current)
            {
                if (await changed(id))
                {
                    current = id;
                }
                else
                {
                    combo.SelectedItem = Item(current);
                }
            }
        };
        return combo;
    }

    // ------------------------------------------------------------------ General

    private void RenderGeneralSettings()
    {
        var configuration = App.Configuration!;
        var startup = AddCard("Start preview when Studio opens");
        SettingToggle(startup, "Open my camera, microphone and screen when VortexDQ starts", configuration.Capture.AutoStartPreview, "On", "Off",
            value => SaveSettingAsync(() => configuration.Capture.AutoStartPreview = value, () => configuration.Capture.AutoStartPreview = !value, "Saved."));

        var confirm = AddCard("Ask before ending a stream");
        SettingToggle(confirm, "Show a confirmation before the stream ends", configuration.Interface.ConfirmBeforeEndingStream, "On", "Off",
            value => SaveSettingAsync(() => configuration.Interface.ConfirmBeforeEndingStream = value, () => configuration.Interface.ConfirmBeforeEndingStream = !value, "Saved."));

        var notifications = AddCard("Status notifications");
        SettingToggle(notifications, "Show status messages in the Studio (warnings and errors always show)", configuration.Interface.Notifications, "On", "Off",
            value => SaveSettingAsync(() => configuration.Interface.Notifications = value, () => configuration.Interface.Notifications = !value, "Saved."));

        var help = AddCard("Show the quick start again");
        help.Children.Add(Body("VortexDQ Studio is shown in English with its dark studio theme."));
        var tutorial = ActionButton("Show the quick start", null);
        tutorial.Click += async (_, _) => await ShowQuickTutorialAsync(markCompleted: false);
        help.Children.Add(tutorial);
    }

    // ------------------------------------------------------------------ Video

    private void RenderVideoSettings()
    {
        var configuration = App.Configuration!;
        var capture = configuration.Capture;
        var screen = AddCard("Screen or window to capture");
        var display = AddComboBox(screen, "What viewers see behind your cameras");
        display.Items.Add(new ComboBoxItem { Content = "Entire desktop", Tag = "desktop|" });
        try
        {
            foreach (var monitor in CaptureDisplayService.GetDisplays())
            {
                display.Items.Add(new ComboBoxItem { Content = monitor.DisplayName, Tag = $"desktop|{monitor.DeviceName}" });
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
        {
            screen.Children.Add(Body($"Displays could not be listed: {exception.Message}"));
        }

        display.Items.Add(new ComboBoxItem { Content = "A game or app window…", Tag = "window|" });
        var isWindow = !string.Equals(capture.Target, "desktop", StringComparison.OrdinalIgnoreCase);
        var currentTag = isWindow ? "window|" : $"desktop|{capture.DisplayDevice}";
        display.SelectedItem = display.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == currentTag) ?? display.Items[0];
        var windowTitle = AddTextField(screen, "Window title (as shown in its title bar)", isWindow ? capture.Target : "");
        windowTitle.Visibility = isWindow ? Visibility.Visible : Visibility.Collapsed;
        var applyScreen = ActionButton("Use this source", null, true);
        display.SelectionChanged += (_, _) =>
            windowTitle.Visibility = display.SelectedItem is ComboBoxItem { Tag: "window|" } ? Visibility.Visible : Visibility.Collapsed;
        applyScreen.Click += async (_, _) =>
        {
            if (display.SelectedItem is not ComboBoxItem { Tag: string tag })
            {
                return;
            }

            var previousTarget = capture.Target;
            var previousDevice = capture.DisplayDevice;
            var window = tag == "window|";
            if (window && string.IsNullOrWhiteSpace(windowTitle.Text))
            {
                SettingsMessage("Type the window's title first, for example the game's name.", InfoBarSeverity.Warning);
                return;
            }

            await SaveSettingAsync(() =>
            {
                capture.Target = window ? windowTitle.Text.Trim() : "desktop";
                capture.DisplayDevice = window ? "" : tag["desktop|".Length..];
                foreach (var scene in configuration.Scenes)
                {
                    scene.CaptureTarget = capture.Target;
                }
            }, () =>
            {
                capture.Target = previousTarget;
                capture.DisplayDevice = previousDevice;
            }, "Capture source changed.", restartsPreviewSources: true);
        };
        screen.Children.Add(applyScreen);

        var camera = AddCard("Camera");
        var cameras = AddComboBox(camera, "Camera");
        if (!string.IsNullOrWhiteSpace(capture.WebcamDevice))
        {
            cameras.Items.Add(capture.WebcamDevice);
            cameras.SelectedIndex = 0;
        }

        var find = ActionButton("Find cameras and microphones", null);
        find.Click += async (_, _) => await LoadDevicesIntoAsync(cameras, null);
        camera.Children.Add(find);
        cameras.SelectionChanged += async (_, _) =>
        {
            if (cameras.SelectedItem is string device && !string.Equals(device, capture.WebcamDevice, StringComparison.Ordinal))
            {
                var previous = capture.WebcamDevice;
                FfmpegService.InvalidateDirectShowVideoModeCache(device);
                await SaveSettingAsync(() => capture.WebcamDevice = device, () => capture.WebcamDevice = previous, $"Camera set to {device}.", true);
            }
        };

        var show = AddCard("Show camera");
        SettingToggle(show, "Show my camera on the program", capture.WebcamEnabled, "On", "Off (camera closed)", value =>
        {
            var scene = ActiveScene(configuration);
            var sceneBefore = scene.WebcamEnabled;
            return SaveSettingAsync(() =>
            {
                capture.WebcamEnabled = value;
                scene.WebcamEnabled = value;
            }, () =>
            {
                capture.WebcamEnabled = !value;
                scene.WebcamEnabled = sceneBefore;
            }, value ? "Camera on." : "Camera off.", true);
        });
        show.Children.Add(Body("Your camera appears in the Studio preview exactly as it appears on the stream."));

        var preview = AddCard("Preview quality");
        preview.Children.Add(Body("Only the Studio preview. Stream and recording quality are set separately."));
        PresetPicker(preview, "Preview quality", QualityPresets.Preview, QualityPresets.DetectPreview(capture), id =>
        {
            var before = (capture.PreviewWidth, capture.PreviewHeight, capture.PreviewFps, capture.PreviewPreset);
            return SaveSettingAsync(() => QualityPresets.ApplyPreview(capture, id),
                () => (capture.PreviewWidth, capture.PreviewHeight, capture.PreviewFps, capture.PreviewPreset) = before,
                "Preview quality changed.");
        });

        var refresh = AddCard("Match preview to monitor refresh rate");
        SettingToggle(refresh, "Never draw more preview frames than my monitor can show", capture.LimitPreviewToDisplay, "On", "Off",
            value => SaveSettingAsync(() => capture.LimitPreviewToDisplay = value, () => capture.LimitPreviewToDisplay = !value, "Saved."));
    }

    private async Task LoadDevicesIntoAsync(ComboBox? cameras, ComboBox? microphones)
    {
        try
        {
            FfmpegService.InvalidateDirectShowVideoModeCache();
            var devices = await FfmpegService.ListDirectShowDevicesAsync();
            var capture = App.Configuration!.Capture;
            // The lists already hold the saved device as a plain item, so they are refilled item by
            // item: WinUI does not allow switching a ComboBox with items to ItemsSource.
            var missing = new List<string>();
            if (cameras is not null && !FillDeviceList(cameras, devices.Video, capture.WebcamDevice))
            {
                missing.Add($"camera \"{capture.WebcamDevice}\"");
            }

            if (microphones is not null && !FillDeviceList(microphones, devices.Audio, capture.MicrophoneDevice))
            {
                missing.Add($"microphone \"{capture.MicrophoneDevice}\"");
            }

            var found = $"Found {devices.Video.Count} camera(s) and {devices.Audio.Count} microphone(s).";
            SettingsMessage(missing.Count == 0
                ? found
                : $"{found} Your saved {string.Join(" and ", missing)} is not connected right now.",
                missing.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException
            or OperationCanceledException or FileNotFoundException or System.ComponentModel.Win32Exception)
        {
            SettingsMessage(exception.Message, InfoBarSeverity.Error);
        }
    }

    /// <summary>
    /// Lists the devices found. A saved device that is not connected right now stays listed and
    /// selected, so looking for devices never changes the setting. Returns false in that case.
    /// </summary>
    private static bool FillDeviceList(ComboBox list, IReadOnlyList<string> devices, string saved)
    {
        list.Items.Clear();
        foreach (var device in devices)
        {
            list.Items.Add(device);
        }

        var connected = string.IsNullOrWhiteSpace(saved) || devices.Contains(saved, StringComparer.Ordinal);
        if (!connected)
        {
            list.Items.Add(saved);
        }

        if (!string.IsNullOrWhiteSpace(saved))
        {
            list.SelectedItem = saved;
        }

        return connected;
    }

    // ------------------------------------------------------------------ Audio

    private void RenderAudioSettings()
    {
        var configuration = App.Configuration!;
        var capture = configuration.Capture;
        var microphone = AddCard("Microphone");
        var microphones = AddComboBox(microphone, "Microphone");
        if (!string.IsNullOrWhiteSpace(capture.MicrophoneDevice))
        {
            microphones.Items.Add(capture.MicrophoneDevice);
            microphones.SelectedIndex = 0;
        }

        var find = ActionButton("Find microphones", null);
        find.Click += async (_, _) => await LoadDevicesIntoAsync(null, microphones);
        microphone.Children.Add(find);
        microphones.SelectionChanged += async (_, _) =>
        {
            if (microphones.SelectedItem is string device && !string.Equals(device, capture.MicrophoneDevice, StringComparison.Ordinal))
            {
                var previous = capture.MicrophoneDevice;
                await SaveSettingAsync(() => capture.MicrophoneDevice = device, () => capture.MicrophoneDevice = previous, $"Microphone set to {device}.", true);
            }
        };

        var mixer = configuration.AudioMixer;
        var volume = AddCard("Volume and mute");
        volume.Children.Add(Body("Changes are heard on the stream and recording immediately."));
        void Bind((Slider Gain, ToggleSwitch Mute, TextBlock Value) controls, Action<int, bool> apply)
        {
            void Changed()
            {
                apply((int)Math.Round(controls.Gain.Value), controls.Mute.IsOn);
                App.Production?.ApplyMixer(configuration);
                ScheduleMixerSave();
            }

            controls.Gain.ValueChanged += (_, _) => Changed();
            controls.Mute.Toggled += (_, _) => Changed();
        }

        Bind(AddMixerChannel(volume, "Everything (master)", mixer.MasterGainDb, mixer.MasterMuted, -20, 12),
            (gain, muted) => { mixer.MasterGainDb = gain; mixer.MasterMuted = muted; });
        Bind(AddMixerChannel(volume, "Microphone", mixer.Microphone.GainDb, mixer.Microphone.Muted, -60, 12),
            (gain, muted) => { mixer.Microphone.GainDb = gain; mixer.Microphone.Muted = muted; });
        foreach (var creator in configuration.Creators.Where(creator => !string.IsNullOrWhiteSpace(creator.SrtUrl)))
        {
            var channel = mixer.GetCreatorChannel(creator.Name);
            var name = creator.Name;
            Bind(AddMixerChannel(volume, name, channel.GainDb, channel.Muted, -60, 12),
                (gain, muted) => mixer.Creators[name] = new AudioChannelConfiguration { GainDb = gain, Muted = muted });
        }

        var noise = AddCard("Noise suppression");
        SettingToggle(noise, "Reduce background noise such as fans and hiss", capture.NoiseSuppression, "On", "Off",
            value => SaveSettingAsync(() => capture.NoiseSuppression = value, () => capture.NoiseSuppression = !value, "Saved.", true));
    }

    private void ScheduleMixerSave()
    {
        _mixerSaveTimer ??= DispatcherQueue.CreateTimer();
        _mixerSaveTimer.Interval = TimeSpan.FromMilliseconds(600);
        _mixerSaveTimer.IsRepeating = false;
        _mixerSaveTimer.Tick -= MixerSaveTick;
        _mixerSaveTimer.Tick += MixerSaveTick;
        _mixerSaveTimer.Stop();
        _mixerSaveTimer.Start();
    }

    private void MixerSaveTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => TrySaveConfiguration();

    // ------------------------------------------------------------------ Streaming

    private void RenderStreamingSettings()
    {
        var configuration = App.Configuration!;
        var quality = AddCard("Stream quality");
        var broadcast = configuration.Broadcast;
        PresetPicker(quality, "Stream quality", QualityPresets.Streaming, QualityPresets.DetectStreaming(broadcast), id =>
        {
            var before = (broadcast.Width, broadcast.Height, broadcast.Fps, broadcast.VideoBitrateKbps, broadcast.QualityPreset);
            return SaveSettingAsync(() => QualityPresets.ApplyStreaming(broadcast, id),
                () => (broadcast.Width, broadcast.Height, broadcast.Fps, broadcast.VideoBitrateKbps, broadcast.QualityPreset) = before,
                App.Production?.Engine.IsBroadcasting == true
                    ? "Stream quality saved. It applies the next time you go live."
                    : "Stream quality saved.");
        });
        SettingToggle(quality, "Match quality to my upload", broadcast.MatchQualityToUpload, "On: checks your upload when you go live and steps down if needed", "Off: always streams at the quality above",
            value => SaveSettingAsync(() => broadcast.MatchQualityToUpload = value, () => broadcast.MatchQualityToUpload = !value,
                value ? "The upload is checked each time you go live." : "The stream always uses the quality above."));
        SettingToggle(quality, "Keep my stream smooth", broadcast.KeepStreamSmooth, "On: lowers the quality while live if your PC or upload falls behind", "Off: never changes the quality while live",
            value => SaveSettingAsync(() => broadcast.KeepStreamSmooth = value, () => broadcast.KeepStreamSmooth = !value,
                value ? "The stream steps down automatically if it starts to lag." : "The stream keeps its quality while live."));
        quality.Children.Add(Body("When you go live, the Studio measures your upload (a few seconds) and, if the quality above would not fit once for every platform, uses the best preset that does for that stream, so viewers never buffer. It never raises the quality and never changes your saved choice."));

        RenderBroadcastSettings();

        var status = AddCard("Connection status");
        var outputs = App.Production?.Engine.Metrics.Outputs.Where(output => output.Kind == VortexDQStudio.Production.Outputs.OutputKind.Broadcast).ToArray() ?? [];
        status.Children.Add(Body(outputs.Length == 0
            ? "Not live."
            : string.Join(Environment.NewLine, outputs.Select(output => $"{output.Name}: {output.State} · {output.Detail}"))));
    }

    // ------------------------------------------------------------------ Recording

    private void RenderRecordingSettings()
    {
        var configuration = App.Configuration!;
        var recording = configuration.Recording;
        var folder = AddCard("Recording folder");
        var path = AddTextField(folder, "Save recordings to", string.IsNullOrWhiteSpace(recording.OutputDirectory)
            ? ProductionController.DefaultRecordingDirectory()
            : recording.OutputDirectory);
        path.IsReadOnly = true;
        var choose = ActionButton("Choose folder", null);
        choose.Click += async (_, _) =>
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var selected = await picker.PickSingleFolderAsync();
            if (selected is null)
            {
                return;
            }

            var previous = recording.OutputDirectory;
            await SaveSettingAsync(() => recording.OutputDirectory = selected.Path, () => recording.OutputDirectory = previous, "Recording folder saved.");
            path.Text = selected.Path;
        };
        var open = ActionButton("Open folder", null);
        open.Click += (_, _) =>
        {
            var target = string.IsNullOrWhiteSpace(recording.OutputDirectory) ? ProductionController.DefaultRecordingDirectory() : recording.OutputDirectory;
            Directory.CreateDirectory(target);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
        };
        folder.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { choose, open } });

        var format = AddCard("Recording format");
        var formats = AddComboBox(format, "File type");
        formats.Items.Add(new ComboBoxItem { Content = "MP4 · plays everywhere, safe if the PC crashes (recommended)", Tag = "mp4" });
        formats.Items.Add(new ComboBoxItem { Content = "MKV · most crash-resistant", Tag = "mkv" });
        formats.SelectedItem = formats.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == recording.Format);
        formats.SelectionChanged += async (_, _) =>
        {
            if (formats.SelectedItem is ComboBoxItem { Tag: string value } && value != recording.Format)
            {
                var previous = recording.Format;
                await SaveSettingAsync(() => recording.Format = value, () => recording.Format = previous, "Recording format saved.");
            }
        };

        var quality = AddCard("Recording quality");
        PresetPicker(quality, "Recording quality", QualityPresets.Recording, QualityPresets.DetectRecording(recording), id =>
        {
            var before = (recording.Width, recording.Height, recording.Fps, recording.Quality, recording.QualityPreset);
            return SaveSettingAsync(() => QualityPresets.ApplyRecording(recording, id),
                () => (recording.Width, recording.Height, recording.Fps, recording.Quality, recording.QualityPreset) = before,
                "Recording quality saved.");
        });

        var auto = AddCard("Record automatically when going live");
        SettingToggle(auto, "Start a recording every time I go live", recording.AutoRecordWithStream, "On", "Off",
            value => SaveSettingAsync(() => recording.AutoRecordWithStream = value, () => recording.AutoRecordWithStream = !value, "Saved."));

        var share = AddCard("Use the stream's encoding while live");
        SettingToggle(share, "While streaming, save the stream itself instead of encoding twice (lighter on the GPU)", recording.ShareStreamEncode, "On", "Off",
            value => SaveSettingAsync(() => recording.ShareStreamEncode = value, () => recording.ShareStreamEncode = !value, "Saved."));
    }

    // ------------------------------------------------------------------ Guests

    private void RenderGuestSettings()
    {
        var configuration = App.Configuration!;
        var limit = AddCard("Maximum guests");
        var recommended = Math.Clamp(Environment.ProcessorCount / 2, 2, 16);
        limit.Children.Add(Body($"Up to 16 guest feeds can be in a production. Each guest is decoded separately; on this PC ({Environment.ProcessorCount} CPU threads) about {recommended} guests at 960×540 keep the preview smooth."));

        var access = AddCard("Invites and approvals");
        access.Children.Add(Body("Create a one-time invite and approve each guest before they can join your room."));
        access.Children.Add(ActionButton("Open Invites & Guests", "Remote Sessions", accent: true));

        var feeds = AddCard("Guest feeds");
        feeds.Children.Add(Body("Each guest sends their camera (and optionally their screen) to your media server. Paste the read address without its token; tokens are kept in Windows Credential Manager."));
        foreach (var creator in configuration.Creators)
        {
            RenderGuestFeedCard(creator);
        }

        if (configuration.Creators.Count < 16)
        {
            var add = ActionButton("Add a guest", null);
            add.Click += (_, _) =>
            {
                var index = configuration.Creators.Count + 1;
                var name = $"Guest {index}";
                while (configuration.Creators.Any(creator => string.Equals(creator.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    name = $"Guest {++index}";
                }

                configuration.Creators.Add(new CreatorConfiguration { Name = name });
                if (TrySaveConfiguration())
                {
                    OpenSettings("Guests");
                }
                else
                {
                    configuration.Creators.RemoveAt(configuration.Creators.Count - 1);
                }
            };
            feeds.Children.Add(add);
        }
    }

    private void RenderGuestFeedCard(CreatorConfiguration creator)
    {
        var configuration = App.Configuration!;
        var card = AddCard(creator.Name);
        var name = AddTextField(card, "Name shown on screen", creator.Name);
        name.MaxLength = 80;
        var url = AddTextField(card, "Camera feed address (SRT, without token)", creator.SrtUrl);
        url.PlaceholderText = "srt://media.example.net:8890?mode=caller&streamid=read:show-alice:any";
        var secret = new PasswordBox { Header = "Read token (leave empty to keep the saved one)" };
        card.Children.Add(secret);
        var screen = AddTextField(card, "Screen sharing feed address (optional)", creator.ScreenSrtUrl);
        screen.PlaceholderText = "srt://media.example.net:8890?mode=caller&streamid=read:show-alice-screen:any";
        var priority = new Slider { Header = "Priority for the AutoDirector", Minimum = 0, Maximum = 100, StepFrequency = 5, Value = creator.Priority };
        card.Children.Add(priority);
        var save = ActionButton("Save guest", null, true);
        var remove = ActionButton("Remove guest", null);
        remove.IsEnabled = configuration.Creators.Count > 3;
        ToolTipService.SetToolTip(remove, remove.IsEnabled ? "Remove this guest slot" : "At least three guest slots are kept; clear the address instead.");
        save.Click += async (_, _) =>
        {
            var previous = (creator.Name, creator.SrtUrl, creator.ScreenSrtUrl, creator.Priority);
            var oldName = creator.Name;
            try
            {
                creator.Name = name.Text.Trim();
                creator.SrtUrl = url.Text.Trim();
                creator.ScreenSrtUrl = screen.Text.Trim();
                creator.Priority = (int)Math.Round(priority.Value);
                creator.Validate();
                var embedded = SrtFeedUrlBuilder.ExtractLegacyPassphrase(creator);
                var credential = secret.Password;
                if (embedded is not null)
                {
                    if (credential.Length > 0)
                    {
                        throw new InvalidDataException("Remove the passphrase from the address or clear the token field.");
                    }

                    credential = embedded;
                }

                if (!string.Equals(oldName, creator.Name, StringComparison.OrdinalIgnoreCase))
                {
                    RenameGuestReferences(configuration, oldName, creator.Name);
                }

                configuration.Validate();
                if (credential.Length > 0)
                {
                    var service = creator.SrtUrl.Contains("streamid=read", StringComparison.OrdinalIgnoreCase)
                        ? "VortexDQ Studio Media Read Tokens"
                        : "VortexDQ Studio SRT Feeds";
                    App.Credentials.Set(service, creator.Name, credential);
                    secret.Password = "";
                }

                await SaveSettingAsync(() => { }, () => { }, $"{creator.Name} saved. Their feed connects on its own when they start sending.");
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                if (!string.Equals(oldName, creator.Name, StringComparison.OrdinalIgnoreCase))
                {
                    RenameGuestReferences(configuration, creator.Name, oldName);
                }

                (creator.Name, creator.SrtUrl, creator.ScreenSrtUrl, creator.Priority) = previous;
                SettingsMessage(exception.Message, InfoBarSeverity.Error);
            }
        };
        remove.Click += async (_, _) =>
        {
            var index = configuration.Creators.IndexOf(creator);
            configuration.Creators.Remove(creator);
            configuration.AudioMixer.Creators.Remove(creator.Name);
            configuration.Capture.BreakParticipants.RemoveAll(entry => string.Equals(entry, creator.Name, StringComparison.OrdinalIgnoreCase));
            foreach (var scene in configuration.Scenes)
            {
                scene.Layers.RemoveAll(layer => layer.Type == "guest" && (string.Equals(layer.SourceName, creator.Name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(layer.SourceName, $"{creator.Name} (screen)", StringComparison.OrdinalIgnoreCase)));
            }

            await SaveSettingAsync(() => { }, () => configuration.Creators.Insert(index, creator), $"{creator.Name} removed.");
            OpenSettings("Guests");
        };
        card.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { save, remove } });
    }

    private static void RenameGuestReferences(StudioConfiguration configuration, string from, string to)
    {
        foreach (var layer in configuration.Scenes.SelectMany(scene => scene.Layers).Where(layer => layer.Type == "guest"))
        {
            if (string.Equals(layer.SourceName, from, StringComparison.OrdinalIgnoreCase))
            {
                layer.SourceName = to;
            }
            else if (string.Equals(layer.SourceName, $"{from} (screen)", StringComparison.OrdinalIgnoreCase))
            {
                layer.SourceName = $"{to} (screen)";
            }
        }

        if (configuration.AudioMixer.Creators.Remove(from, out var channel))
        {
            configuration.AudioMixer.Creators[to] = channel;
        }

        var breaks = configuration.Capture.BreakParticipants;
        var index = breaks.FindIndex(entry => string.Equals(entry, from, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            breaks[index] = to;
        }
    }

    // ------------------------------------------------------------------ AutoDirector

    private void RenderDirectorSettings()
    {
        var configuration = App.Configuration!;
        var director = configuration.Director;
        var automatic = AddCard("Automatic directing");
        automatic.Children.Add(Body("The AutoDirector watches who speaks, joins, leaves or shares a screen and puts the right shot on air. It never pauses your stream to decide."));
        SettingToggle(automatic, "Automatic directing", director.Enabled, "On", "Off",
            value => SaveSettingAsync(() => director.Enabled = value, () => director.Enabled = !value, value ? "Automatic directing is on." : "Automatic directing is off."));

        var behavior = AddCard("Switching behavior");
        Choice(behavior, "How often the picture changes", director.Behavior,
            [("calm", "Calm · fewer, longer shots"), ("balanced", "Balanced"), ("active", "Active · follows every speaker")],
            value => director.Behavior = value);

        var priority = AddCard("Guest priority mode");
        Choice(priority, "Who gets screen time", director.GuestPriority,
            [("automatic", "Automatic · uses each guest's priority and activity"), ("host", "Host priority · prefer the host"), ("equal", "Equal priority · only activity counts")],
            value => director.GuestPriority = value);

        var transitions = AddCard("Scene transitions");
        transitions.Children.Add(Body("Scene changes are cuts on the next keyframe; your stream never reconnects. Animated transitions are not available yet."));

        var manual = AddCard("Manual override");
        SettingToggle(manual, "When I pick a scene, hold it until I resume automatic directing", director.ManualOverride, "On", "Off",
            value => SaveSettingAsync(() => director.ManualOverride = value, () => director.ManualOverride = !value, "Saved."));

        void Choice(Panel card, string header, string current, (string Value, string Label)[] options, Action<string> set)
        {
            var combo = AddComboBox(card, header);
            foreach (var (value, label) in options)
            {
                combo.Items.Add(new ComboBoxItem { Content = label, Tag = value });
            }

            ComboBoxItem? Item(string value) => combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == value);
            combo.SelectedItem = Item(current) ?? combo.Items[0];
            combo.SelectionChanged += async (_, _) =>
            {
                if (combo.SelectedItem is ComboBoxItem { Tag: string value } && value != current)
                {
                    var previous = current;
                    if (await SaveSettingAsync(() => set(value), () => set(previous), "Saved."))
                    {
                        current = value;
                    }
                    else
                    {
                        combo.SelectedItem = Item(previous);
                    }
                }
            };
        }
    }

    // ------------------------------------------------------------------ Advanced

    private void RenderAdvancedSettings()
    {
        var configuration = App.Configuration!;
        var capture = configuration.Capture;
        var broadcast = configuration.Broadcast;
        var recording = configuration.Recording;

        var hide = ActionButton("Hide Advanced Settings", null);
        hide.Click += (_, _) =>
        {
            configuration.Interface.ShowAdvancedSettings = false;
            TrySaveConfiguration();
            OpenSettings("General");
        };
        PageContent.Children.Add(hide);

        RenderUpdatesCard();

        var encoder = AddCard("Video encoder");
        var encoders = AddComboBox(encoder, "H.264 encoder for streaming and recording");
        foreach (var (value, label) in new[] { ("h264_nvenc", "NVIDIA NVENC (hardware)"), ("h264_qsv", "Intel Quick Sync (hardware)"), ("h264_amf", "AMD AMF (hardware)"), ("libx264", "x264 (software, uses the CPU)") })
        {
            encoders.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        }

        encoders.SelectedItem = encoders.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == capture.VideoEncoder);
        var encoderStatus = Body("");
        encoder.Children.Add(encoderStatus);
        var test = ActionButton("Test which encoders work on this PC", null);
        test.Click += async (_, _) =>
        {
            test.IsEnabled = false;
            encoderStatus.Text = "Testing…";
            var results = await Task.WhenAll(new[] { "h264_nvenc", "h264_qsv", "h264_amf", "libx264" }.Select(async name =>
            {
                try
                {
                    await FfmpegService.ValidateVideoEncoderAsync(name);
                    return $"{name}: works";
                }
                catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or FileNotFoundException or InvalidDataException or System.ComponentModel.Win32Exception)
                {
                    return $"{name}: not available";
                }
            }));
            encoderStatus.Text = string.Join(" · ", results);
            test.IsEnabled = true;
        };
        encoder.Children.Add(test);
        encoders.SelectionChanged += async (_, _) =>
        {
            if (encoders.SelectedItem is ComboBoxItem { Tag: string value } && value != capture.VideoEncoder)
            {
                var previous = capture.VideoEncoder;
                await SaveSettingAsync(() => capture.VideoEncoder = value, () => capture.VideoEncoder = previous,
                    "Encoder saved. It applies to the next stream or recording.");
            }
        };

        var custom = AddCard("Custom resolution and bitrate");
        custom.Children.Add(Body("Exact values (even width and height). Saving here switches the matching preset to Custom."));
        var previewWidth = AddNumberField(custom, "Preview width", capture.PreviewWidth, 640, 3840);
        var previewHeight = AddNumberField(custom, "Preview height", capture.PreviewHeight, 360, 2160);
        var previewFps = AddNumberField(custom, "Preview frames per second", capture.PreviewFps, 15, 240);
        var streamWidth = AddNumberField(custom, "Stream width", broadcast.Width, 640, 3840);
        var streamHeight = AddNumberField(custom, "Stream height", broadcast.Height, 360, 2160);
        var streamFps = AddNumberField(custom, "Stream frames per second", broadcast.Fps, 15, 240);
        var streamBitrate = AddNumberField(custom, "Stream bitrate (kb/s)", broadcast.VideoBitrateKbps, 2500, 50000);
        var recordWidth = AddNumberField(custom, "Recording width", recording.Width, 640, 3840);
        var recordHeight = AddNumberField(custom, "Recording height", recording.Height, 360, 2160);
        var recordFps = AddNumberField(custom, "Recording frames per second", recording.Fps, 15, 240);
        var recordQuality = AddNumberField(custom, "Recording constant quality (14 best – 30 smallest)", recording.Quality, 14, 30);
        var saveCustom = ActionButton("Save custom values", null, true);
        saveCustom.Click += async (_, _) =>
        {
            var snapshot = (capture.PreviewWidth, capture.PreviewHeight, capture.PreviewFps, broadcast.Width, broadcast.Height, broadcast.Fps, broadcast.VideoBitrateKbps,
                recording.Width, recording.Height, recording.Fps, recording.Quality);
            await SaveSettingAsync(() =>
            {
                capture.PreviewWidth = (int)previewWidth.Value / 2 * 2;
                capture.PreviewHeight = (int)previewHeight.Value / 2 * 2;
                capture.PreviewFps = (int)previewFps.Value;
                capture.PreviewPreset = QualityPresets.DetectPreview(capture);
                broadcast.Width = (int)streamWidth.Value / 2 * 2;
                broadcast.Height = (int)streamHeight.Value / 2 * 2;
                broadcast.Fps = (int)streamFps.Value;
                broadcast.VideoBitrateKbps = (int)streamBitrate.Value;
                broadcast.QualityPreset = QualityPresets.DetectStreaming(broadcast);
                recording.Width = (int)recordWidth.Value / 2 * 2;
                recording.Height = (int)recordHeight.Value / 2 * 2;
                recording.Fps = (int)recordFps.Value;
                recording.Quality = (int)recordQuality.Value;
                recording.QualityPreset = QualityPresets.DetectRecording(recording);
            }, () =>
            {
                (capture.PreviewWidth, capture.PreviewHeight, capture.PreviewFps, broadcast.Width, broadcast.Height, broadcast.Fps, broadcast.VideoBitrateKbps,
                    recording.Width, recording.Height, recording.Fps, recording.Quality) = snapshot;
            }, "Custom values saved. A running stream keeps its settings until you go live again.");
        };
        custom.Children.Add(saveCustom);

        var ready = AddCard("Keep the stream encoder ready");
        SettingToggle(ready, "Encode the stream while previewing so Go live needs no hand-over (uses the GPU encoder all the time)", broadcast.KeepEncoderReady, "On", "Off",
            value => SaveSettingAsync(() => broadcast.KeepEncoderReady = value, () => broadcast.KeepEncoderReady = !value, "Saved."));

        var srt = AddCard("SRT and media server");
        var latency = AddNumberField(srt, "SRT publish latency (ms)", broadcast.SrtLatencyMilliseconds, 20, 8000);
        srt.Children.Add(Body("The SRT host, port, stream name and token are under Settings › Streaming when the VortexDQ media server is selected."));
        var saveSrt = ActionButton("Save", null);
        saveSrt.Click += async (_, _) =>
        {
            var previous = broadcast.SrtLatencyMilliseconds;
            await SaveSettingAsync(() => broadcast.SrtLatencyMilliseconds = (int)latency.Value, () => broadcast.SrtLatencyMilliseconds = previous, "SRT latency saved.");
        };
        srt.Children.Add(saveSrt);

        var micBuffer = AddCard("Microphone buffer");
        var buffer = AddNumberField(micBuffer, "DirectShow capture buffer (ms; lower is less delay, too low may crackle)", capture.MicrophoneBufferMilliseconds, 10, 1000);
        var saveBuffer = ActionButton("Save", null);
        saveBuffer.Click += async (_, _) =>
        {
            var previous = capture.MicrophoneBufferMilliseconds;
            await SaveSettingAsync(() => capture.MicrophoneBufferMilliseconds = (int)buffer.Value, () => capture.MicrophoneBufferMilliseconds = previous, "Microphone buffer saved.", true);
        };
        micBuffer.Children.Add(saveBuffer);

        var relay = AddCard("Relay connection");
        var remote = configuration.RemoteSessions;
        relay.Children.Add(Body(remote.RelayMode == RemoteSessionConfiguration.CustomRelayMode
            ? $"Relay: another relay, {remote.RelayEndpoint}"
            : $"Relay: VortexDQ account relay, {remote.RelayEndpoint}"));
        relay.Children.Add(Body($"This studio's client ID: {(string.IsNullOrWhiteSpace(configuration.RemoteSessions.ClientId) ? "(created when you open Invites & Guests)" : configuration.RemoteSessions.ClientId)}"));
        relay.Children.Add(ActionButton("Open Invites & Guests", "Remote Sessions"));

        RenderDirectorTuning(configuration);
        RenderDiagnostics();

        var logging = AddCard("Debug logging");
        SettingToggle(logging, $"Write production events and AutoDirector decisions to {App.LogDirectory}", configuration.Interface.DebugLogging, "On", "Off",
            value => SaveSettingAsync(() => configuration.Interface.DebugLogging = value, () => configuration.Interface.DebugLogging = !value, "Saved."));

        var developer = AddCard("Developer OAuth client IDs");
        developer.Children.Add(Body("With Advanced Settings shown, Settings › Streaming lets developers override VortexDQ's built-in Google and Twitch client IDs (public IDs only; never a client secret)."));

        var cache = AddCard("Cache and resources");
        var assets = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VortexDQ", "StudioAssets");
        var cacheStatus = Body(DescribeAssets(configuration, assets));
        cache.Children.Add(cacheStatus);
        var clearFormats = ActionButton("Forget detected camera formats", null);
        clearFormats.Click += (_, _) =>
        {
            FfmpegService.InvalidateDirectShowVideoModeCache();
            SettingsMessage("Camera formats will be detected again the next time the camera opens.", InfoBarSeverity.Success);
        };
        var cleanAssets = ActionButton("Remove unused imported images", null);
        cleanAssets.Click += (_, _) =>
        {
            var removed = RemoveUnusedAssets(configuration, assets);
            cacheStatus.Text = DescribeAssets(configuration, assets);
            SettingsMessage(removed == 0 ? "No unused images were found." : $"Removed {removed} image(s) no scene uses.", InfoBarSeverity.Success);
        };
        cache.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { clearFormats, cleanAssets } });
    }

    private void RenderDirectorTuning(StudioConfiguration configuration)
    {
        var director = configuration.Director;
        var tuning = AddCard("AutoDirector tuning");
        tuning.Children.Add(Body("Scores decide the shot: the current shot keeps a stickiness bonus and a switch needs the switch margin. 0 means \"use the switching behavior preset\"."));
        var speech = AddNumberField(tuning, "Speech weight", director.SpeechWeight, 0, 500);
        var screen = AddNumberField(tuning, "Screen share weight", director.ScreenShareWeight, 0, 500);
        var conversation = AddNumberField(tuning, "Conversation weight", director.ConversationWeight, 0, 500);
        var grid = AddNumberField(tuning, "Everyone (grid) weight", director.GridWeight, 0, 500);
        var host = AddNumberField(tuning, "Host weight", director.HostWeight, 0, 500);
        var sticky = AddNumberField(tuning, "Stickiness", director.Stickiness, 0, 500);
        var margin = AddNumberField(tuning, "Switch margin", director.SwitchMargin, 0, 500);
        var minimumShot = AddNumberField(tuning, "Minimum shot length (s)", director.MinimumShotSeconds, 0, 600);
        var confirm = AddNumberField(tuning, "Speech confirmation (ms)", director.SpeechConfirmationMilliseconds, 0, 10000);
        var perMinute = AddNumberField(tuning, "Maximum switches per minute", director.MaxSwitchesPerMinute, 0, 120);
        var hold = AddNumberField(tuning, "Manual override hold (s, 0 = until resumed)", director.ManualHoldSeconds, 0, 86400);
        var inactive = AddNumberField(tuning, "Guest counts as inactive after (min)", director.InactiveMinutes, 1, 600);
        var maxGrid = AddNumberField(tuning, "Most people in the grid", director.MaxGridParticipants, 2, 16);
        var fallback = AddComboBox(tuning, "Fallback scene when nobody is on air");
        fallback.Items.Add(new ComboBoxItem { Content = "None (the host's own scene)", Tag = "" });
        foreach (var scene in configuration.Scenes)
        {
            fallback.Items.Add(new ComboBoxItem { Content = scene.Name, Tag = scene.Name });
        }

        fallback.SelectedItem = fallback.Items.OfType<ComboBoxItem>().FirstOrDefault(item => string.Equals((string)item.Tag, director.FallbackScene, StringComparison.OrdinalIgnoreCase)) ?? fallback.Items[0];
        var save = ActionButton("Save tuning", null, true);
        save.Click += async (_, _) =>
        {
            var before = System.Text.Json.JsonSerializer.Serialize(director);
            await SaveSettingAsync(() =>
            {
                director.SpeechWeight = speech.Value;
                director.ScreenShareWeight = screen.Value;
                director.ConversationWeight = conversation.Value;
                director.GridWeight = grid.Value;
                director.HostWeight = host.Value;
                director.Stickiness = sticky.Value;
                director.SwitchMargin = margin.Value;
                director.MinimumShotSeconds = minimumShot.Value;
                director.SpeechConfirmationMilliseconds = (int)confirm.Value;
                director.MaxSwitchesPerMinute = (int)perMinute.Value;
                director.ManualHoldSeconds = (int)hold.Value;
                director.InactiveMinutes = (int)inactive.Value;
                director.MaxGridParticipants = (int)maxGrid.Value;
                director.FallbackScene = fallback.SelectedItem is ComboBoxItem { Tag: string value } ? value : "";
            }, () =>
            {
                var restored = System.Text.Json.JsonSerializer.Deserialize<DirectorConfiguration>(before)!;
                configuration.Director = restored;
            }, "AutoDirector tuning saved and applied.");
        };
        tuning.Children.Add(save);

        var log = AddCard("Decision log");
        var decisions = App.Production?.Director.DecisionLog.Reverse().Take(30).ToArray() ?? [];
        if (decisions.Length == 0)
        {
            log.Children.Add(Body("No decisions yet. Start the preview with the AutoDirector on."));
        }

        foreach (var decision in decisions)
        {
            var line = Body($"{decision.At.ToLocalTime():T} · {decision.Trigger} → {decision.Chosen}{(decision.Switched ? " (switched)" : "")} · {decision.Reason}"
                + (decision.Candidates.Count > 0 ? $" · {string.Join(", ", decision.Candidates.OrderByDescending(candidate => candidate.Score).Take(3).Select(candidate => $"{candidate.Shot} {candidate.Score:0}"))}" : ""));
            line.FontSize = 12;
            log.Children.Add(line);
        }
    }

    private void RenderDiagnostics()
    {
        var diagnostics = AddCard("Performance diagnostics");
        if (App.Production is not { } production)
        {
            diagnostics.Children.Add(Body("FFmpeg was not found, so there is nothing to measure."));
            return;
        }

        var metrics = production.Engine.Metrics;
        diagnostics.Children.Add(Body(production.Engine.IsRunning
            ? DescribeMetrics(metrics, _lastUsage)
            : "Start the preview to see live measurements."));
        if (metrics.ComposerMetrics is { } composer)
        {
            diagnostics.Children.Add(Body(
                $"Composer {composer.Label}: preview {composer.PreviewFrames} frames ({composer.PreviewFramesDropped} skipped while the UI was busy), "
                + $"routed source frames {composer.RoutedFramesWritten} ({composer.RoutedFramesLate} late), FFmpeg duplicated {composer.DuplicatedFrames} / dropped {composer.DroppedFrames}, "
                + $"memory {composer.MemoryBytes / 1024d / 1024d:0} MB. Composition hand-overs: {metrics.ComposerSwaps}"
                + (metrics.LastSwapMilliseconds is { } swap ? $", last {swap:0} ms" : "")
                + (metrics.LastSeamMilliseconds is { } seam ? $", seam {seam:0} ms." : ".")));
        }

        foreach (var source in metrics.Sources)
        {
            diagnostics.Children.Add(Body($"{source.DisplayName}: {source.State}, {source.FramesPerSecond:0} fps"
                + (source.LastFrameAgeMilliseconds is { } age ? $", last data {age:0} ms ago" : "")
                + (source.Reconnects > 0 ? $", {source.Reconnects} reconnects" : "")
                + (source.AudioUnderruns > 0 ? $", {source.AudioUnderruns} audio gaps" : "")));
        }

        diagnostics.Children.Add(Body("Measured live: delay from FFmpeg's capture timestamp to the preview and to the encoded stream, FPS, drops, bitrate, CPU, GPU and memory. Windows adds about one screen refresh before a frame reaches the capture; the optical benchmark in docs/PERFORMANCE-REPORT.md measures glass-to-preview end to end. "
            + "Not measurable: one-way network latency to RTMP platforms and glass-to-glass latency of remote guests (their clocks are not synchronised with yours)."));

        var events = AddCard("Recent production events");
        foreach (var entry in production.Engine.RecentEvents.Reverse().Take(25))
        {
            var line = Body($"{entry.At:T} · {entry.Severity} · {entry.Message}");
            line.FontSize = 12;
            events.Children.Add(line);
        }
    }

    private static string DescribeAssets(StudioConfiguration configuration, string folder)
    {
        if (!Directory.Exists(folder))
        {
            return "No imported images yet.";
        }

        var files = Directory.GetFiles(folder);
        var used = UsedAssets(configuration);
        var unused = files.Where(file => !used.Contains(Path.GetFullPath(file))).ToArray();
        var size = files.Sum(file => new FileInfo(file).Length);
        return $"{files.Length} imported image(s), {size / 1024d / 1024d:0.0} MB; {unused.Length} not used by any scene.";
    }

    private static int RemoveUnusedAssets(StudioConfiguration configuration, string folder)
    {
        if (!Directory.Exists(folder))
        {
            return 0;
        }

        var used = UsedAssets(configuration);
        var removed = 0;
        foreach (var file in Directory.GetFiles(folder).Where(file => !used.Contains(Path.GetFullPath(file))))
        {
            try
            {
                File.Delete(file);
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return removed;
    }

    private static HashSet<string> UsedAssets(StudioConfiguration configuration) =>
        configuration.Scenes.SelectMany(scene => scene.Layers)
            .Where(layer => layer.Type == "image" && !string.IsNullOrWhiteSpace(layer.ImagePath))
            .Select(layer => Path.GetFullPath(layer.ImagePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ app updates

    private void RenderUpdatesCard()
    {
        var card = AddCard("App updates");
        card.Children.Add(Body($"You have version {App.CurrentVersion}. VortexDQ Studio checks https://vortexdq.com for updates and installs them for you."));
        var status = Body(App.PendingUpdate is { } pending
            ? $"Version {pending.Version} is available."
            : "");
        status.Visibility = string.IsNullOrEmpty(status.Text) ? Visibility.Collapsed : Visibility.Visible;

        var check = ActionButton("Check for updates", null);
        var install = ActionButton("Download and install", null, true);
        install.Visibility = App.PendingUpdate is null ? Visibility.Collapsed : Visibility.Visible;

        void ShowAvailable(VortexDQStudio.Updates.StudioUpdate update)
        {
            status.Text = string.IsNullOrWhiteSpace(update.Notes)
                ? $"Version {update.Version} is available."
                : $"Version {update.Version} is available — {update.Notes}";
            status.Visibility = Visibility.Visible;
            install.Visibility = Visibility.Visible;
        }

        check.Click += async (_, _) =>
        {
            check.IsEnabled = false;
            status.Visibility = Visibility.Visible;
            status.Text = "Checking…";
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var update = await App.CheckForUpdatesAsync(quiet: false, timeout.Token);
                if (update is null)
                {
                    status.Text = "You have the latest version.";
                    install.Visibility = Visibility.Collapsed;
                }
                else
                {
                    ShowAvailable(update);
                }
            }
            catch (Exception exception) when (
                exception is System.Net.Http.HttpRequestException or InvalidDataException
                    or System.Text.Json.JsonException or TaskCanceledException)
            {
                status.Text = $"Could not check for updates: {exception.Message}";
            }
            finally
            {
                check.IsEnabled = true;
            }
        };

        install.Click += async (_, _) =>
        {
            if (App.PendingUpdate is not { } update)
            {
                return;
            }

            install.IsEnabled = false;
            check.IsEnabled = false;
            status.Visibility = Visibility.Visible;
            var progress = new Progress<double>(fraction => status.Text = $"Downloading update… {(int)(fraction * 100)}%");
            try
            {
                status.Text = "Downloading update… 0%";
                await App.DownloadAndInstallAsync(update, progress);
                status.Text = "Starting the installer…";
            }
            catch (Exception exception) when (
                exception is System.Net.Http.HttpRequestException or InvalidDataException
                    or IOException or TaskCanceledException or UnauthorizedAccessException)
            {
                status.Text = $"The update could not be installed: {exception.Message}";
                install.IsEnabled = true;
                check.IsEnabled = true;
            }
        };

        card.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { check, install },
        });
        card.Children.Add(status);
    }
}
