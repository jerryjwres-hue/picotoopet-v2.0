using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PicotooPet.Desktop.ViewModels;
using PicotooPet.Desktop.Core.Production;
using PicotooPet.Desktop.Views;

namespace PicotooPet.Desktop.Views.Pages;

/// <summary>任务中心视图只转发显式用户动作；原始异常仅由 Session 写入脱敏日志。</summary>
public partial class TaskCenterPage : System.Windows.Controls.UserControl
{
    public TaskCenterPage()
    {
        InitializeComponent();
    }

    private int _researchActionsRunning;
    private bool _reauthorizationEligible;
    private bool _requestRecovery, _completeRecovery, _continueResearch, _executeResearch;
    private async Task ResearchActionAsync(Func<Task<System.Text.Json.JsonElement>> action)
    {
        _researchActionsRunning++;
        ResearchImport.IsEnabled = false;
        WaitingDraftImport.IsEnabled = false;
        ResearchExecute.IsEnabled = false;
        ResearchReauthorize.IsEnabled = false;
        ResearchRefresh.IsEnabled = false;
        ResearchRequestRecovery.IsEnabled = false;
        ResearchCompleteRecovery.IsEnabled = false;
        ResearchContinue.IsEnabled = false;
        ResearchBrowseEvidence.IsEnabled = false;
        ResearchClearEvidence.IsEnabled = false;
        _reauthorizationEligible = _requestRecovery = _completeRecovery = _continueResearch = _executeResearch = false;
        try
        {
            var receipt = await action();
            var tasks = receipt.GetProperty("tasks").EnumerateArray().ToArray();
            bool Flag(string name) => receipt.TryGetProperty(name, out var value)
                && value.ValueKind == System.Text.Json.JsonValueKind.True;
            string? Field(string name) => receipt.TryGetProperty(name, out var value)
                && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
            _requestRecovery = Flag("recovery_request_available");
            _completeRecovery = Flag("recovery_complete_available");
            _continueResearch = Flag("continuation_available");
            _executeResearch = (!Flag("waiting_draft") || Flag("execution_supported"))
                && !Flag("execution_blocked_by_recovery") && !Flag("approval_expired")
                && Field("approval_status") == "Approved"
                && tasks.Any(t => t.GetProperty("status").GetString() == "Pending")
                && tasks.All(t => t.GetProperty("status").GetString() is "Pending" or "Succeeded");
            _reauthorizationEligible = receipt.TryGetProperty("reauthorization_eligible", out var eligible)
                && eligible.ValueKind == System.Text.Json.JsonValueKind.True;
            var expired = receipt.TryGetProperty("approval_expired", out var expiry)
                && expiry.ValueKind == System.Text.Json.JsonValueKind.True;
            ResearchStatus.Text = $"Core：{receipt.GetProperty("status").GetString()}；执行审批：{receipt.GetProperty("approval_status").GetString()}；审批 ID：{receipt.GetProperty("approval_id").GetString()}\n"
                + string.Join("；", tasks.Select(t => $"{t.GetProperty("task_id").GetString()}={t.GetProperty("status").GetString()}"
                    + (t.TryGetProperty("attempt_count", out var attempt) ? $" (Attempt={attempt.GetInt32()})" : "")
                    + (t.TryGetProperty("recovery_provenance", out var provenance) ? $" [{provenance.GetString()}]" : "")))
                + (Field("recovery_approval_id") is { } recoveryId
                    ? $"\n恢复审批：{Field("recovery_approval_status")}；ID：{recoveryId}；证据类型：{Field("recovery_history_kind")}"
                        + $"\nPNG SHA256：{Field("recovery_png_sha256")}；证据 SHA256：{Field("recovery_evidence_sha256")}"
                    : "")
                + (_requestRecovery ? "\n已有提交等待恢复；请选择原始证据（完整 history 留空），仅申请审批，不会生成。" : "")
                + (_completeRecovery ? "\n可确认已批准的恢复：同一 Attempt，零次 GPU 提交。" : "")
                + (_continueResearch ? "\n原有结果已对账，可申请仅剩余未执行任务的独立授权。" : "")
                + (expired ? (_reauthorizationEligible
                    ? "\n原审批已过期；可显式申请新的 Pending 审批，原记录与次数保留。"
                    : "\n原审批已过期；当前任务不满足重新申请条件。") : "")
                + "\n输出：%LOCALAPPDATA%/PicotooPetV2/MediaWorker/v1/research/keyframes/实验包SHA256/；完成仅表示候选文件通过技术核验，仍需视觉审核。";
        }
        catch (ProductionWorkerException error) when (error.Code is "KEYFRAME_PRECLAIM_GPU_WAIT_TIMEOUT" or "KEYFRAME_PRECLAIM_GPU_ACCESS_FAILED")
        {
            // 05. Only the typed initial acquisition failure proves this action
            //     never entered claim/POST. All later exceptions remain conservative.
            ResearchStatus.Text = $"本次执行在领取前停止：{error.Code}。本次尚未发送领取或 GPU 提交请求；请刷新 Core 审批和任务状态，不自动重试。";
        }
        catch (Exception)
        {
            ResearchStatus.Text = "研究操作已停止。请刷新 Core 审批/任务状态；需要有效配对、已批准且未过期的执行授权、空闲共享 GPU 和原有模型。提交结果不明时禁止重试；HOLD 和 LTX permit 未被修改。";
        }
        finally
        {
            _researchActionsRunning--;
            ResearchImport.IsEnabled = _researchActionsRunning == 0;
            WaitingDraftImport.IsEnabled = _researchActionsRunning == 0;
            var idle = _researchActionsRunning == 0;
            ResearchExecute.IsEnabled = idle && _executeResearch;
            ResearchRefresh.IsEnabled = idle;
            ResearchReauthorize.IsEnabled = idle && _reauthorizationEligible;
            ResearchRequestRecovery.IsEnabled = idle && _requestRecovery;
            ResearchCompleteRecovery.IsEnabled = idle && _completeRecovery;
            ResearchContinue.IsEnabled = idle && _continueResearch;
            ResearchBrowseEvidence.IsEnabled = idle && _requestRecovery;
            ResearchClearEvidence.IsEnabled = idle && _requestRecovery;
        }
    }

