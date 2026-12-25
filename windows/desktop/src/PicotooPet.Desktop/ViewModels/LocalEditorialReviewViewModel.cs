using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.ViewModels;

/// <summary>UNVERIFIED DRAFT. Only transient presentation; no Core session, queue, persisted status, or publication action.</summary>
public sealed class LocalEditorialReviewViewModel : ObservableObject
{
    private CancellationTokenSource? _active;
    private int _generation;
    private LocalEditorialEvidence? _current;
    private LocalEditorialProjectWorklist? _currentWorklist;
    private string _status = "选择本地剪辑工程及回执，或选择影片与兼容诊断回执。不会提交任务。";
    private string _feedback = "";
    private bool _busy;
    // Ordinary FilmStudio instances retain the existing receipt-only UI. Only the native offline
    // entry opts into the local player; constructing it does not load a native DLL or open media.
    private readonly ILocalEditorialPlaybackEngine? _playbackEngine;
    private readonly Dispatcher? _playbackDispatcher;
    private PlaybackOperation? _playback;
    private int _playbackGeneration;
    private bool _isMuted = true;
    private bool _isPaused;
    private bool _frameShown;
    private WriteableBitmap? _playbackImage;
    private string _playbackStatus = "Select a verified local cut, then Play. Sound is muted by default.";

    public LocalEditorialReviewViewModel() { }

    internal LocalEditorialReviewViewModel(ILocalEditorialPlaybackEngine playbackEngine)
    {
        ArgumentNullException.ThrowIfNull(playbackEngine);
        _playbackEngine = playbackEngine;
        _playbackDispatcher = Dispatcher.CurrentDispatcher;
    }

    internal static LocalEditorialReviewViewModel CreateOfflinePlayback() =>
        new(new LocalEditorialPlaybackNative());

    private sealed class PlaybackOperation(int generation, LocalEditorialEvidence candidate) : IDisposable
    {
        internal int Generation { get; } = generation;
        internal LocalEditorialEvidence Candidate { get; } = candidate;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal LocalEditorialPlaybackControl Control { get; } = new();
        internal Task Task { get; set; } = System.Threading.Tasks.Task.CompletedTask;
        internal bool Stopping { get; set; }
        internal long LastPts { get; set; } = -1;
        internal LocalEditorialPlaybackProgress? LastProgress { get; set; }
        public void Dispose()
        {
            Cancellation.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    public string Authority { get; } = "NONE";
    public bool CanSelect => !_busy;
    public bool CanLoadProjectWorklist => IsOfflinePlaybackEnabled && CanSelect;
    public bool CanReadFeedback => !_busy && Current is not null && _playback is null;
    public bool IsOfflinePlaybackEnabled => _playbackEngine is not null;
    public bool CanPlay => IsOfflinePlaybackEnabled && !_busy && _playback is null
        && Current is { CompatibilityStatus: null, Selection.RootPath: not null, Shots.Count: > 0,
            MediaBytes: > 0 and <= LocalEditorialPlaybackAdmission.MaxBytes };
    public bool CanPause => IsOfflinePlaybackEnabled && _playback is { Stopping: false } && _frameShown;
    public bool CanStop => IsOfflinePlaybackEnabled && _playback is { Stopping: false };
    public bool CanToggleSound => CanPause;
    public bool IsMuted => _isMuted;
    public bool IsPaused => _isPaused;
    public string PauseLabel => _isPaused ? "Resume" : "Pause";
    public string SoundLabel => _isMuted ? "Sound: muted" : "Sound: on";
    public WriteableBitmap? PlaybackImage { get => _playbackImage; private set => SetProperty(ref _playbackImage, value); }
    public string PlaybackStatus { get => _playbackStatus; private set => SetProperty(ref _playbackStatus, value); }
    public LocalEditorialEvidence? Current
    {
        get => _current;
        private set
        {
            if (SetProperty(ref _current, value))
            {
                if (_playback is { Stopping: false } active && !ReferenceEquals(active.Candidate, value))
                    RequestPlaybackStop();
                RefreshPlaybackActions();
            }
        }
    }
    public LocalEditorialProjectWorklist? CurrentWorklist
    {
        get => _currentWorklist;
        private set => SetProperty(ref _currentWorklist, value);
    }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Feedback { get => _feedback; private set => SetProperty(ref _feedback, value); }
    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (SetProperty(ref _busy, value))
            {
                RaisePropertyChanged(nameof(CanSelect));
                RaisePropertyChanged(nameof(CanLoadProjectWorklist));
                RefreshPlaybackActions();
            }
        }
    }

