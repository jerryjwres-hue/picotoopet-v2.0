using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.ViewModels;
using PicotooPet.Desktop.Views;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Actual existing WPF panel and model. This targeted managed proof does not load a DLL,
// start the production application, decode any media, or output sound.
internal static class LocalEditorialPlaybackUiSmokeTests
{
    private static readonly byte[] ExpectedPixel = [11, 22, 33, 255];

    private static object? Get(object model, string property) => (model.GetType().GetProperty(property,
        BindingFlags.Public | BindingFlags.Instance) ?? throw new InvalidOperationException("Missing playback property " + property))
        .GetValue(model);

    private static void CheckInitial(LocalEditorialReviewViewModel model, bool offline)
    {
        SmokeAssert.Equal(offline, (bool)Get(model, "IsOfflinePlaybackEnabled")!, "Only explicit offline review enables player");
        SmokeAssert.True(!(bool)Get(model, "CanPlay")! && !(bool)Get(model, "CanPause")! &&
            !(bool)Get(model, "CanStop")! && !(bool)Get(model, "CanToggleSound")!, "No selection, no native playback action");
        SmokeAssert.True((bool)Get(model, "IsMuted")! && Get(model, "PlaybackImage") is null, "Muted, no stale image");
        var panel = new LocalEditorialReviewPanel();
        var body = panel.FindName("OfflinePlaybackControls") as FrameworkElement
            ?? throw new InvalidOperationException("Missing actual playback surface");
        SmokeAssert.True(body.Visibility == Visibility.Collapsed && !body.IsEnabled,
            "Before any DataContext or visual attachment: player physically hidden and disabled");
        var window = new Window
        {
            Content = panel, ShowActivated = false, ShowInTaskbar = false, Width = 640, Height = 480
        };
        try
        {
            window.Show();
            PumpUntil(() => panel.IsLoaded);
            ((Expander)panel.Content).IsExpanded = true;
            Finish(Dispatcher.CurrentDispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle).Task);
            SmokeAssert.True(body.Visibility == Visibility.Collapsed && !body.IsEnabled,
                "Actual attached panel without DataContext is fail-closed");
            panel.DataContext = model;
            Finish(Dispatcher.CurrentDispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle).Task);
            SmokeAssert.True(ReferenceEquals(body.DataContext, model), "Actual attached player inherits selected model");
            SmokeAssert.Equal(offline ? Visibility.Visible : Visibility.Collapsed, body.Visibility, "Only offline player visible");
            SmokeAssert.Equal(offline, body.IsEnabled, "Only offline player container enabled");
            foreach (string name in new[] { "LocalPlayButton", "LocalPauseButton", "LocalStopButton", "LocalSoundButton" })
            {
                var button = panel.FindName(name) as Button ?? throw new InvalidOperationException("Missing actual player control");
                var binding = BindingOperations.GetBindingExpression(button, UIElement.IsEnabledProperty);
                SmokeAssert.True(ReferenceEquals(button.DataContext, model) && binding is { Status: BindingStatus.Active },
                    "Real inherited action binding on attached WPF panel");
                SmokeAssert.True(!button.IsEnabled, "Player button disabled before explicit selected cut");
            }
            SmokeAssert.True(panel.FindName("LocalPlaybackImage") is Image, "Actual in-panel image surface");
            panel.DataContext = new object();
            SmokeAssert.True(body.Visibility == Visibility.Collapsed && !body.IsEnabled,
                "Unrelated context immediately hides and disables player");
            panel.DataContext = null;
            SmokeAssert.True(body.Visibility == Visibility.Collapsed && !body.IsEnabled,
                "Context removal immediately hides and disables player");
            Finish(model.PlayAsync());
            SmokeAssert.True(model.PlaybackImage is null && !model.CanPlay, "Programmatic Play without valid cut is inert");
        }
        finally
        {
            panel.DataContext = null;
            window.Close();
        }
    }

    internal static void Run()
    {
        // An async console Main is not proof of the apartment on the executing
        // thread. WPF construction and the dispatcher pump must run on a real STA.
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try { RunOnSta(); }
            catch (Exception error) { failure = error; }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        }) { IsBackground = true, Name = "Local editorial playback UI smoke STA" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(120)))
            throw new TimeoutException("Offline playback UI STA test did not complete; no forced process exit");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void RunOnSta()
    {
        SmokeAssert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState(), "Actual WPF test STA");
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
        CheckMetadataAndAbi();
        LocalEditorialPlaybackAdmissionSmokeTests.Run(ExerciseVerifiedProject);
    }

    private static void PumpUntil(Func<bool> done)
    {
        if (done()) return;
        var frame = new DispatcherFrame();
        var watch = Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (done() || watch.Elapsed > TimeSpan.FromSeconds(20)) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        SmokeAssert.True(done(), "Playback UI task timed out");
    }

    private static void Finish(Task task)
    {
        PumpUntil(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static void CheckMetadataAndAbi()
    {
        SmokeAssert.Equal(40, Marshal.SizeOf<LocalEditorialNativeFacts>(), "Native Facts x64 size");
        SmokeAssert.Equal(80, Marshal.SizeOf<LocalEditorialNativeTickResult>(), "Native TickResult x64 size");
        SmokeAssert.Equal(8, Marshal.OffsetOf<LocalEditorialNativeFacts>(nameof(LocalEditorialNativeFacts.Bytes)).ToInt32(), "Exact Facts bytes offset");
        SmokeAssert.Equal(32, Marshal.OffsetOf<LocalEditorialNativeTickResult>(nameof(LocalEditorialNativeTickResult.FramePts100ns)).ToInt32(), "Exact Tick frame PTS offset");
        SmokeAssert.Equal(72, Marshal.OffsetOf<LocalEditorialNativeTickResult>(nameof(LocalEditorialNativeTickResult.DeviceClockFrequency)).ToInt32(), "Exact Tick final field offset");
        const string hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        AssemblyMetadataAttribute Sha(string value) => new("LocalEditorialNativeSha256", value);
        AssemblyMetadataAttribute Bytes(string value) => new("LocalEditorialNativeByteCount", value);
        var identity = LocalEditorialPlaybackNative.ReadIdentity([Sha(hash), Bytes("2048")]);
        SmokeAssert.Equal(hash, identity.Sha256, "Exact known native digest");
        SmokeAssert.Equal(2048L, identity.ByteCount, "Exact known native size");
        void Reject(params AssemblyMetadataAttribute[] fields)
        {
            try { _ = LocalEditorialPlaybackNative.ReadIdentity(fields); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Untrusted native metadata accepted");
        }
        Reject();
        Reject(Sha(hash));
        Reject(Sha(hash.ToUpperInvariant()), Bytes("2048"));
        Reject(Sha(hash), Sha(hash), Bytes("2048"));
        Reject(Sha(hash), new AssemblyMetadataAttribute("localeditorialnativesha256", hash), Bytes("2048"));
        Reject(new AssemblyMetadataAttribute("localeditorialnativesha256", hash), Bytes("2048"));
        Reject(Sha(hash), Bytes("2048"), Bytes("2048"));
        Reject(Sha(hash), Bytes("0"));
        Reject(Sha(hash), Bytes("+2048"));
        Reject(Sha(hash), Bytes("0002048"));
        Reject(Sha(hash), Bytes("8388609"));
        Reject(Sha(hash), Bytes("999999999999999999999"));
        Reject(Sha(new string('0', 64)), Bytes("2048"));
    }

    private sealed class RecordingEngine : ILocalEditorialPlaybackEngine
    {
        private int _calls, _stops, _paused, _unmuted, _mta;
        internal int Calls => Volatile.Read(ref _calls);
        internal int Stops => Volatile.Read(ref _stops);
        internal bool SawPaused => Volatile.Read(ref _paused) != 0;
        internal bool SawUnmuted => Volatile.Read(ref _unmuted) != 0;
        internal bool SawMta => Volatile.Read(ref _mta) != 0;
        internal bool BadFrame { get; set; }
        internal bool FailAfterFrame { get; set; }
        internal bool CompleteAfterFrame { get; set; }
        internal string? MeasuredSha { get; private set; }

        public void Run(LocalEditorialPlaybackSnapshot snapshot, LocalEditorialPlaybackControl control,
            Action<LocalEditorialPlaybackFrame> present, Action<LocalEditorialPlaybackProgress> report, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA) Volatile.Write(ref _mta, 1);
            SmokeAssert.True(control.Muted && !control.Paused, "Native worker starts muted/unpaused");
            using (var stream = snapshot.OpenReadStream())
                MeasuredSha = Convert.ToHexStringLower(SHA256.HashData(stream));
            int stride = snapshot.Facts.Width * 4;
            var pixels = new byte[stride * snapshot.Facts.Height];
            // Test-only flat pixels, never decoded, played, saved or output as audio.
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = 11; pixels[i + 1] = 22; pixels[i + 2] = 33; pixels[i + 3] = 255;
            }
            var frame = new LocalEditorialPlaybackFrame(snapshot.Facts.Width, snapshot.Facts.Height,
                BadFrame ? stride - 4 : stride, 0, pixels);
            try
            {
                present(frame);
                var progress = new LocalEditorialPlaybackProgress(1_250_000, 1_250_000, snapshot.Facts.Duration.Ticks,
                    0, 6000, 6000, 48000, false, true, false);
                report(progress);
                if (FailAfterFrame)
                    throw new LocalEditorialPlaybackDiagnosticException(LocalEditorialPlaybackDiagnosticsSmokeTests.ExampleFailure());
                if (CompleteAfterFrame)
                {
                    long end = snapshot.Facts.Duration.Ticks;
                    report(progress with { ClockPts100ns = end, LastValidClock100ns = end,
                        PcmSubmittedFrames = (ulong)(end * snapshot.Facts.AudioSampleRate / TimeSpan.TicksPerSecond), Ended = true });
                    return;
                }
                while (!ct.WaitHandle.WaitOne(10))
                {
                    bool paused = control.Paused, muted = control.Muted;
                    if (paused) Volatile.Write(ref _paused, 1);
                    if (!muted) Volatile.Write(ref _unmuted, 1);
                    if (progress.Paused != paused || progress.Muted != muted)
                    {
                        progress = progress with { Paused = paused, Muted = muted };
                        report(progress);
                    }
                }
                // A completion after stop must not resurrect an old image or false acknowledged clock.
                present(frame);
                report(progress with { ClockPts100ns = 2_500_000, LastValidClock100ns = 2_500_000 });
            }
            finally { Interlocked.Increment(ref _stops); }
        }
    }

    private static void ExerciseVerifiedProject(string project, string receipt, LocalEditorialEvidence evidence,
        LocalEditorialPlaybackSnapshot snapshot, byte[] expected)
    {
        LocalEditorialSnapshotComStreamAbiSmokeTests.Run(snapshot, expected);
        var production = new LocalEditorialReviewViewModel();
        Finish(production.LoadCutAsync(project, receipt));
        SmokeAssert.True(production.Current is not null && !production.IsOfflinePlaybackEnabled && !production.CanPlay,
            "Even a real verified selected cut cannot enable playback on ordinary production model");
        Finish(production.PlayAsync());
        SmokeAssert.True(production.PlaybackImage is null && !production.CanPause && !production.CanStop,
            "Production programmatic Play remains inert with a valid selected cut");
        production.Clear();

        var engine = new RecordingEngine();
        var model = new LocalEditorialReviewViewModel(engine);
        string selected = evidence.Selection?.SelectedPath ?? throw new InvalidOperationException("Synthetic selection absent");
        Finish(model.LoadCompatibilityAsync(selected, Path.Combine(project, "diagnostic.json")));
        SmokeAssert.True(model.Current is not null && model.Current.CompatibilityStatus is not null && !model.CanPlay,
            "Actual diagnostic-only selection cannot enable offline playback");
        Finish(model.PlayAsync());
        SmokeAssert.True(engine.Calls == 0 && model.PlaybackImage is null, "Diagnostic-only programmatic Play never invokes native engine");
        Finish(model.LoadCutAsync(project, receipt));
        SmokeAssert.True(model.Current is not null && model.CanPlay && engine.Calls == 0, "No autoplay after actual verified receipt");
        var first = model.PlayAsync();
        PumpUntil(() => model.PlaybackImage is WriteableBitmap && model.PlaybackStatus.Contains("0.125s", StringComparison.Ordinal));
        var bitmap = (WriteableBitmap)model.PlaybackImage!;
        SmokeAssert.True(engine.Calls == 1 && engine.SawMta && engine.MeasuredSha == evidence.MediaSha256,
            "One dedicated MTA receives exact fresh re-pinned snapshot");
        SmokeAssert.Equal(snapshot.Facts.Width, bitmap.PixelWidth, "Actual WPF bitmap width");
        SmokeAssert.Equal(snapshot.Facts.Height, bitmap.PixelHeight, "Actual WPF bitmap height");
        byte[] pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        SmokeAssert.True(pixel.AsSpan().SequenceEqual(ExpectedPixel), "Actual WPF BGRA write");
        SmokeAssert.True(model.IsMuted && model.CanPause && model.CanStop && model.CanToggleSound && !model.CanPlay, "Actual active state");
        model.PauseOrResume();
        PumpUntil(() => engine.SawPaused && model.PlaybackStatus.Contains("Paused (acknowledged)", StringComparison.Ordinal));
        SmokeAssert.True(model.IsPaused, "Pause requests same worker session");
        model.ToggleSound();
        PumpUntil(() => engine.SawUnmuted && model.PlaybackStatus.Contains("sound on", StringComparison.Ordinal));
        SmokeAssert.True(!model.IsMuted, "Explicit Sound enables only this session");
        model.PauseOrResume();
        PumpUntil(() => model.PlaybackStatus.Contains("Playing (acknowledged)", StringComparison.Ordinal));
        SmokeAssert.True(!model.IsPaused && engine.Calls == 1, "Resume keeps the same session");
        Finish(model.StopPlaybackAsync());
        Finish(first);
        SmokeAssert.True(engine.Stops == 1 && model.PlaybackImage is null && model.IsMuted && model.CanPlay,
            "Stop drains and clears even late callback");

        var second = model.PlayAsync();
        PumpUntil(() => model.PlaybackImage is not null);
        model.Clear();
        SmokeAssert.True(model.Current is null && model.PlaybackImage is null, "Reselect/unload clears old frame immediately");
        Finish(second);
        SmokeAssert.True(engine.Stops == 2 && model.PlaybackImage is null && !model.CanPlay &&
            !model.PlaybackStatus.Contains("2.500s", StringComparison.Ordinal), "Late old generation image or status cannot reappear");

        Finish(model.LoadCutAsync(project, receipt));
        engine.BadFrame = true;
        Finish(model.PlayAsync());
        SmokeAssert.True(model.PlaybackImage is null && engine.Stops == 3 && model.CanPlay, "Malformed frame fails closed");
        engine.BadFrame = false;

        engine.FailAfterFrame = true;
        Finish(model.PlayAsync());
        SmokeAssert.True(model.PlaybackImage is null && engine.Stops == 4 && model.CanPlay &&
            model.PlaybackStatus.Contains("0x80040702", StringComparison.Ordinal) &&
            model.PlaybackStatus.Contains("stage 26", StringComparison.Ordinal) &&
            model.PlaybackStatus.Contains("Close returned 0x80004005", StringComparison.Ordinal),
            "Actual UI displays primary failure and separate Close failure, not generic error");
        engine.FailAfterFrame = false;
        engine.CompleteAfterFrame = true;
        Finish(model.PlayAsync());
        SmokeAssert.True(engine.Stops == 5 && model.PlaybackImage is null && model.CanPlay &&
            model.PlaybackStatus.Contains("Ended (acknowledged)", StringComparison.Ordinal) &&
            model.PlaybackStatus.Contains("1.000s", StringComparison.Ordinal) &&
            model.PlaybackStatus.Contains("PCM submitted 48000", StringComparison.Ordinal),
            "Actual acknowledged synthetic end and numeric summary remain visible after session closes");
        engine.CompleteAfterFrame = false;

        // Real receipt evidence is stale even when substitute file bytes match. Playback must
        // freshly re-pin the selected root/leaf; the worker may not be entered for a replacement.
        var selection = model.Current?.Selection ?? throw new InvalidOperationException("Missing verified project selection");
        string path = selection.SelectedPath;
        string backup = Path.Combine(project, "playback-synthetic-original.mp4");
        File.Move(path, backup);
        try
        {
            File.Copy(backup, path);
            Finish(model.PlayAsync());
            SmokeAssert.True(engine.Calls == 5 && model.PlaybackImage is null, "Stale same-byte leaf cannot reach native engine");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            File.Move(backup, path);
            model.Clear();
        }
    }
}