    private async void ImportResearch_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not TaskCenterPageViewModel vm) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "冻结实验包 (*.zip)|*.zip", Multiselect = false };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await ResearchActionAsync(() => vm.ImportKeyframeResearchAsync(dialog.FileName, CancellationToken.None));
    }
    private async void ImportWaitingDraft_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not TaskCenterPageViewModel vm || _researchActionsRunning != 0) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "B 三镜冻结请求 (round-request.json)|round-request.json", Multiselect = false };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await ResearchActionAsync(() => vm.ImportWaitingDraftRoundAsync(dialog.FileName, CancellationToken.None));
    }
    private async void RefreshResearch_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is TaskCenterPageViewModel vm) await ResearchActionAsync(() => vm.ReadKeyframeResearchAsync(CancellationToken.None));
    }
    private async void ReauthorizeResearch_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not TaskCenterPageViewModel vm || !_reauthorizationEligible) return;
        // 01. Request only; existing Approval Center is still mandatory.
        if (MessageBox.Show(Window.GetWindow(this),
            "仅对已过期、从未领取的原实验申请一条新的待批准执行授权？旧审批及任务次数保持不变，不会开始生成。",
            "申请新的执行审批", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await ResearchActionAsync(() => vm.RequestKeyframeReauthorizationAsync(CancellationToken.None));
    }
    private async void RevokeResearch_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is TaskCenterPageViewModel vm) await ResearchActionAsync(() => vm.RevokeKeyframeResearchAsync(CancellationToken.None));
    }
    private async void ExecuteResearch_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is TaskCenterPageViewModel vm && _executeResearch && _researchActionsRunning == 0)
            await ResearchActionAsync(() => vm.ExecuteKeyframeResearchAsync(CancellationToken.None));
    }

    // 06. Explicit local selection; no upload or fabricated history.
    private void BrowseResearchEvidence_Click(object sender, RoutedEventArgs e)
    {
        if (!_requestRecovery || _researchActionsRunning != 0) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "旧版 status/outputs JSON (*.json)|*.json", Multiselect = false };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) ResearchLegacyEvidencePath.Text = dialog.FileName;
    }
    private void ClearResearchEvidence_Click(object sender, RoutedEventArgs e)
    {
        if (_researchActionsRunning == 0) ResearchLegacyEvidencePath.Clear();
    }
    private async void RequestResearchRecovery_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is TaskCenterPageViewModel vm && _requestRecovery && _researchActionsRunning == 0)
        {
            var path = string.IsNullOrWhiteSpace(ResearchLegacyEvidencePath.Text) ? null : ResearchLegacyEvidencePath.Text;
            await ResearchActionAsync(() => vm.RequestKeyframeRecoveryAsync(path, CancellationToken.None));
        }
    }
    private async void CompleteResearchRecovery_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is TaskCenterPageViewModel vm && _completeRecovery && _researchActionsRunning == 0)
            await ResearchActionAsync(() => vm.CompleteKeyframeRecoveryAsync(CancellationToken.None));
    }
    private async void ContinueResearch_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is TaskCenterPageViewModel vm && _continueResearch && _researchActionsRunning == 0)
            await ResearchActionAsync(() => vm.RequestKeyframeContinuationAsync(CancellationToken.None));
    }

    private void TaskList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not System.Windows.Controls.ListView listView
            || e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(listView, source) is not System.Windows.Controls.ListViewItem row)
        {
            return;
        }

        listView.SelectedItem = row.DataContext;
        OpenSelectedTaskDetail();
    }

    private void OpenTaskDetail_Click(object sender, RoutedEventArgs e)
    {
        OpenSelectedTaskDetail();
    }

    private void OpenSelectedTaskDetail()
    {
        if (DataContext is not TaskCenterPageViewModel { SelectedTask: { } task })
        {
            MessageBox.Show(Window.GetWindow(this), "请先选择一个任务。", "查看任务", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var gateway = TaskDetailGatewayContext.GetGateway(this)
                ?? throw new InvalidOperationException("任务详情服务尚未就绪。");
            TaskDetailViewModel detailViewModel = gateway.Create(task.TaskId);
            new TaskDetailWindow(detailViewModel)
            {
                Owner = Window.GetWindow(this),
            }.Show();
        }
        catch (Exception)
        {
            ShowSafeError("无法打开任务", "任务详情暂时无法打开。任务本身没有被修改，请刷新后重试。");
        }
    }

    private async void CreateDiagnostic_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not TaskCenterPageViewModel viewModel)
        {
            return;
        }
        try
        {
            await viewModel.CreateDiagnosticAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            ShowSafeError("创建系统诊断失败", "系统诊断任务未能创建。详细信息已写入脱敏日志，请稍后重试。");
        }
    }

    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not TaskCenterPageViewModel viewModel
            || viewModel.SelectedTask is null)
        {
            return;
        }

        var confirmation = MessageBox.Show(
            Window.GetWindow(this),
            $"确定取消任务 {viewModel.SelectedTask.TaskId}？\n\n如果任务正在运行，Mac Worker 会先安全停止子进程，再提交唯一取消终态。",
            "确认取消任务",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await viewModel.CancelSelectedAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            ShowSafeError("取消任务失败", "取消请求未能完成。任务仍由 Mac Core 的状态机管理，详细信息已写入脱敏日志。");
        }
    }

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not TaskCenterPageViewModel viewModel)
        {
            return;
        }
        try
        {
            await viewModel.RetrySelectedAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            ShowSafeError("重试任务失败", "重试子任务未能创建。原任务不会被重新打开，详细信息已写入脱敏日志。");
        }
    }

    private async void ViewDiagnosticResult_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not TaskCenterPageViewModel viewModel)
        {
            return;
        }
        try
        {
            await viewModel.LoadSelectedDiagnosticResultAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            ShowSafeError("读取诊断结果失败", "诊断结果无法安全显示。详细信息已写入脱敏日志，任务结果不会被修改。");
        }
    }

    private void ShowSafeError(string title, string message)
    {
        MessageBox.Show(Window.GetWindow(this), message, title, MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