    public void Clear()
    {
        RequestPlaybackStop();
        if (IsOfflinePlaybackEnabled && _playback is null)
            PlaybackStatus = "Select a verified local cut, then Play. Sound is muted by default.";
        _generation++;
        // The task disposing this token source still owns it; do not dispose while hashing.
        _active?.Cancel();
        _active = null;
        Current = null;
        CurrentWorklist = null;
        Feedback = "";
        IsBusy = false;
        Status = "已清除本地证据；没有修改原片。";
    }

    public Task LoadCutAsync(string root, string receipt) =>
        LoadAsync(ct => LocalEditorialReviewReader.ReadCutAsync(root, receipt, ct));

    internal Task LoadPinnedCutAsync(LocalEditorialProjectSelection project, string receipt) =>
        LoadAsync(ct => LocalEditorialReviewReader.ReadPinnedCutAsync(project, receipt, ct));

    public void ReportSelectionInvalid()
    {
        Clear();
        Status = "无法核实所选项目目录身份；未读取剪辑文件。";
    }

    public Task LoadCompatibilityAsync(string media, string receipt) =>
        LoadAsync(ct => LocalEditorialReviewReader.ReadCompatibilityAsync(media, receipt, ct));

    private async Task LoadAsync(Func<CancellationToken, Task<LocalEditorialEvidence>> read)
    {
        Clear();
        var marker = _generation;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        _active = cancellation;
        IsBusy = true;
        Status = "正在核对本地字节和回执；不解码、不生成。";
        try
        {
            // Keep file work off the UI thread. Never run arbitrary processes.
            var result = await Task.Run(() => read(cancellation.Token), cancellation.Token);
            if (marker == _generation && !cancellation.IsCancellationRequested)
            {
                Current = result;
                Status = "本地证据快照已核对。私审元数据，不是正式生产/发布通过。";
            }
            else if (marker == _generation) Status = "本地核对取消或超时，未保留旧证据。";
        }
        catch (OperationCanceledException)
        {
            if (marker == _generation) Status = "本地核对取消或超时，未保留旧证据。";
        }
        catch (Exception e) when (ExpectedFileError(e))
        {
            if (marker == _generation) Status = "回执、路径或源文件未通过核对，未保留旧证据。";
        }
        finally
        {
            if (marker == _generation) { _active = null; IsBusy = false; }
        }
    }

    public Task LoadProjectWorklistAsync(string root, string planFile, string? cutReceipt) =>
        LoadProjectWorklistCoreAsync(ct => LocalEditorialReviewReader.ReadProjectWorklistAsync(root, planFile, cutReceipt, ct));

    internal Task LoadPinnedProjectWorklistAsync(LocalEditorialProjectSelection project, string planFile, string? cutReceipt) =>
        LoadProjectWorklistCoreAsync(ct => LocalEditorialReviewReader.ReadPinnedProjectWorklistAsync(project, planFile, cutReceipt, ct));

