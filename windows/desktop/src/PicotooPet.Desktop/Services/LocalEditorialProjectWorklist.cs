using System.Globalization;
using System.IO;
using System.Text.Json;

namespace PicotooPet.Desktop.Services;

/// <summary>Transient local authoring metadata; never a Core plan, execution request, or approval.</summary>
public sealed record LocalEditorialWorklistRow(
    string ShotId, int StartFrame, int EndFrame, string Purpose, string? Camera,
    int? SourceRenderFrames, string State, string? ReceiptSourceSha256 = null,
    int? ReceiptStartFrame = null, int? ReceiptEndFrame = null)
{
    public int PlannedFrames => EndFrame - StartFrame;
    public string StateLabel => State switch
    {
        "ReceiptRangeMatches" => "回执坐标吻合",
        "RangeMismatch" => "回执区间不同，需复核",
        _ => "计划，未匹配回执",
    };
    public string ReceiptRange => ReceiptStartFrame is int start && ReceiptEndFrame is int end
        ? string.Create(CultureInfo.InvariantCulture, $"[{start}, {end})") : "—";
}

/// <summary>Read-only view of an explicitly selected draft, optionally compared to independently selected receipt bytes.</summary>
public sealed record LocalEditorialProjectWorklist(
    string Title, int Fps, int PlannedFrames, string PlanSha256, string PlanFormat,
    IReadOnlyList<LocalEditorialWorklistRow> Rows, string? ReceiptSha256, string? RelatedReceiptSha256,
    int MatchedFrames, int UnmatchedReceiptRows, DateTimeOffset ObservedAtUtc)
{
    public string Authority { get; } = "NONE";
    public bool CanQueue { get; }
    public bool CanPublish { get; }
    public string Summary => string.Create(CultureInfo.InvariantCulture,
        $"{Title} · {Rows.Count} 镜头 · 计划 {PlannedFrames} 帧 / {Fps} fps ({(double)PlannedFrames / Fps:F2}s)") +
        (PlanFormat == "BudgetSpans" ? " · 按原始预算累计区间" : " · 原作区间") +
        (ReceiptSha256 is null ? " · 未选择对照回执" :
        $" · 回执精确坐标匹配 {MatchedFrames} 帧；未对应回执行 {UnmatchedReceiptRows} 条") +
        "\n" + PlannedReceiptCoverage() + "\n" + PlannedPacing() + "\n" + PlannedCameraCoverage();
    public string Detail { get; } = "只读项目计划。源镜头帧数为作者预算，非实测生成。对照回执仅核验独立文件及镜头坐标，" +
        "无计划版本绑定，不代表审片、实际播放、完片、生产或发布批准。";

    private string PlannedReceiptCoverage()
    {
        // The parsed comparison records source digest and range, not playback or completion.
        // Treat absent or incomplete comparison metadata as unknown, never as absent media.
        static bool HasDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

        var prefix = string.Create(CultureInfo.InvariantCulture,
            $"计划/回执核对（不判断实际播放/成片） · 计划 {Rows.Count} 镜");
        if (ReceiptSha256 is null)
            return string.Create(CultureInfo.InvariantCulture, $"{prefix} · 未选择对照回执，{Rows.Count} 镜未核对");
        if (!HasDigest(ReceiptSha256))
            return string.Create(CultureInfo.InvariantCulture, $"{prefix} · 对照回执信息不完整，{Rows.Count} 镜未核对");

        const int maxShown = 6;
        int matched = 0, different = 0, absent = 0, incomplete = 0;
        var pendingIds = new List<string>(maxShown);
        foreach (var row in Rows)
        {
            if (row.ReceiptSourceSha256 is null && row.ReceiptStartFrame is null && row.ReceiptEndFrame is null)
                absent++;
            else if (HasDigest(row.ReceiptSourceSha256) &&
                row.ReceiptStartFrame is int start && row.ReceiptEndFrame is int end && start >= 0 && end > start)
            {
                if (start == row.StartFrame && end == row.EndFrame)
                {
                    matched++;
                    continue;
                }
                different++;
            }
            else
                incomplete++;

            if (pendingIds.Count < maxShown) pendingIds.Add(row.ShotId);
        }

        int pending = different + absent + incomplete;
        string summary = string.Create(CultureInfo.InvariantCulture,
            $"{prefix} · 回执坐标吻合 {matched} · 回执区间不同 {different} · 本次回执无对应证据 {absent} · 回执证据不完整 {incomplete} · 待核对 {pending} 镜");
        if (pending == 0) return summary;
        summary += "：" + string.Join("、", pendingIds);
        return pending == pendingIds.Count ? summary :
            string.Create(CultureInfo.InvariantCulture, $"{summary}（另 {pending - pendingIds.Count} 镜）");
    }

    private string PlannedCameraCoverage()
    {
        int wide = 0, medium = 0, close = 0, unknown = 0, unlabelled = 0;
        foreach (var row in Rows)
        {
            // Camera is free text, not a defined camera enum. Recognize whole, explicit
            // shot-size labels only; neither narrative purpose nor substrings prove coverage.
            switch (row.Camera?.Trim().ToUpperInvariant())
            {
                case null or "":
                    unlabelled++;
                    break;
                case "WIDE" or "WIDE SHOT" or "LONG SHOT" or "远景" or "全景":
                    wide++;
                    break;
                case "MEDIUM" or "MEDIUM SHOT" or "中景":
                    medium++;
                    break;
                case "CLOSE-UP" or "CLOSE UP" or "CLOSEUP" or "近景" or "特写":
                    close++;
                    break;
                default:
                    unknown++;
                    break;
            }
        }

        var missing = new List<string>(3);
        if (wide == 0) missing.Add("远/全景");
        if (medium == 0) missing.Add("中景");
        if (close == 0) missing.Add("近景/特写");
        return string.Create(CultureInfo.InvariantCulture,
            $"计划景别标签（非实际画面核验） · 远/全景 {wide} · 中景 {medium} · 近景/特写 {close} · 其他/未识别 {unknown} · 未标注 {unlabelled}") +
            (missing.Count == 0 ? string.Empty : " · 未见明确标签：" + string.Join("、", missing));
    }

    private string PlannedPacing()
    {
        const double longShotSeconds = 2.5;
        double average = (double)PlannedFrames / Fps / Rows.Count;
        double thresholdFrames = longShotSeconds * Fps;
        int longShots = Rows.Count(row => row.PlannedFrames > thresholdFrames);
        return string.Create(CultureInfo.InvariantCulture,
            $"计划节奏 · 平均镜长 {average:0.00#} 秒 · {longShots} 镜超过 {longShotSeconds} 秒（{100d * longShots / Rows.Count:F1}%）");
    }
}

