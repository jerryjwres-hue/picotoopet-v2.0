using System.IO;
using System.Windows;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.ViewModels;

namespace PicotooPet.Desktop.Views;

// Same existing FilmStudio route; explicit file choices only, no app-wide navigation or session command.
public partial class LocalEditorialReviewPanel : System.Windows.Controls.UserControl
{
    private LocalEditorialReviewViewModel? _boundModel;
    public LocalEditorialReviewPanel()
    {
        InitializeComponent();
        // The initial literal markup is collapsed and disabled, even before any binding resolves.
        // A missing, unrelated or production DataContext must never expose the offline player.
        _boundModel = DataContext as LocalEditorialReviewViewModel;
        UpdatePlaybackSurface(_boundModel);
        DataContextChanged += (_, args) =>
        {
            UpdatePlaybackSurface(null);
            if (!ReferenceEquals(args.OldValue, args.NewValue) && args.OldValue is LocalEditorialReviewViewModel old)
                old.Clear();
            _boundModel = args.NewValue as LocalEditorialReviewViewModel;
            UpdatePlaybackSurface(_boundModel);
        };
    }

    private void UpdatePlaybackSurface(LocalEditorialReviewViewModel? model)
    {
        // Hide/disable is explicit and does not rely on inherited DataContext or timing of WPF bindings.
        // Only the actual distinct offline entry constructs a model that opts into local playback.
        bool enabled = model?.IsOfflinePlaybackEnabled == true;
        OfflinePlaybackControls.IsEnabled = enabled;
        OfflinePlaybackControls.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        ProjectWorklistControls.IsEnabled = enabled;
        ProjectWorklistControls.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool StillBound(LocalEditorialReviewViewModel model) =>
        IsLoaded && ReferenceEquals(_boundModel, model);

    private async void OpenTimeline_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not LocalEditorialReviewViewModel model || !model.CanSelect) return;
        model.Clear();
        var folder = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择本地私审剪辑工程目录（仅明确选择目录下的源文件将被核验）", Multiselect = false,
        };
        if (folder.ShowDialog(Window.GetWindow(this)) != true || !StillBound(model)) return;
        try
        {
            using var project = LocalEditorialReviewReader.PinSelectedProject(folder.FolderName);
            var receipt = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择同一工程的 assembly-receipt.json 或 native-receipt.json", InitialDirectory = folder.FolderName,
                Filter = "剪辑回执|*.json", CheckFileExists = true, Multiselect = false,
            };
            if (receipt.ShowDialog(Window.GetWindow(this)) == true && StillBound(model))
                await model.LoadPinnedCutAsync(project, receipt.FileName);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException
            or PicotooPet.Desktop.Services.QualityObservation.VisualObservationException)
        {
            if (StillBound(model)) model.ReportSelectionInvalid();
        }
    }

    private async void OpenProjectWorklist_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not LocalEditorialReviewViewModel model || !model.CanLoadProjectWorklist) return;
        model.Clear();
        var folder = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择本地项目目录（只读取明确选择的计划及对照回执）", Multiselect = false,
        };
        if (folder.ShowDialog(Window.GetWindow(this)) != true || !StillBound(model)) return;
        try
        {
            using var project = LocalEditorialReviewReader.PinSelectedProject(folder.FolderName);
            var plan = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择该项目的作者分镜计划 JSON", InitialDirectory = folder.FolderName,
                Filter = "项目计划|*.json", CheckFileExists = true, Multiselect = false,
            };
            if (plan.ShowDialog(Window.GetWindow(this)) != true || !StillBound(model)) return;
            var comparison = new Microsoft.Win32.OpenFileDialog
            {
                Title = "可选：选择同一项目的已完成剪辑回执；取消则仅查看计划",
                InitialDirectory = folder.FolderName, Filter = "剪辑回执|*.json",
                CheckFileExists = true, Multiselect = false,
            };
            string? receipt = comparison.ShowDialog(Window.GetWindow(this)) == true ? comparison.FileName : null;
            if (StillBound(model))
                await model.LoadPinnedProjectWorklistAsync(project, plan.FileName, receipt);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException
            or PicotooPet.Desktop.Services.QualityObservation.VisualObservationException)
        {
            if (StillBound(model)) model.ReportSelectionInvalid();
        }
    }


    private async void OpenCompatibility_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not LocalEditorialReviewViewModel model || !model.CanSelect) return;
        model.Clear();
        var media = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要核验的本地私审视频", Filter = "视频|*.mp4;*.mov;*.mkv",
            CheckFileExists = true, Multiselect = false,
        };
        if (media.ShowDialog(Window.GetWindow(this)) != true || !StillBound(model)) return;
        var receipt = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择该视频的已有兼容诊断 JSON", Filter = "诊断回执|*.json",
            CheckFileExists = true, Multiselect = false,
        };
        if (receipt.ShowDialog(Window.GetWindow(this)) == true && StillBound(model))
            await model.LoadCompatibilityAsync(media.FileName, receipt.FileName);
    }

    private async void OpenFeedback_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not LocalEditorialReviewViewModel model || !model.CanReadFeedback) return;
        var snapshot = model.Current;
        var note = new Microsoft.Win32.OpenFileDialog
        {
            Title = "明确选择该私审视频的本地复审注记回执", Filter = "回执|*.json",
            CheckFileExists = true, Multiselect = false,
        };
        if (note.ShowDialog(Window.GetWindow(this)) == true && StillBound(model) && ReferenceEquals(model.Current, snapshot))
            await model.ReadFaceFeedbackAsync(note.FileName);
    }

    private async void Play_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is LocalEditorialReviewViewModel model && model.CanPlay)
            await model.PlayAsync();
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is LocalEditorialReviewViewModel model && model.CanPause) model.PauseOrResume();
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is LocalEditorialReviewViewModel model && model.CanStop)
            await model.StopPlaybackAsync();
    }

    private void Sound_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is LocalEditorialReviewViewModel model && model.CanToggleSound) model.ToggleSound();
    }
    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is LocalEditorialReviewViewModel model) model.Clear();
    }

    private void Panel_Unloaded(object sender, RoutedEventArgs e)
    {
        _boundModel?.Clear();
    }
}
