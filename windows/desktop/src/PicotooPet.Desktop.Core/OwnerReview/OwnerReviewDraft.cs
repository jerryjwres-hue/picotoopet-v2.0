using System.Security.Cryptography;
using System.Text.Json;

namespace PicotooPet.Desktop.Core.OwnerReview;

/// <summary>字段分组：身份/场景事实与创作意图分开显示。</summary>
public enum OwnerReviewFieldGroup
{
    IdentityAndSceneFacts,
    CreativeIntent,
}

/// <summary>单字段当前决定（无默认值；null 代表主人尚未决定）。</summary>
public sealed class OwnerReviewFieldState
{
    public OwnerReviewFieldState(OwnerFieldProposal proposal)
    {
        Proposal = proposal;
        // UNKNOWN fields have no authority hint; group by the Core field contract.
        // Identity describes observed/owner-attested facts; pose/scene/camera are intent.
        Group = proposal.FieldPath.StartsWith("subject_lock.", StringComparison.Ordinal)
            ? OwnerReviewFieldGroup.IdentityAndSceneFacts
            : OwnerReviewFieldGroup.CreativeIntent;
    }

    public OwnerFieldProposal Proposal { get; }
    public OwnerReviewFieldGroup Group { get; }
    public string? Decision { get; set; }
    public string CorrectedText { get; set; } = string.Empty;

    /// <summary>Core 标记为 UNKNOWN/CONFLICT 的字段不允许直接 CONFIRM。</summary>
    public bool CanConfirm => Proposal.Status == OwnerReviewWire.StatusExplicit;
}

/// <summary>Commit 门禁原因，供 UI 精确提示。</summary>
public enum OwnerReviewCommitBlock
{
    None,
    NoPreview,
    PreviewStale,
    NeedsHuman,
    NotExplicitlyConfirmed,
    AlreadyCommitted,
}

/// <summary>
/// 一次主人审核会话状态：提案 → 逐字段决定 → Core 预览 → 显式提交。
/// 任何决定变化都会使既有预览失效；预览内容永远来自 Core，客户端不计算权威摘要。
/// </summary>
public sealed class OwnerReviewDraft
{
    private static readonly char[] SplitChars = ['\n', '\r', ';', '；'];
    private readonly Dictionary<string, OwnerReviewFieldState> _fields;
    private string? _previewedFingerprint;
    private bool _staticPetStorySelected;
    private bool _dynamicPetStorySelected;
    private bool _researchGuidanceSelected;