public static partial class LocalEditorialReviewReader
{
    private enum WorklistProfile { ExplicitSpans, EnrichedSpans, BudgetSpans }

    private static readonly string[] SpanPlanFields = ["title", "episode", "fps", "total_frames", "cuts"];
    private static readonly string[] RichPlanFields = ["title", "episode", "fps", "total_frames", "cuts",
        "delivery", "duration_seconds", "range_convention", "series", "state"];
    private static readonly string[] BudgetPlanFields = ["title", "episode", "fps", "plan_frames", "cuts",
        "budget_s", "goal", "original_candidate_frames", "original_candidate_s", "series", "state"];
    private static readonly string[] SpanShotFields = ["id", "timeline_in", "timeline_out", "frames", "purpose"];
    private static readonly string[] RichShotFields = ["id", "timeline_in", "timeline_out", "frames", "purpose",
        "acceptance", "anchor_prompt", "camera", "expedient_recovery", "motion_prompt", "planned_source", "sound", "start_state"];
    private static readonly string[] BudgetShotFields = ["id", "editorial_budget_frames", "raw_candidate_frames",
        "action", "camera", "creative_status", "observed_range", "source", "space", "acceptance", "sound"];
    private static readonly string[] PlanSourceFields = ["actual_source", "approval", "audio_wav", "edit_in",
        "edit_out", "input_anchor", "mode", "request_frames"];

