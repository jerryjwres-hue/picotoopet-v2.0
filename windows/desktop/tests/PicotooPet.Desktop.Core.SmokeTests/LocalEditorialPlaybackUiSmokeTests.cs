using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using PicotooPet.Desktop.ViewModels;
using PicotooPet.Desktop.Views;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Actual existing WPF panel and model. This targeted managed proof does not load a DLL,
// start the production application, decode any media, or output sound.
internal static class LocalEditorialPlaybackUiSmokeTests
{
    private static object? Get(object model, string property) => (model.GetType().GetProperty(property,
        BindingFlags.Public | BindingFlags.Instance) ?? throw new InvalidOperationException("Missing playback property " + property))
        .GetValue(model);

    private static void CheckInitial(LocalEditorialReviewViewModel model, bool offline)
    {
        SmokeAssert.Equal(offline, (bool)Get(model, "IsOfflinePlaybackEnabled")!, "Only explicit offline review enables player");
        SmokeAssert.True(!(bool)Get(model, "CanPlay")! && !(bool)Get(model, "CanPause")! &&
            !(bool)Get(model, "CanStop")! && !(bool)Get(model, "CanToggleSound")!, "No selection, no native playback action");
        SmokeAssert.True((bool)Get(model, "IsMuted")! && Get(model, "PlaybackImage") is null, "Muted, no stale image");
        var panel = new LocalEditorialReviewPanel { DataContext = model };
        var body = panel.FindName("OfflinePlaybackControls") as FrameworkElement
            ?? throw new InvalidOperationException("Missing actual playback surface");
        BindingOperations.GetBindingExpression(body, UIElement.VisibilityProperty)?.UpdateTarget();
        SmokeAssert.Equal(offline ? Visibility.Visible : Visibility.Collapsed, body.Visibility, "Production panel unchanged");
        foreach (string name in new[] { "LocalPlayButton", "LocalPauseButton", "LocalStopButton", "LocalSoundButton" })
        {
            var button = panel.FindName(name) as Button ?? throw new InvalidOperationException("Missing actual player control");
            BindingOperations.GetBindingExpression(button, UIElement.IsEnabledProperty)?.UpdateTarget();
            SmokeAssert.True(!button.IsEnabled, "Player button disabled before explicit selected cut");
        }
        SmokeAssert.True(panel.FindName("LocalPlaybackImage") is Image, "Actual in-panel image surface");
        panel.DataContext = null;
    }

    internal static void Run()
    {
        var type = typeof(LocalEditorialReviewViewModel);
        var factory = type.GetMethod("CreateOfflinePlayback", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("LOCAL_EDITORIAL_PLAYBACK_UI_RED: offline player absent");
        var offline = (LocalEditorialReviewViewModel)(factory.Invoke(null, null)
            ?? throw new InvalidOperationException("Offline player missing"));
        CheckInitial(new LocalEditorialReviewViewModel(), false);
        CheckInitial(offline, true);
        // An explicit Play with no actual candidate remains inert, and Stop is idempotent.
        var play = type.GetMethod("PlayAsync", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Play entry missing");
        var stop = type.GetMethod("StopPlaybackAsync", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Stop entry missing");
        ((Task)(play.Invoke(offline, null) ?? throw new InvalidOperationException("Play task missing"))).GetAwaiter().GetResult();
        ((Task)(stop.Invoke(offline, null) ?? throw new InvalidOperationException("Stop task missing"))).GetAwaiter().GetResult();
        offline.Clear();
        CheckInitial(offline, true);
    }
}