    public OwnerReviewDraft(OwnerReviewProposal proposal)
    {
        Proposal = proposal;
        DynamicMotionDigest = ReadMotionDigest(proposal.DynamicMotionProposal);
        ResearchGuidanceDigest = ReadGuidanceDigest(proposal);
        _fields = proposal.Fields
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => new OwnerReviewFieldState(pair.Value), StringComparer.Ordinal);
    }

    public OwnerReviewProposal Proposal { get; }
    public IReadOnlyCollection<OwnerReviewFieldState> Fields => _fields.Values;
    public OwnerReviewPreview? Preview { get; private set; }
    public OwnerReviewCommit? Committed { get; private set; }
    public bool OwnerExplicitlyConfirmed { get; set; }

    /// <summary>Separate explicit owner selection; this policy is NEVER auto-enabled.</summary>
    public bool StaticPetStorySelected
    {
        get => _staticPetStorySelected;
        set
        {
            if (value && HasDynamicMotion) throw new InvalidOperationException("动态故事不得退回静态策略。");
            if (_staticPetStorySelected == value) return;
            _staticPetStorySelected = value;
            InvalidatePreview();
        }
    }

    // 01. 动态动作必须由 Core 提案绑定，且默认不授权。
    public string? DynamicMotionDigest { get; }
    public bool HasDynamicMotion => DynamicMotionDigest is not null;
    public bool DynamicPetStorySelected
    {
        get => _dynamicPetStorySelected;
        set
        {
            if (value && !HasDynamicMotion) throw new InvalidOperationException("没有可审核的动态提案。");
            if (_dynamicPetStorySelected == value) return;
            _dynamicPetStorySelected = value;
            InvalidatePreview();
        }
    }

    // 02. 研究建议单独确认：Core 提供摘要，客户端不得重算或自动批准。
    public string? ResearchGuidanceDigest { get; }
    public bool HasResearchGuidance => ResearchGuidanceDigest is not null;
    public bool ResearchGuidanceSelected
    {
        get => _researchGuidanceSelected;
        set
        {
            if (value && !HasResearchGuidance) throw new InvalidOperationException("没有可审核的研究建议。");
            if (_researchGuidanceSelected == value) return;
            _researchGuidanceSelected = value;
            InvalidatePreview();
        }
    }

    private string? SelectedGuidanceDigest => ResearchGuidanceSelected ? ResearchGuidanceDigest : null;

    private static string? ReadGuidanceDigest(OwnerReviewProposal proposal)
    {
        var candidate = proposal.ResearchGuidance;
        var digest = proposal.ResearchGuidanceDigest;
        if (candidate is null || candidate.Value.ValueKind == JsonValueKind.Null)
        {
            if (digest is not null) throw new InvalidOperationException("研究建议缺少正文。");
            return null;
        }
        var value = candidate.Value;
        if (digest is not { Length: 64 } || !digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("schema_version", out var schema)
            || schema.ValueKind != JsonValueKind.String || schema.GetString() != "creative.research_guidance.v1"
            || !value.TryGetProperty("attribution_status", out var attribution)
            || attribution.ValueKind != JsonValueKind.String || attribution.GetString() != "UNVERIFIED"
            || !value.TryGetProperty("local_only", out var local) || local.ValueKind != JsonValueKind.True
            || !value.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array
            || rules.GetArrayLength() is < 1 or > 12)
        {
            throw new InvalidOperationException("研究建议提案格式或来源状态无效。");
        }
        return digest;
    }

    private string? SelectedPolicy => DynamicPetStorySelected ? Proposal.DynamicMotionProposal!.Value.GetProperty("policy").GetString()
        : StaticPetStorySelected ? OwnerReviewWire.StaticPetStoryPolicy : null;

    private static string? ReadMotionDigest(JsonElement? candidate)
    {
        if (candidate is null || candidate.Value.ValueKind == JsonValueKind.Null) return null;
        var value = candidate.Value;
        if (value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("policy", out var policy) || policy.ValueKind != JsonValueKind.String
            || policy.GetString() is not (OwnerReviewWire.DynamicPetStoryPolicy or OwnerReviewWire.DynamicWaitingStoryPolicy)
            || !value.TryGetProperty("motion_digest", out var hash) || hash.ValueKind != JsonValueKind.String
            || hash.GetString() is not { Length: 64 } digest
            || !digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            || !value.TryGetProperty("motion", out var motion) || motion.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("shots", out var shots) || shots.ValueKind != JsonValueKind.Array
            || shots.GetArrayLength() != 3
            || !value.TryGetProperty("states", out var states) || states.ValueKind != JsonValueKind.Array
            || states.GetArrayLength() != 4
            || !value.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String
            || status.GetString() != "DYNAMIC_PROPOSAL_REQUIRES_OWNER_REVIEW"
            || !value.TryGetProperty("owner_approved", out var owner) || owner.ValueKind != JsonValueKind.False
            || !value.TryGetProperty("can_queue", out var queue) || queue.ValueKind != JsonValueKind.False
            || !value.TryGetProperty("gpu_post_authorized", out var gpu) || gpu.ValueKind != JsonValueKind.False)
        {
            throw new InvalidOperationException("动态动作提案格式或权限状态无效。");
        }
        return digest;
    }

    /// <summary>当前预览对应的幂等键；同一预览的重试复用同一键，新预览换新键。</summary>
    public string? IdempotencyKey { get; private set; }

    public IEnumerable<OwnerReviewFieldState> Group(OwnerReviewFieldGroup group) =>
        _fields.Values.Where(field => field.Group == group);

    public void SetDecision(string fieldPath, string? decision, string? correctedText = null)
    {
        if (!_fields.TryGetValue(fieldPath, out var field))
        {
            throw new ArgumentException("未知字段。", nameof(fieldPath));
        }
        if (decision is not (null or OwnerReviewWire.DecisionConfirm or OwnerReviewWire.DecisionCorrect
            or OwnerReviewWire.DecisionUnknown))
        {
            throw new ArgumentException("决定必须是 CONFIRM / CORRECT / UNKNOWN。", nameof(decision));
        }
        field.Decision = decision;
        field.CorrectedText = correctedText ?? string.Empty;
        InvalidatePreview();
    }

    /// <summary>所有字段都已明确决定，且 CONFIRM/CORRECT 条件成立。返回第一个问题的中文说明。</summary>
    public string? FirstValidationProblem()
    {
        foreach (var field in _fields.Values)
        {
            if (field.Decision is null)
            {
                return $"字段 {field.Proposal.FieldPath} 尚未决定（不允许默认确认）。";
            }
            if (field.Decision == OwnerReviewWire.DecisionConfirm && !field.CanConfirm)
            {
                return $"字段 {field.Proposal.FieldPath} 来源未知或冲突，不能直接确认，请更正或标记未知。";
            }
            if (field.Decision == OwnerReviewWire.DecisionCorrect
                && string.IsNullOrWhiteSpace(field.CorrectedText)
                // Owner can explicitly attest "none" for these optional ARRAY facts.
                && field.Proposal.FieldPath is not (
                    "subject_lock.distinguishing_marks" or "scene_lock.temporary_accessories"))
            {
                return $"字段 {field.Proposal.FieldPath} 选择了更正，必须填写更正值。";
            }
        }
        if (HasDynamicMotion && !DynamicPetStorySelected)
        {
            return "请明确核对并选择本次动态动作策略。";
        }
        if (HasResearchGuidance && !ResearchGuidanceSelected)
        {
            return "请核对并明确选择本次研究风格建议。";
        }
        return null;
    }

    public OwnerReviewPreviewRequest BuildPreviewRequest()
    {
        if (FirstValidationProblem() is { } problem)
        {
            throw new InvalidOperationException(problem);
        }
        var decisions = _fields.Values
            .Select(field => new OwnerFieldDecision(
                field.Proposal.FieldPath,
                field.Decision!,
                field.Decision == OwnerReviewWire.DecisionCorrect
                    ? ToJson(field.CorrectedText, field.Proposal.FieldPath) : null))
            .ToList();
        return new OwnerReviewPreviewRequest(
            Proposal.GoalId, Proposal.ReviewActorId, Proposal.ProposalDigest, decisions,
            SelectedPolicy, DynamicPetStorySelected ? DynamicMotionDigest : null, SelectedGuidanceDigest);
    }

    /// <summary>接受 Core 返回的预览，并为这一预览分配新的幂等键。</summary>
    public void AcceptPreview(OwnerReviewPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.ProposalDigest != Proposal.ProposalDigest
            || preview.GoalId != Proposal.GoalId
            || preview.StoryPolicyOptIn != SelectedPolicy
            || preview.ConfirmedMotionDigest != (DynamicPetStorySelected ? DynamicMotionDigest : null)
            || preview.ConfirmedGuidanceDigest != SelectedGuidanceDigest)
        {
            throw new OwnerReviewException(OwnerReviewFailureKind.Conflict, 409, "OWNER_REVIEW_PREVIEW_MISMATCH");
        }
        Preview = preview;
        _previewedFingerprint = Fingerprint();
        OwnerExplicitlyConfirmed = false;
        IdempotencyKey = "owner-review-" + Guid.NewGuid().ToString("N");
    }

    public OwnerReviewCommitBlock CommitBlock()
    {
        if (Committed is not null)
        {
            return OwnerReviewCommitBlock.AlreadyCommitted;
        }
        if (Preview is null)
        {
            return OwnerReviewCommitBlock.NoPreview;
        }
        if (_previewedFingerprint != Fingerprint())
        {
            return OwnerReviewCommitBlock.PreviewStale;
        }
        if (Preview.Outcome != OwnerReviewWire.OutcomeReady || Preview.StateFacts is null)
        {
            return OwnerReviewCommitBlock.NeedsHuman;
        }
        return OwnerExplicitlyConfirmed ? OwnerReviewCommitBlock.None : OwnerReviewCommitBlock.NotExplicitlyConfirmed;
    }

    public OwnerReviewCommitRequest BuildCommitRequest()
    {
        if (CommitBlock() != OwnerReviewCommitBlock.None || Preview is null)
        {
            throw new InvalidOperationException("提交条件未满足：" + CommitBlock());
        }
        return new OwnerReviewCommitRequest(
            BuildPreviewRequest(),
            Preview.SourceRevisionDigest,
            Preview.ReviewDigest,
            Preview.PreviewDigest);
    }

    public void MarkCommitted(OwnerReviewCommit commit)
    {
        // 02. 动态回执只能匹配这次已冻结的审核预览。
        if ((HasDynamicMotion || HasResearchGuidance) && (Preview is null || commit.GoalId != Proposal.GoalId
            || commit.SubjectKey != Proposal.SubjectKey || commit.ReviewActorId != Proposal.ReviewActorId
            || commit.ProposalDigest != Proposal.ProposalDigest
            || commit.SourceRevisionDigest != Preview.SourceRevisionDigest
            || commit.ReviewDigest != Preview.ReviewDigest || commit.PreviewDigest != Preview.PreviewDigest
            || commit.StoryPolicyOptIn != SelectedPolicy
            || commit.ConfirmedGuidanceDigest != SelectedGuidanceDigest))
        {
            throw new OwnerReviewException(OwnerReviewFailureKind.Conflict, 409, "OWNER_REVIEW_COMMIT_MISMATCH");
        }
        Committed = commit;
    }

    /// <summary>After any 409 the old Core preview, consent and replay key are invalid.</summary>
    public void DiscardPreviewAfterConflict() => InvalidatePreview();

    private void InvalidatePreview()
    {
        Preview = null;
        _previewedFingerprint = null;
        IdempotencyKey = null;
        OwnerExplicitlyConfirmed = false;
    }

    private string Fingerprint()
    {
        var text = string.Join(
            "\n",
            _fields.Values.Select(f => $"{f.Proposal.FieldPath}\u001f{f.Decision}\u001f{f.CorrectedText}"))
            + "\u001fpolicy=" + SelectedPolicy + "\u001fmotion=" + DynamicMotionDigest
            + "\u001fguidance=" + SelectedGuidanceDigest;
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// 更正值按冻结字段合同类型发送：首次 UNKNOWN 时也能正确提交列表。
    /// Core 对类型和证据绑定拥有最终裁决权。
    /// </summary>
    private static JsonElement ToJson(string text, string fieldPath)
    {
        // Do not use a proposed value's type: all FIRST-TIME Core fields can be UNKNOWN.
        var isList = fieldPath is "subject_lock.distinguishing_marks"
            or "scene_lock.temporary_accessories"
            or "camera_lock.allowed_framings"
            or "allowed_events";
        object payload = isList
            ? text.Split(SplitChars, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : text.Trim();
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        return document.RootElement.Clone();
    }
}