    private async Task LoadProjectWorklistCoreAsync(Func<CancellationToken, Task<LocalEditorialProjectWorklist>> read)
    {
        // Ordinary production FilmStudio never acquires this offline authoring surface, even via direct method call.
        if (!IsOfflinePlaybackEnabled) return;
        Clear();
        var marker = _generation;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        _active = cancellation;
        IsBusy = true;
        Status = "正在核验项目计划及明确选定的对照回执（只读）…";
        try
        {
            var result = await Task.Run(() => read(cancellation.Token), cancellation.Token);
            if (marker == _generation && !cancellation.IsCancellationRequested)
            {
                CurrentWorklist = result;
                Status = "已核验本地项目计划 · 无生产或发布权限。";
            }
            else if (marker == _generation) Status = "核验取消或超时，未显示计划。";
        }
        catch (OperationCanceledException)
        {
            if (marker == _generation) Status = "核验取消或超时，未显示计划。";
        }
        catch (Exception e) when (ExpectedFileError(e))
        {
            if (marker == _generation) Status = "所选计划或对照回执未通过核验，未保留旧计划。";
        }
        finally
        {
            if (marker == _generation) { _active = null; IsBusy = false; }
        }
    }


    public async Task ReadFaceFeedbackAsync(string note)
    {
        if (Current is not { } candidate || IsBusy) return;
        Feedback = "";
        var marker = ++_generation;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _active = cancellation;
        IsBusy = true;
        try
        {
            var result = await Task.Run(() => LocalEditorialReviewReader.ReadFaceFeedbackAsync(
                note, candidate, cancellation.Token), cancellation.Token);
            if (marker == _generation && !cancellation.IsCancellationRequested && Current == candidate)
                Feedback = result;
            else if (marker == _generation)
            {
                Current = null; Feedback = ""; Status = "复审核对未完成，旧快照已清除。";
            }
        }
        catch (OperationCanceledException)
        {
            if (marker == _generation) { Current = null; Feedback = ""; Status = "复审注记核对取消或超时，旧快照已清除。"; }
        }
        catch (Exception e) when (ExpectedFileError(e))
        {
            if (marker == _generation) { Current = null; Feedback = ""; Status = "快照原文件或所选注记未通过重核，旧快照已清除。"; }
        }
        finally
        {
            if (marker == _generation) { _active = null; IsBusy = false; }
        }
    }

    private void RefreshPlaybackActions()
    {
        RaisePropertyChanged(nameof(CanReadFeedback));
        RaisePropertyChanged(nameof(CanPlay));
        RaisePropertyChanged(nameof(CanPause));
        RaisePropertyChanged(nameof(CanStop));
        RaisePropertyChanged(nameof(CanToggleSound));
        RaisePropertyChanged(nameof(IsMuted));
        RaisePropertyChanged(nameof(IsPaused));
        RaisePropertyChanged(nameof(PauseLabel));
        RaisePropertyChanged(nameof(SoundLabel));
    }

    public Task PlayAsync()
    {
        if (!CanPlay || Current is not { } candidate || _playbackDispatcher is not { } dispatcher)
            return Task.CompletedTask;
        dispatcher.VerifyAccess();
        var operation = new PlaybackOperation(++_playbackGeneration, candidate);
        _playback = operation;
        _isMuted = true; _isPaused = false; _frameShown = false;
        PlaybackImage = null;
        PlaybackStatus = "Rechecking the explicitly selected local cut...";
        RefreshPlaybackActions();
        operation.Task = PlayCoreAsync(operation, dispatcher);
        return operation.Task;
    }

    public void PauseOrResume()
    {
        if (!CanPause || _playback is not { } operation) return;
        _playbackDispatcher!.VerifyAccess();
        _isPaused = !_isPaused;
        operation.Control.Paused = _isPaused;
        PlaybackStatus = _isPaused ? "Pause requested; awaiting native acknowledgement." : "Resume requested; awaiting native acknowledgement.";
        RefreshPlaybackActions();
    }

    public void ToggleSound()
    {
        if (!CanToggleSound || _playback is not { } operation) return;
        _playbackDispatcher!.VerifyAccess();
        _isMuted = !_isMuted;
        operation.Control.Muted = _isMuted;
        PlaybackStatus = _isMuted ? "Mute requested; awaiting native acknowledgement." : "Sound requested; awaiting native acknowledgement (system volume unchanged).";
        RefreshPlaybackActions();
    }