    private static bool PlanShape(JsonElement obj, IReadOnlyCollection<string> fields) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.EnumerateObject().Count() == fields.Count &&
        obj.EnumerateObject().All(p => fields.Contains(p.Name, StringComparer.Ordinal));

    private static void RequirePlanShape(JsonElement value, IReadOnlyCollection<string> fields) =>
        Require(PlanShape(value, fields), "LOCAL_EDITORIAL_PROJECT_PLAN_SHAPE_UNSUPPORTED");

    private static string PlanText(JsonElement obj, string name, int maximum = 4096)
    {
        var value = obj.GetProperty(name);
        Require(value.ValueKind == JsonValueKind.String, "LOCAL_EDITORIAL_PROJECT_TEXT_INVALID");
        string text = value.GetString()!;
        Require(text.Length <= maximum && !string.IsNullOrWhiteSpace(text) &&
            !text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')),
            "LOCAL_EDITORIAL_PROJECT_TEXT_INVALID");
        return text;
    }

    private static int PlanInt(JsonElement obj, string name, int min, int max)
    {
        var raw = obj.GetProperty(name);
        if (raw.ValueKind != JsonValueKind.Number || !raw.TryGetInt32(out int n) || n < min || n > max)
            throw new InvalidDataException("LOCAL_EDITORIAL_PROJECT_INTEGER_INVALID");
        return n;
    }

