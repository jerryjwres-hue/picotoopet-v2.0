using System.IO;
using System.Text.Json;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.ViewModels;

/// <summary>UNVERIFIED DRAFT. Only transient presentation; no Core session, queue, persisted status, or publication action.</summary>
public sealed class LocalEditorialReviewViewModel : ObservableObject
{
    private CancellationTokenSource? _active;
    private int _generation;
    private LocalEditorialEvidence? _current;
    private string _status = "选择本地剪辑工程及回执，或选择影片与兼容诊断回执。不会提交任务。";
    private string _feedback = "";
    private bool _busy;

    public string Authority { get; } = "NONE";
    public bool CanSelect => !_busy;
    public bool CanReadFeedback => !_busy && Current is not null;
    public LocalEditorialEvidence? Current
    {
        get => _current;
        private set
        {
            if (SetProperty(ref _current, value)) RaisePropertyChanged(nameof(CanReadFeedback));
        }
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
                RaisePropertyChanged(nameof(CanReadFeedback));
            }
        }
    }

    public void Clear()
    {
        _generation++;
        // The task disposing this token source still owns it; do not dispose while hashing.
        _active?.Cancel();
        _active = null;
        Current = null;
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

    // Receipt values are not trusted text. Do not surface raw exception bodies or source paths.
    private static bool ExpectedFileError(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException
        or FormatException or OverflowException
        or PicotooPet.Desktop.Services.QualityObservation.VisualObservationException;
}