    private void RequestPlaybackStop()
    {
        if (!IsOfflinePlaybackEnabled) return;
        _playbackDispatcher!.VerifyAccess();
        _playbackGeneration++;
        if (_playback is { Stopping: false } active)
        {
            active.Stopping = true;
            active.Control.Muted = true;
            active.Cancellation.Cancel();
            PlaybackStatus = "Stopping local playback and releasing resources...";
        }
        _isMuted = true; _isPaused = false; _frameShown = false;
        PlaybackImage = null;
        RefreshPlaybackActions();
    }

    // Clear, reselect, unload and window close all invalidate the generation immediately.
    // Only the dedicated worker may retire the native session; UI never calls Close or kills it.
    public async Task StopPlaybackAsync()
    {
        if (!IsOfflinePlaybackEnabled) return;
        _playbackDispatcher!.VerifyAccess();
        var active = _playback;
        RequestPlaybackStop();
        if (active is not null) await active.Task;
    }

    private bool StillPlaying(PlaybackOperation operation) =>
        ReferenceEquals(_playback, operation) && operation.Generation == _playbackGeneration && !operation.Stopping
        && !operation.Cancellation.IsCancellationRequested && ReferenceEquals(Current, operation.Candidate);

    private async Task PlayCoreAsync(PlaybackOperation operation, Dispatcher dispatcher)
    {
        string finalStatus = "Local playback stopped. Original files unchanged.";
        bool failed = false, workerStarted = false;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(operation.Cancellation.Token);
            budget.CancelAfter(TimeSpan.FromSeconds(30));
            var snapshot = await Task.Run(() => LocalEditorialReviewReader.ReadPlaybackSnapshotAsync(
                operation.Candidate, budget.Token), budget.Token).ConfigureAwait(false);
            bool proceed = await dispatcher.InvokeAsync(() =>
            {
                if (!StillPlaying(operation)) return false;
                PlaybackStatus = "Verified local cut. Opening the offline player, muted.";
                return true;
            }).Task.ConfigureAwait(false);
            if (!proceed) return;
            budget.CancelAfter(Timeout.Infinite);
            workerStarted = true;
            await RunNativeWorkerAsync(_playbackEngine!, snapshot, operation.Control,
                frame => PresentFrame(dispatcher, operation, snapshot, frame),
                progress => PresentProgress(dispatcher, operation, progress), operation.Cancellation.Token)
                .ConfigureAwait(false);
            if (!operation.Cancellation.IsCancellationRequested)
            {
                if (operation.LastProgress is { Ended: true } ended)
                    finalStatus = ended.Describe() + " Session closed. No release or review approval was granted.";
                else
                {
                    failed = true;
                    finalStatus = new LocalEditorialPlaybackFailure(LocalEditorialPlaybackFailureStage.MissingEndAcknowledgement,
                        unchecked((int)0x80004005), operation.LastProgress).Describe();
                }
            }
        }
        catch (OperationCanceledException)
        {
            finalStatus = "Local playback stopped, or verification timed out. Original files unchanged.";
        }
        catch (LocalEditorialPlaybackDiagnosticException diagnostic)
        {
            failed = true;
            finalStatus = diagnostic.Failure.Describe();
        }
        catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
        {
            // A failed native/pinned-read operation must never fall through to another player.
            // Show only the fixed stage and numerical HRESULT, never exception bodies or paths.
            failed = true;
            finalStatus = new LocalEditorialPlaybackFailure(workerStarted ? LocalEditorialPlaybackFailureStage.Worker :
                LocalEditorialPlaybackFailureStage.SnapshotVerification, e.HResult, operation.LastProgress).Describe();
        }
        finally
        {
            try
            {
                if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        if (!ReferenceEquals(_playback, operation)) return;
                        bool stopped = operation.Stopping || operation.Generation != _playbackGeneration;
                        _playback = null;
                        _isMuted = true; _isPaused = false; _frameShown = false;
                        // Stale or stopped sessions never display even a last queued frame.
                        PlaybackImage = null;
                        // Stop arriving after a primary fault must not hide its HRESULT or Close result.
                        // Clearing or reselecting another current cut still removes the old diagnostic.
                        bool sameCandidate = ReferenceEquals(Current, operation.Candidate);
                        if (stopped && !(failed && sameCandidate))
                            PlaybackStatus = sameCandidate && operation.LastProgress is { } last
                                ? "Local playback stopped. Last accepted: " + last.Describe()
                                : "Local playback stopped. Original files unchanged.";
                        else PlaybackStatus = finalStatus;
                        RefreshPlaybackActions();
                    }).Task.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { /* dispatcher already closed */ }
            finally { operation.Dispose(); }
        }
    }

    private static Task RunNativeWorkerAsync(ILocalEditorialPlaybackEngine engine, LocalEditorialPlaybackSnapshot snapshot,
        LocalEditorialPlaybackControl control, Action<LocalEditorialPlaybackFrame> present, Action<LocalEditorialPlaybackProgress> report, CancellationToken ct)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try { engine.Run(snapshot, control, present, report, ct); completion.TrySetResult(); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }) { IsBackground = true, Name = "Local editorial playback MTA" };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        return completion.Task;
    }

    private void PresentFrame(Dispatcher dispatcher, PlaybackOperation operation, LocalEditorialPlaybackSnapshot snapshot,
        LocalEditorialPlaybackFrame frame)
    {
        if (operation.Cancellation.IsCancellationRequested || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
        var facts = snapshot.Facts;
        int stride = checked(facts.Width * 4);
        int bytes = checked(stride * facts.Height);
        if (bytes is <= 0 or > LocalEditorialPlaybackNative.MaxFrameBytes ||
            frame.Width != facts.Width || frame.Height != facts.Height || frame.Stride != stride ||
            frame.Pixels.Length != bytes || frame.Pts100ns < 0 || frame.Pts100ns > facts.Duration.Ticks)
            throw new InvalidDataException("LOCAL_EDITORIAL_PLAYBACK_BITMAP_BOUNDS");
        // The synchronous dispatcher operation consumes one borrowed buffer before native Tick
        // can write the next frame. No unbounded frame queue and no native callback into managed UI.
        dispatcher.InvokeAsync(() =>
        {
            if (!StillPlaying(operation)) return;
            if (frame.Pts100ns <= operation.LastPts)
                throw new InvalidDataException("LOCAL_EDITORIAL_PLAYBACK_FRAME_ORDER");
            operation.LastPts = frame.Pts100ns;
            var bitmap = PlaybackImage;
            if (bitmap is null)
            {
                bitmap = new WriteableBitmap(facts.Width, facts.Height, 96, 96, PixelFormats.Bgra32, null);
                bitmap.WritePixels(new Int32Rect(0, 0, facts.Width, facts.Height), frame.Pixels, stride, 0);
                PlaybackImage = bitmap;
            }
            else bitmap.WritePixels(new Int32Rect(0, 0, facts.Width, facts.Height), frame.Pixels, stride, 0);
            _frameShown = true;
            RefreshPlaybackActions();
        }, DispatcherPriority.Render, operation.Cancellation.Token).Task.GetAwaiter().GetResult();
    }

    private void PresentProgress(Dispatcher dispatcher, PlaybackOperation operation, LocalEditorialPlaybackProgress progress)
    {
        if (operation.Cancellation.IsCancellationRequested || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
        dispatcher.InvokeAsync(() =>
        {
            if (!StillPlaying(operation)) return;
            operation.LastProgress = progress;
            // Report only values acknowledged by the validated native Tick, not the request or a
            // synthetic timer. Native report is immutable numeric metadata; no media/path export.
            string pending = progress.Paused != _isPaused || progress.Muted != _isMuted
                ? " Control request pending." : "";
            PlaybackStatus = progress.Describe() + pending;
        }, DispatcherPriority.Background, operation.Cancellation.Token).Task.GetAwaiter().GetResult();
    }
    // Receipt values are not trusted text. Do not surface raw exception bodies or source paths.
    private static bool ExpectedFileError(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException
        or FormatException or OverflowException
        or PicotooPet.Desktop.Services.QualityObservation.VisualObservationException;
}
