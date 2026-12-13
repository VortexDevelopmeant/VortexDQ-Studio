using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Threading.Tasks;
using Windows.UI;

namespace VortexDQStudio;

public sealed partial class StartupScreen : UserControl
{
    public StartupScreen()
    {
        InitializeComponent();
        Loaded += StartupScreen_Loaded;
        Unloaded += StartupScreen_Unloaded;
    }

    public void SetStatus(string status, string detail)
    {
        StatusPanel.Opacity = 0;
        StatusTransitionStoryboard.Stop();
        StatusText.Text = GetDisplayStatus(status);
        DetailText.Text = detail;
        UpdateProgress(status);
        StatusTransitionStoryboard.Begin();
    }

    public void SetReady(string? configurationError, bool streamingEngineAvailable)
    {
        AmbientStoryboard.Stop();
        if (configurationError is not null)
        {
            SetStatus("Startup needs attention", configurationError);
            StepText.Text = "ACTION REQUIRED";
            ProgressSegments.Visibility = Visibility.Collapsed;
            StatusLight.Background = new SolidColorBrush(Color.FromArgb(255, 255, 131, 143));
            return;
        }

        SetStatus(
            "Workspace ready",
            streamingEngineAvailable
                ? "Streaming engine is ready. Capture devices and relay services connect on demand."
                : App.StreamingEngineError is null
                    ? "FFmpeg was not found. Install it to use preview, recording, and broadcasting."
                    : $"Unable to inspect FFmpeg: {App.StreamingEngineError}");
        SetProgress(4);
        StepText.Text = "READY";
    }

    public async Task TransitionOutAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _exitCompletion = completion;
        void OnCompleted(object? sender, object e)
        {
            ExitStoryboard.Completed -= OnCompleted;
            completion.TrySetResult();
        }

        ExitStoryboard.Completed += OnCompleted;
        ExitStoryboard.Begin();
        await completion.Task;
        _exitCompletion = null;
        StopAnimations();
        Visibility = Visibility.Collapsed;
    }

    private void StartupScreen_Loaded(object sender, RoutedEventArgs e)
    {
        AmbientStoryboard.Begin();
        EntranceStoryboard.Begin();
    }

    private void StartupScreen_Unloaded(object sender, RoutedEventArgs e)
    {
        StopAnimations();
        _exitCompletion?.TrySetResult();
    }

    private TaskCompletionSource? _exitCompletion;

    private void StopAnimations()
    {
        EntranceStoryboard.Stop();
        AmbientStoryboard.Stop();
        StatusTransitionStoryboard.Stop();
        ExitStoryboard.Stop();
    }

    private static string GetDisplayStatus(string status) => status switch
    {
        "Initializing VortexDQ Studio" => "Initializing VortexDQ",
        "Loading user configuration" => "Loading application modules",
        "Streaming engine not found" => "Preparing workspace",
        _ => status,
    };

    private void UpdateProgress(string status)
    {
        if (status == "Startup needs attention")
        {
            return;
        }

        ProgressSegments.Visibility = Visibility.Visible;
        var stage = status switch
        {
            "Initializing VortexDQ Studio" => 1,
            "Loading user configuration" => 2,
            "Checking streaming engine" or "Streaming engine ready" or "Streaming engine not found" => 3,
            _ => 4,
        };
        SetProgress(stage);
        StepText.Text = $"STEP {stage:00} / 04";
    }

    private void SetProgress(int completedStages)
    {
        ProgressStageOne.Opacity = completedStages >= 1 ? 1 : 0.18;
        ProgressStageTwo.Opacity = completedStages >= 2 ? 1 : 0.18;
        ProgressStageThree.Opacity = completedStages >= 3 ? 1 : 0.18;
        ProgressStageFour.Opacity = completedStages >= 4 ? 1 : 0.18;
    }
}