    private static void PlanDuration(JsonElement obj, string name, int frames)
    {
        var value = obj.GetProperty(name);
        Require(value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double duration) &&
            double.IsFinite(duration) && duration > 0 && Math.Abs(duration - (double)frames / 24) <= 0.001,
            "LOCAL_EDITORIAL_PROJECT_DURATION_MISMATCH");
    }

    // The exact known producer's preproduction-only hints are NOT file references, recipe imports,
    // authority or measured media. They are type-checked, and the opaque path text is never returned.
    private static int ReadPlannedSource(JsonElement shot, int planned)
    {
        var source = shot.GetProperty("planned_source");
        RequirePlanShape(source, PlanSourceFields);
        Require(source.GetProperty("actual_source").ValueKind == JsonValueKind.Null &&
            PlanText(source, "approval", 32) == "PLANNED_ONLY",
            "LOCAL_EDITORIAL_PROJECT_SOURCE_NOT_DRAFT");
        string mode = PlanText(source, "mode", 16);
        int raw = PlanInt(source, "request_frames", 1, 193);
        Require((mode == "I2V" && (raw is 49 or 97 or 121)) || (mode == "A2V" && raw == 65),
            "LOCAL_EDITORIAL_PROJECT_SOURCE_PROFILE_UNSUPPORTED");
        _ = PlanText(source, "input_anchor");
        if (mode == "A2V") _ = PlanText(source, "audio_wav");
        else Require(source.GetProperty("audio_wav").ValueKind == JsonValueKind.Null,
            "LOCAL_EDITORIAL_PROJECT_SOURCE_PROFILE_UNSUPPORTED");
        int editStart = PlanInt(source, "edit_in", 0, raw - 1);
        int editEnd = PlanInt(source, "edit_out", 1, raw);
        Require(editEnd > editStart && editEnd - editStart == planned,
            "LOCAL_EDITORIAL_PROJECT_DRAFT_EDIT_RANGE_INVALID");
        return raw;
    }

    private static LocalEditorialProjectWorklist ParseWorklist(JsonElement plan, string digest, CancellationToken ct)
    {
        var profile = PlanShape(plan, SpanPlanFields) ? WorklistProfile.ExplicitSpans
            : PlanShape(plan, RichPlanFields) ? WorklistProfile.EnrichedSpans
            : PlanShape(plan, BudgetPlanFields) ? WorklistProfile.BudgetSpans
            : throw new InvalidDataException("LOCAL_EDITORIAL_PROJECT_PLAN_SHAPE_UNSUPPORTED");
        string title = PlanText(plan, "title", 240);
        _ = PlanInt(plan, "episode", 1, 1000000);
        int fps = PlanInt(plan, "fps", 24, 24);
        bool budget = profile == WorklistProfile.BudgetSpans;
        int total = PlanInt(plan, budget ? "plan_frames" : "total_frames", 1, MaxFrames);
        if (profile == WorklistProfile.EnrichedSpans)
        {
            _ = PlanText(plan, "delivery");
            _ = PlanText(plan, "series", 240);
            Require(PlanText(plan, "state") == "PREPRODUCTION_ONLY. Frame-budget EDL, not actual renders, not a locked film." &&
                PlanText(plan, "range_convention") == "zero-based half-open 24fps integer frames, retime to real selected actions not artificial pads",
                "LOCAL_EDITORIAL_PROJECT_PLAN_NOT_DRAFT");
            PlanDuration(plan, "duration_seconds", total);
        }
        else if (budget)
        {
            _ = PlanText(plan, "goal");
            _ = PlanText(plan, "series", 240);
            Require(PlanText(plan, "state") == "ORIGINAL_PREPRODUCTION_NOT_RENDERED",
                "LOCAL_EDITORIAL_PROJECT_PLAN_NOT_DRAFT");
            PlanDuration(plan, "budget_s", total);
        }

        var cuts = plan.GetProperty("cuts");
        Require(cuts.ValueKind == JsonValueKind.Array && cuts.GetArrayLength() is > 0 and <= MaxShots,
            "LOCAL_EDITORIAL_PROJECT_TIMELINE_INVALID");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<LocalEditorialWorklistRow>(cuts.GetArrayLength());
        int last = 0, candidateTotal = 0;
        foreach (var shot in cuts.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            RequirePlanShape(shot, profile switch
            {
                WorklistProfile.ExplicitSpans => SpanShotFields,
                WorklistProfile.EnrichedSpans => RichShotFields,
                WorklistProfile.BudgetSpans => BudgetShotFields,
                _ => throw new InvalidDataException("LOCAL_EDITORIAL_PROJECT_PLAN_SHAPE_UNSUPPORTED"),
            });
            var id = PlanText(shot, "id", 80);
            Require(ShotIdPattern().IsMatch(id) && seen.Add(id), "LOCAL_EDITORIAL_PROJECT_SHOT_ID_INVALID");
            int frames = PlanInt(shot, budget ? "editorial_budget_frames" : "frames", 1, total);
            // The budget format has only authored budgets; cumulative half-open spans are derived.
            int start = budget ? last : PlanInt(shot, "timeline_in", 0, total - 1);
            int end = budget ? checked(last + frames) : PlanInt(shot, "timeline_out", 1, total);
            Require(start == last && end > start && end <= total && end - start == frames,
                "LOCAL_EDITORIAL_PROJECT_TIMELINE_INVALID");
            string purpose = PlanText(shot, budget ? "action" : "purpose", 4096);
            string? camera = null;
            int? sourceFrames = null;
            if (profile == WorklistProfile.EnrichedSpans)
            {
                _ = PlanText(shot, "acceptance");
                _ = PlanText(shot, "anchor_prompt");
                camera = PlanText(shot, "camera");
                _ = PlanText(shot, "expedient_recovery");
                _ = PlanText(shot, "motion_prompt");
                _ = PlanText(shot, "sound");
                _ = PlanText(shot, "start_state");
                sourceFrames = ReadPlannedSource(shot, frames);
            }
            else if (budget)
            {
                _ = PlanText(shot, "acceptance");
                _ = PlanText(shot, "space");
                camera = PlanText(shot, "camera");
                _ = PlanText(shot, "sound");
                Require(PlanText(shot, "creative_status", 32) == "not_started" &&
                    shot.GetProperty("observed_range").ValueKind == JsonValueKind.Null &&
                    shot.GetProperty("source").ValueKind == JsonValueKind.Null,
                    "LOCAL_EDITORIAL_PROJECT_SOURCE_NOT_DRAFT");
                int raw = PlanInt(shot, "raw_candidate_frames", 1, 193);
                Require((raw is 49 or 65 or 97 or 121) && frames <= raw,
                    "LOCAL_EDITORIAL_PROJECT_SOURCE_PROFILE_UNSUPPORTED");
                candidateTotal = checked(candidateTotal + raw);
                sourceFrames = raw;
            }
            rows.Add(new LocalEditorialWorklistRow(id, start, end, purpose, camera, sourceFrames, "Planned"));
            last = end;
        }
        Require(last == total, "LOCAL_EDITORIAL_PROJECT_TIMELINE_LENGTH_INVALID");
        if (budget)
        {
            Require(PlanInt(plan, "original_candidate_frames", 1, MaxShots * 193) == candidateTotal,
                "LOCAL_EDITORIAL_PROJECT_SOURCE_TOTAL_MISMATCH");
            PlanDuration(plan, "original_candidate_s", candidateTotal);
        }
        return new LocalEditorialProjectWorklist(title, fps, total, digest,
            budget ? "BudgetSpans" : "ExplicitSpans", rows.AsReadOnly(), null, null, 0, 0, DateTimeOffset.UtcNow);
    }

    /// <summary>Read explicit local authoring metadata and optionally compare a separately selected existing cut receipt.
    /// No scans, no inferred project approval, no queue, no media playback, and no writes.</summary>
    public static async Task<LocalEditorialProjectWorklist> ReadProjectWorklistAsync(
        string root, string planFile, string? cutReceipt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var project = PinSelectedProject(root);
        return await ReadPinnedProjectWorklistAsync(project, planFile, cutReceipt, ct).ConfigureAwait(false);
    }

    internal static async Task<LocalEditorialProjectWorklist> ReadPinnedProjectWorklistAsync(
        LocalEditorialProjectSelection project, string planFile, string? cutReceipt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = new ReadScope(project);
        var (document, digest) = await scope.ProjectPlanJsonAsync(planFile, ct).ConfigureAwait(false);
        using var plan = document;
        var worklist = ParseWorklist(plan.RootElement, digest, ct);
        if (cutReceipt is not null)
        {
            // Reuse the unchanged receipt family parser and keep both plan and all comparison file
            // leases in the same selected-root read scope to the final recheck.
            var evidence = await ReadCutWithinScopeAsync(project, cutReceipt, scope, ct).ConfigureAwait(false);
            Require(evidence.FpsNumerator == worklist.Fps && evidence.FpsDenominator == 1,
                "LOCAL_EDITORIAL_PROJECT_RECEIPT_RATE_MISMATCH");
            var byId = evidence.Shots.ToDictionary(shot => shot.ShotId, StringComparer.Ordinal);
            int matched = 0;
            var compared = new List<LocalEditorialWorklistRow>(worklist.Rows.Count);
            foreach (var row in worklist.Rows)
            {
                ct.ThrowIfCancellationRequested();
                if (!byId.Remove(row.ShotId, out var actual))
                {
                    compared.Add(row);
                    continue;
                }
                bool matches = actual.StartFrame == row.StartFrame && actual.EndFrame == row.EndFrame;
                if (matches) matched = checked(matched + row.PlannedFrames);
                compared.Add(row with
                {
                    State = matches ? "ReceiptRangeMatches" : "RangeMismatch",
                    ReceiptSourceSha256 = actual.SourceSha256,
                    ReceiptStartFrame = actual.StartFrame,
                    ReceiptEndFrame = actual.EndFrame,
                });
            }
            worklist = worklist with
            {
                Rows = compared.AsReadOnly(), ReceiptSha256 = evidence.ReceiptSha256,
                RelatedReceiptSha256 = evidence.RelatedReceiptSha256, MatchedFrames = matched,
                UnmatchedReceiptRows = byId.Count,
            };
        }
        scope.Recheck(ct);
        ct.ThrowIfCancellationRequested();
        return worklist with { ObservedAtUtc = DateTimeOffset.UtcNow };
    }
}
