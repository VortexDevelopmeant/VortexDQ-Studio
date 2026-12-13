using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI;
using System.Runtime.InteropServices;
using Windows.Graphics;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace VortexDQStudio;

/// <summary>
/// The application window. This hosts a Frame that displays pages. Add your
/// UI and logic to MainPage.xaml / MainPage.xaml.cs instead of here so you
/// can use Page features such as navigation events and the Loaded lifecycle.
/// </summary>
public sealed partial class MainWindow : Window
{
    private string? _pendingSettingsSection;

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        AppWindow.SetIcon("Assets/AppIcon.ico");
        ResizeForDpi(1240, 820);
        StartupScreen.Loaded += MainWindow_Loaded;
        Closed += async (_, _) =>
        {
            App.Login.Dispose();
            await App.GuestCamera.DisposeAsync();
            await App.TwitchStreaming.DisposeAsync();
            await App.YouTubeLiveBroadcast.DisposeAsync();
            await App.YouTubeChat.DisposeAsync();
            await App.RelayInvitations.DisposeAsync();
            if (App.Production is { } production)
            {
                // Finalises a running recording and ends every destination cleanly.
                await production.DisposeAsync();
            }
        };
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await App.InitializeWorkspaceAsync(StartupScreen.SetStatus);
        StartupScreen.SetStatus("Almost ready", "Opening your broadcast workspace.");

        AppNavigation.SelectedItem = AppNavigation.MenuItems
            .OfType<NavigationViewItem>()
            .First(item => string.Equals(item.Tag?.ToString(), "Studio", StringComparison.Ordinal));
        if (RootFrame.Content is null)
        {
            RootFrame.Navigate(typeof(MainPage), "Studio");
        }

        ApplicationShell.Visibility = Visibility.Visible;
        await Task.Yield();
        StartupScreen.SetReady(App.StartupError, App.StreamingEnginePath is not null);
        await StartupScreen.TransitionOutAsync();
        App.StartupCompleted = true;
        if (RootFrame.Content is MainPage page)
        {
            await page.StartStudioPreviewOnLaunchAsync();
            await page.ShowQuickTutorialIfNeededAsync();
        }
    }

    public void NavigateTo(string section)
    {
        var item = AppNavigation.MenuItems
            .OfType<NavigationViewItem>()
            .Concat(AppNavigation.FooterMenuItems.OfType<NavigationViewItem>())
            .FirstOrDefault(candidate => string.Equals(candidate.Tag?.ToString(), section, StringComparison.Ordinal));
        if (item is not null)
        {
            AppNavigation.SelectedItem = item;
        }
    }

    public void NavigateToSettingsSection(string section)
    {
        if (!VortexDQStudio.Studio.SettingsCatalog.Categories.Contains(section) && section != "Advanced")
        {
            throw new ArgumentException("Choose a settings category.", nameof(section));
        }

        var settingsItem = AppNavigation.MenuItems
            .OfType<NavigationViewItem>()
            .Concat(AppNavigation.FooterMenuItems.OfType<NavigationViewItem>())
            .FirstOrDefault(candidate => string.Equals(candidate.Tag?.ToString(), "Settings", StringComparison.Ordinal));
        if (settingsItem is null)
        {
            throw new InvalidOperationException("The Settings section is not available in app navigation.");
        }

        if (ReferenceEquals(AppNavigation.SelectedItem, settingsItem))
        {
            RootFrame.Navigate(typeof(MainPage), $"Settings:{section}");
            return;
        }

        _pendingSettingsSection = section;
        AppNavigation.SelectedItem = settingsItem;
    }

    private void AppNavigation_SelectionChanged(
        NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer?.Tag is string section)
        {
            if (section == "Settings" && _pendingSettingsSection is not null)
            {
                section = $"Settings:{_pendingSettingsSection}";
                _pendingSettingsSection = null;
            }
            else if (section != "Settings")
            {
                _pendingSettingsSection = null;
            }

            RootFrame.Navigate(typeof(MainPage), section);
        }
    }

    private void ResizeForDpi(int widthDip, int heightDip)
    {
        var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = GetDpiForWindow(windowHandle) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(widthDip * scale), (int)(heightDip * scale)));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint windowHandle);
}
