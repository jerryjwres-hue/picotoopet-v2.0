using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.ViewModels;
using PicotooPet.Desktop.Views;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Test-first native hosted proof. All fixtures are invented text/bytes; no real media or execution.
internal static class LocalEditorialProjectWorklistSmokeTests
{
    private static readonly int[] NativeRaster = [320, 640];
    private static readonly int[] DeliveryRaster = [640, 1280];
    private const string SpanPlanState = "PREPRODUCTION_ONLY. Frame-budget EDL, not actual renders, not a locked film.";
    private const string BudgetPlanState = "ORIGINAL_PREPRODUCTION_NOT_RENDERED";
    private const string RangeConvention = "zero-based half-open 24fps integer frames, retime to real selected actions not artificial pads";

    private static object? Get(object obj, string property) =>
        (obj.GetType().GetProperty(property) ??
         throw new InvalidOperationException("Missing worklist property: " + property)).GetValue(obj);
    private static T Field<T>(object obj, string property) => (T)(Get(obj, property)
        ?? throw new InvalidOperationException("Missing worklist value: " + property));
    private static object[] Rows(object obj) => ((System.Collections.IEnumerable)Field<object>(obj, "Rows")).Cast<object>().ToArray();
    private static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    private static void Write(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value));
    private static void Reject(Action action, string scenario)
    {
        try { action(); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException) { return; }
        catch (TargetInvocationException e) when (e.InnerException is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException) { return; }
        throw new InvalidOperationException("LOCAL_EDITORIAL_PROJECT_UNEXPECTED_ACCEPTANCE: " + scenario);
    }

    private static JsonObject Plan(int count, bool rich = false, bool budget = false)
    {
        var cuts = new JsonArray();
        int offset = 0;
        for (var i = 0; i < count; i++)
        {
            // Deliberately not a reproduction of any private EDL. Several durations, including a prop insert.
            int frames = (budget ? 39 : count > 14 ? 47 : 79) + i % 4 * 7;
            int sourceFrames = frames > 97 ? 121 : frames > 49 ? 97 : 49;
            if ((rich || budget) && i == 0) sourceFrames = 65;
            var row = new JsonObject { ["id"] = $"Q{i + 1:D2}" };
            if (budget)
            {
                row["editorial_budget_frames"] = frames;
                row["raw_candidate_frames"] = sourceFrames;
                row["action"] = i == 1 ? "Empty room insert, no actors" : "Original action";
                row["camera"] = "Wide";
                row["creative_status"] = "not_started";
                row["observed_range"] = null;
                row["source"] = null;
                row["space"] = "Interior";
                row["acceptance"] = "Keep continuity";
                row["sound"] = "Existing sound only if supplied";
            }
            else
            {
                row["timeline_in"] = offset;
                row["timeline_out"] = offset + frames;
                row["frames"] = frames;
                row["purpose"] = i == 1 ? "Empty room insert, no actors" : "Original action";
                if (rich)
                {
                    row["acceptance"] = "Keep continuity";
                    row["anchor_prompt"] = "Invented guide description";
                    row["camera"] = "Wide";
                    row["expedient_recovery"] = "No synthetic padding";
                    row["motion_prompt"] = "Original motion";
                    row["sound"] = "Silence";
                    row["start_state"] = "Initial pose";
                    row["planned_source"] = new JsonObject
                    {
                        ["actual_source"] = null, ["approval"] = "PLANNED_ONLY",
                        ["audio_wav"] = i == 0 ? JsonValue.Create(@"Z:\unavailable\opaque.wav") : null,
                        ["edit_in"] = 0, ["edit_out"] = frames, ["input_anchor"] = @"Z:\unavailable\opaque.png",
                        ["mode"] = i == 0 ? "A2V" : "I2V", ["request_frames"] = sourceFrames
                    };
                }
            }
            cuts.Add(row);
            offset += frames;
        }
        var plan = new JsonObject { ["title"] = "Synthetic worklist", ["episode"] = 91, ["fps"] = 24, ["cuts"] = cuts };
        if (budget)
        {
            int candidateFrames = cuts.Sum(c => (int)c!["raw_candidate_frames"]!);
            plan["budget_s"] = (double)offset / 24;
            plan["goal"] = "Invented story";
            plan["original_candidate_frames"] = candidateFrames;
            plan["original_candidate_s"] = (double)candidateFrames / 24;
            plan["plan_frames"] = offset;
            plan["series"] = "Synthetic";
            plan["state"] = BudgetPlanState;
        }
        else
        {
            plan["total_frames"] = offset;
            if (rich)
            {
                plan["delivery"] = "Portrait";
                plan["duration_seconds"] = (double)offset / 24;
                plan["range_convention"] = RangeConvention;
                plan["series"] = "Synthetic";
                plan["state"] = SpanPlanState;
            }
        }
        return plan;
    }

    // Existing historical repaired-cut reader family, synthetic arbitrary bytes only; not a decodable movie.
    private static string CutReceipt(string root, string name, (string Id, int Length)[] cuts, int fps = 24)
    {
        string folder = Path.Combine(root, name);
        Directory.CreateDirectory(folder);
        string Bytes(string leaf, string content)
        {
            var path = Path.Combine(folder, leaf);
            File.WriteAllText(path, content);
            return path;
        }
        var native = Bytes("native.mkv", "synthetic native bytes");
        var preview = Bytes("preview.mp4", "synthetic preview bytes");
        var receipt = Path.Combine(folder, "native-receipt.json");
        var ledger = new List<object>();
        int offset = 0;
        foreach (var (id, length) in cuts)
        {
            var clip = Bytes(id + ".mp4", "synthetic selected bytes " + id);
            int[] span = [offset, offset + length];
            ledger.Add(new { id, path = clip, sha256 = Hash(clip), timeline = span, frames = length,
                source = new { provenance = "opaque synthetic history" } });
            offset += length;
        }
        Write(receipt, new
        {
            native_file = native, native_sha256 = Hash(native), frames = offset, seconds = (double)offset / fps, fps,
            native_raster = NativeRaster, old_master_sha256 = Hash(preview),
            all_decoded_picture_matches_selected_sources = true, original_mix_pcm_all_identical = true,
            decoded_picture_sha256 = Hash(native), pcm_sha256 = Hash(preview), ledger,
            changed_footage = "Synthetic fixture", status = "private actual R2; final independent QA required"
        });
        Write(Path.Combine(folder, "preview-receipt.json"), new
        {
            file = preview, sha256 = Hash(preview), bytes = new FileInfo(preview).Length,
            duration = (double)offset / fps, frames = offset, fps, native_raster = NativeRaster,
            delivery_raster = DeliveryRaster, subtitle_ass_sha256 = Hash(preview), caption_cues = 0,
            native_sha256 = Hash(native), source_audio = "Synthetic declaration only",
            status = "private, final independent QA pending"
        });
        return receipt;
    }

    private static object Read(MethodInfo reader, string root, string plan, string? cut = null,
        CancellationToken ct = default)
    {
        var task = (Task)(reader.Invoke(null, [root, plan, cut, ct])
            ?? throw new InvalidOperationException("Missing reader task"));
        task.GetAwaiter().GetResult();
        return Field<object>(task, "Result");
    }

    private static void CheckPlan(object model, string file, JsonObject json, int count, bool knownSourceFrames, bool budget)
    {
        var rows = Rows(model);
        SmokeAssert.Equal(count, rows.Length, "All authored shots preserved");
        SmokeAssert.Equal(24, Field<int>(model, "Fps"), "Planned FPS");
        SmokeAssert.Equal((int)json[budget ? "plan_frames" : "total_frames"]!, Field<int>(model, "PlannedFrames"), "Exact authored frame coverage");
        SmokeAssert.Equal(Hash(file), Field<string>(model, "PlanSha256"), "Measured plan digest");
        SmokeAssert.Equal("Synthetic worklist", Field<string>(model, "Title"), "Authored title");
        SmokeAssert.Equal("NONE", Field<string>(model, "Authority"), "Draft creates no authority");
        SmokeAssert.True(!Field<bool>(model, "CanQueue") && !Field<bool>(model, "CanPublish"), "Draft cannot queue or publish");
        SmokeAssert.Equal(0, Field<int>(model, "MatchedFrames"), "No receipt means no selected coverage");
        SmokeAssert.True(Get(model, "ReceiptSha256") is null, "No fabricated receipt identity");
        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            var row = rows[i];
            int planned = (int)json["cuts"]![i]![budget ? "editorial_budget_frames" : "frames"]!;
            SmokeAssert.Equal($"Q{i + 1:D2}", Field<string>(row, "ShotId"), "Stable shot ID");
            SmokeAssert.Equal(offset, Field<int>(row, "StartFrame"), "Exact start");
            offset += planned;
            SmokeAssert.Equal(offset, Field<int>(row, "EndFrame"), "Exact end");
            SmokeAssert.Equal("Planned", Field<string>(row, "State"), "No receipt classified as planned only");
            if (knownSourceFrames)
            {
                var source = budget ? (int)json["cuts"]![i]!["raw_candidate_frames"]!
                    : (int)json["cuts"]![i]!["planned_source"]!["request_frames"]!;
                SmokeAssert.Equal(source, Field<int>(row, "SourceRenderFrames"), "Render budget distinct from cut duration");
            }
            else SmokeAssert.True(Get(row, "SourceRenderFrames") is null, "Missing source duration remains unknown");
        }
        SmokeAssert.Equal("Empty room insert, no actors", Field<string>(rows[1], "Purpose"), "No pet in every-shot requirement");
        SmokeAssert.True(!JsonSerializer.Serialize(model).Contains("unavailable", StringComparison.OrdinalIgnoreCase),
            "Opaque planned-source path not exposed");
    }

    private static void CheckPlannedPacing()
    {
        // 60, 61 and 24 planned frames. The source budgets and shorter receipt must not affect pacing.
        LocalEditorialWorklistRow[] rows =
        [
            new("Q01", 0, 60, "Opening", null, 97, "Planned"),
            new("Q02", 60, 121, "Action", null, 97, "RangeMismatch", "clip", 0, 48),
            new("Q03", 121, 145, "Insert", null, 49, "Planned"),
        ];
        var plan = new LocalEditorialProjectWorklist("Synthetic", 24, 145, "plan", "ExplicitSpans",
            rows, "receipt", null, 0, 0, DateTimeOffset.UnixEpoch);
        var summary = plan.Summary;
        SmokeAssert.True(summary.Contains("平均镜长 2.014 秒", StringComparison.Ordinal),
            "Average uses exact planned frames before rounding");
        SmokeAssert.True(summary.Contains("1 镜超过 2.5 秒（33.3%）", StringComparison.Ordinal),
            "Only the 61-frame shot exceeds 2.5 seconds at 24 fps");

        var budget = plan with { PlanFormat = "BudgetSpans", PlannedFrames = 60, Rows = [rows[0]], ReceiptSha256 = null };
        SmokeAssert.True(budget.Summary.Contains("0 镜超过 2.5 秒（0.0%）", StringComparison.Ordinal),
            "A single shot at the threshold is not long, even with a larger source budget");
    }

    private static void CheckPlannedCameraLabels()
    {
        LocalEditorialProjectWorklist Plan(string?[] cameras)
        {
            var rows = cameras.Select((camera, i) => new LocalEditorialWorklistRow(
                $"Q{i + 1:D2}", i * 24, (i + 1) * 24, "Wide, medium, close-up in narrative text",
                camera, 97, "RangeMismatch", "clip", 0, 12)).ToArray();
            return new LocalEditorialProjectWorklist("Synthetic", 24, rows.Length * 24, "plan",
                "ExplicitSpans", rows, "receipt", null, 0, 0, DateTimeOffset.UnixEpoch);
        }

        const string prefix = "计划景别标签（非实际画面核验） · ";
        var mixed = Plan(["  Wide ", "Wide shot", "LONG SHOT", "远景", "全景",
            "Medium", "mEDium shot", "中景", "CLOSE-UP", "close up", "closeup", "近景", "特写",
            "Wide low tracking view", "Not a close-up", null, "   "]).Summary;
        SmokeAssert.True(mixed.Contains(prefix + "远/全景 5 · 中景 3 · 近景/特写 5 · 其他/未识别 2 · 未标注 2",
            StringComparison.Ordinal), "PLANNED_CAMERA_COVERAGE_RED: counts only explicit whole camera labels");
        SmokeAssert.True(!mixed.Contains("未见明确标签：", StringComparison.Ordinal),
            "No label gap when all three groups are explicitly represented");

        var sparse = Plan(["Wide shot", "Medium-profile pan", "Close-up then medium", null]).Summary;
        SmokeAssert.True(sparse.Contains(prefix + "远/全景 1 · 中景 0 · 近景/特写 0 · 其他/未识别 2 · 未标注 1" +
            " · 未见明确标签：中景、近景/特写", StringComparison.Ordinal),
            "Free descriptions and narrative purpose cannot establish camera-label coverage");

        var unlabelled = Plan([null, null]).Summary;
        SmokeAssert.True(unlabelled.Contains(prefix + "远/全景 0 · 中景 0 · 近景/特写 0 · 其他/未识别 0 · 未标注 2" +
            " · 未见明确标签：远/全景、中景、近景/特写", StringComparison.Ordinal),
            "Simple plans without camera metadata report unlabelled, not inferred visual gaps");
    }

    private static void CheckSelectedReceiptCoverage()
    {
        string digest = new('a', 64);
        LocalEditorialWorklistRow[] rows =
        [
            // Deliberately inconsistent display state labels: coverage comes from the actual row fields.
            new("Q01", 0, 24, "Opening", null, 97, "Planned", digest, 0, 24),
            new("Q02", 24, 48, "Shifted", null, 97, "ReceiptRangeMatches", digest, 25, 49),
            new("Q03", 48, 72, "Unmatched", null, 97, "ReceiptRangeMatches"),
            new("Q04", 72, 96, "Partial", null, 97, "ReceiptRangeMatches", digest, 72, null),
            new("Q05", 96, 120, "Malformed", null, 97, "ReceiptRangeMatches", "not-a-digest", 96, 120),
            new("Q06", 120, 144, "Invalid range", null, 97, "ReceiptRangeMatches", digest, 120, 119),
            new("Q07", 144, 168, "Ending", null, 97, "RangeMismatch", digest, 144, 168),
        ];
        var plan = new LocalEditorialProjectWorklist("Synthetic", 24, 168, digest, "ExplicitSpans",
            rows, digest, null, 48, 2, DateTimeOffset.UnixEpoch);
        const string prefix = "计划/回执核对（不判断实际播放/成片） · ";
        var selected = plan.Summary;
        SmokeAssert.True(selected.Contains(prefix + "计划 7 镜 · 回执坐标吻合 2 · 回执区间不同 1" +
            " · 本次回执无对应证据 1 · 回执证据不完整 3 · 待核对 5 镜：Q02、Q03、Q04、Q05、Q06",
            StringComparison.Ordinal), "PLAN_RECEIPT_COVERAGE_RED: distinguish actual compared fields from row status labels");

        var unselected = (plan with { ReceiptSha256 = null }).Summary;
        SmokeAssert.True(unselected.Contains(prefix + "计划 7 镜 · 未选择对照回执，7 镜未核对",
            StringComparison.Ordinal) && !unselected.Contains("回执坐标吻合 2", StringComparison.Ordinal),
            "Without a selected receipt, no corresponding media is inferred from row fields or labels");
        var unknownReceipt = (plan with { ReceiptSha256 = "unknown" }).Summary;
        SmokeAssert.True(unknownReceipt.Contains(prefix + "计划 7 镜 · 对照回执信息不完整，7 镜未核对",
            StringComparison.Ordinal), "Incomplete receipt metadata remains unknown");

        var complete = (plan with { Rows = [rows[0]], PlannedFrames = 24, MatchedFrames = 24 }).Summary;
        SmokeAssert.True(complete.Contains(prefix + "计划 1 镜 · 回执坐标吻合 1 · 回执区间不同 0" +
            " · 本次回执无对应证据 0 · 回执证据不完整 0 · 待核对 0 镜", StringComparison.Ordinal),
            "Matching coordinates are counted without asserting playback, completion, or production readiness");

        LocalEditorialWorklistRow[] many = Enumerable.Range(1, 9)
            .Select(i => new LocalEditorialWorklistRow($"Q{i:D2}", (i - 1) * 24, i * 24, "Planned", null, 97, "Planned"))
            .ToArray();
        var longList = (plan with { Rows = many, PlannedFrames = 216, MatchedFrames = 0 }).Summary;
        SmokeAssert.True(longList.Contains("本次回执无对应证据 9 · 回执证据不完整 0" +
            " · 待核对 9 镜：Q01、Q02、Q03、Q04、Q05、Q06（另 3 镜）", StringComparison.Ordinal),
            "Show bounded pending shot IDs in authored order without hiding the total");
    }

    internal static void RunPlanSummaryOnly()
    {
        CheckPlannedPacing();
        CheckPlannedCameraLabels();
        CheckSelectedReceiptCoverage();
    }

    internal static void Run()
    {
        RunPlanSummaryOnly();
        var project = Path.Combine(Path.GetTempPath(), "PicotooWorklistSmoke-" + Guid.NewGuid().ToString("N"));
        var outside = project + "-outside";
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(outside);
        try
        {
            var planFile = Path.Combine(project, "authored-plan.json");
            var simple = Plan(13);
            Write(planFile, simple);
            // Exact RED: valid authored synthetic fixture exists and baseline lacks the intended real reader.
            var reader = typeof(LocalEditorialReviewReader).GetMethod("ReadProjectWorklistAsync",
                BindingFlags.Public | BindingFlags.Static)
                ?? throw new InvalidOperationException("LOCAL_EDITORIAL_PROJECT_WORKLIST_RED: reader absent");
            CheckPlan(Read(reader, project, planFile), planFile, simple, 13, false, false);
            var rich = Plan(19, rich: true);
            Write(planFile, rich);
            CheckPlan(Read(reader, project, planFile), planFile, rich, 19, true, false);
            var budget = Plan(28, budget: true);
            Write(planFile, budget);
            CheckPlan(Read(reader, project, planFile), planFile, budget, 28, true, true);

            void MutateAndReject(JsonObject valid, Action<JsonObject> mutate, string scenario)
            {
                var changed = (JsonObject)valid.DeepClone();
                mutate(changed);
                Write(planFile, changed);
                Reject(() => Read(reader, project, planFile), scenario);
            }
            MutateAndReject(simple, j => j["cuts"]![1]!["id"] = "q01", "duplicate ID alias");
            MutateAndReject(simple, j => j["cuts"]![1]!["timeline_in"] = 0, "gap/overlap");
            MutateAndReject(simple, j => j["cuts"]![1]!["frames"] = -12, "negative frame count");
            MutateAndReject(simple, j => j["cuts"]![1]!["timeline_out"] = 2147483647, "out-of-bound frame");
            MutateAndReject(simple, j => j["cuts"]![0]!["frames"] = "79", "wrong numeric kind");
            MutateAndReject(simple, j => j["fps"] = 30, "unsupported fps");
            MutateAndReject(simple, j => j["total_frames"] = 10000, "declared total mismatch");
            MutateAndReject(simple, j => j["approved"] = true, "formal authority field forbidden");
            MutateAndReject(simple, j => j["cuts"]![0]!["unknown"] = "x", "unknown row field");
            MutateAndReject(simple, j => j["cuts"] = new JsonArray(), "empty worklist");
            MutateAndReject(rich, j => j["cuts"]![0]!["planned_source"]!["approval"] = "APPROVED", "draft cannot claim approval");
            MutateAndReject(rich, j => j["cuts"]![0]!["planned_source"]!["gpu_authorized"] = true, "nested authority injection");
            MutateAndReject(rich, j => j["cuts"]![0]!["planned_source"]!["actual_source"] = "not a planned hint", "not a draft");
            MutateAndReject(rich, j => j["cuts"]![0]!["planned_source"]!["audio_wav"] = null, "declared A2V mode missing source hint");
            MutateAndReject(rich, j => j["cuts"]![0]!["planned_source"]!["edit_out"] = 100, "declared cut outside source budget");
            MutateAndReject(budget, j => j["original_candidate_frames"] = 123, "source frame total mismatch");
            MutateAndReject(budget, j => j["plan_frames"] = 10, "budget coverage mismatch");
            MutateAndReject(budget, j => j["cuts"]![0]!["source"] = "runtime source", "not a draft");
            MutateAndReject(budget, j => j["total_frames"] = 100, "hybrid profile");
            var duplicate = simple.ToJsonString();
            File.WriteAllText(planFile, duplicate.Insert(duplicate.LastIndexOf('}'), ",\"fps\":24"));
            Reject(() => Read(reader, project, planFile), "duplicate JSON key");
            Write(planFile, Plan(101));
            Reject(() => Read(reader, project, planFile), "too many shots");
            // Valid JSON plus trailing whitespace proves the byte cap independently of parser validity.
            File.WriteAllText(planFile, simple.ToJsonString() + new string(' ', (1024 * 1024) + 1));
            try
            {
                _ = Read(reader, project, planFile);
                throw new InvalidOperationException("Oversized valid draft falsely accepted");
            }
            catch (InvalidDataException error) when (error.Message == "LOCAL_EDITORIAL_READ_LIMIT") { }
            Write(planFile, simple);
            var outsidePlan = Path.Combine(outside, "same-plan.json");
            Write(outsidePlan, simple);
            Reject(() => Read(reader, project, outsidePlan), "different root");
            var linked = Path.Combine(project, "linked-plan.json");
            File.CreateSymbolicLink(linked, outsidePlan);
            Reject(() => Read(reader, project, linked), "linked plan rejected");
            File.Delete(linked);
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try
                {
                    _ = Read(reader, project, planFile, ct: cancelled.Token);
                    throw new InvalidOperationException("Cancellation falsely produced a worklist");
                }
                catch (OperationCanceledException) { }
            }

            // First exact row matches, second same ID shifted range, third different ID, remaining rows unlinked.
            (string Id, int Length)[] cutSpans = [("Q01", 79), ("Q02", 87), ("Q99", 33)];
            string cut = CutReceipt(project, "comparison", cutSpans);
            var compared = Read(reader, project, planFile, cut);
            var comparedRows = Rows(compared);
            SmokeAssert.Equal(Hash(cut), Field<string>(compared, "ReceiptSha256"), "Fresh exact compared receipt digest");
            SmokeAssert.Equal("ReceiptRangeMatches", Field<string>(comparedRows[0], "State"), "Exact receipt row match");
            SmokeAssert.Equal(79, Field<int>(compared, "MatchedFrames"), "Only exact coordinate match contributes");
            SmokeAssert.Equal(Hash(Path.Combine(project, "comparison", "Q01.mp4")),
                Field<string>(comparedRows[0], "ReceiptSourceSha256"), "Exact actual selected clip digest");
            SmokeAssert.True(Get(comparedRows[2], "ReceiptSourceSha256") is null, "Unmatched plan row receives no unrelated source digest");
            SmokeAssert.Equal("RangeMismatch", Field<string>(comparedRows[1], "State"), "Same ID not enough");
            SmokeAssert.Equal("Planned", Field<string>(comparedRows[2], "State"), "Different ID not auto-assigned");
            SmokeAssert.Equal(1, Field<int>(compared, "UnmatchedReceiptRows"), "Actual unmatched receipt row explicitly reported");
            SmokeAssert.Equal(166, Field<int>(comparedRows[1], "ReceiptEndFrame"), "Actual receipt span retained");
            SmokeAssert.True(!Field<bool>(compared, "CanQueue") && !Field<bool>(compared, "CanPublish"), "Matching receipt still no authority");
            (string Id, int Length)[] shiftedSpans = [("Q01", 80), ("Q02", 86)];
            var shifted = Read(reader, project, planFile, CutReceipt(project, "shifted", shiftedSpans));
            SmokeAssert.Equal("RangeMismatch", Field<string>(Rows(shifted)[1], "State"),
                "Equal selected length but shifted start/end does not match");
            SmokeAssert.Equal(0, Field<int>(shifted, "MatchedFrames"), "No shifted receipt coverage");
            (string Id, int Length)[] caseSpans = [("q01", 79), ("Q02", 86)];
            var caseDifferent = Read(reader, project, planFile, CutReceipt(project, "case-different", caseSpans));
            SmokeAssert.Equal("Planned", Field<string>(Rows(caseDifferent)[0], "State"), "Stable receipt IDs compare ordinally");
            SmokeAssert.Equal(86, Field<int>(caseDifferent, "MatchedFrames"), "Exact second ID and coordinates count only");
            SmokeAssert.Equal(1, Field<int>(caseDifferent, "UnmatchedReceiptRows"), "Case-different receipt remains unmatched");
            SmokeAssert.True(Field<string>(shifted, "ReceiptSha256") != Field<string>(compared, "ReceiptSha256"),
                "Different receipt cannot retain prior receipt identity");
            var titleEdit = (JsonObject)simple.DeepClone();
            titleEdit["title"] = "Revised synthetic worklist";
            Write(planFile, titleEdit);
            var revised = Read(reader, project, planFile);
            SmokeAssert.Equal("Revised synthetic worklist", Field<string>(revised, "Title"), "Fresh authored revision");
            SmokeAssert.Equal(Hash(planFile), Field<string>(revised, "PlanSha256"), "Fresh plan bytes");
            SmokeAssert.True(Field<string>(revised, "PlanSha256") != Field<string>(compared, "PlanSha256") &&
                Get(revised, "ReceiptSha256") is null, "Changing plan and dropping receipt cannot retain prior evidence");
            Write(planFile, simple);
            var foreignCut = CutReceipt(outside, "comparison", cutSpans);
            Reject(() => Read(reader, project, planFile, foreignCut), "outside cut receipt");
            var wrongFps = CutReceipt(project, "wrong-fps", cutSpans, 25);
            Reject(() => Read(reader, project, planFile, wrongFps), "different receipt FPS");
            var clip = Path.Combine(project, "comparison", "Q01.mp4");
            var original = File.ReadAllText(clip);
            File.WriteAllText(clip, "tampered");
            Reject(() => Read(reader, project, planFile, cut), "changed bytes in comparison receipt");
            File.WriteAllText(clip, original);
            SmokeAssert.Equal(simple.ToJsonString(), JsonNode.Parse(File.ReadAllText(planFile))!.ToJsonString(),
                "Reader never rewrites source plan");
            RunUi(project, planFile, cut, outsidePlan);
        }
        finally
        {
            Directory.Delete(project, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    private static void Finish(Task task)
    {
        if (!task.IsCompleted)
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var frame = new DispatcherFrame();
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
        }
        task.GetAwaiter().GetResult();
    }

    private static T? FindVisual<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            if (FindVisual<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private static void CheckReadableLayout(DataGrid table, Action idle)
    {
        table.UpdateLayout();
        table.ScrollIntoView(table.Items[0], table.Columns[4]);
        idle();
        table.UpdateLayout();
        // Test measured native WPF layout, not merely the XAML attribute or the source strings.
        Console.WriteLine(FormattableString.Invariant($"LOCAL_EDITORIAL_PROJECT_WORKLIST_LAYOUT_MEASURED: view={table.ActualWidth:F1} purpose={table.Columns[4].ActualWidth:F1} camera={table.Columns[5].ActualWidth:F1}"));
        SmokeAssert.True(table.Columns[4].ActualWidth >= 180 && table.Columns[5].ActualWidth >= 150,
            "LOCAL_EDITORIAL_PROJECT_WORKLIST_LAYOUT_RED: readable columns");
        var row = table.ItemContainerGenerator.ContainerFromIndex(0) as DataGridRow
            ?? throw new InvalidOperationException("LOCAL_EDITORIAL_PROJECT_WORKLIST_LAYOUT_ROW_MISSING");
        SmokeAssert.True(row.ActualHeight > 0 && row.ActualHeight <= 150,
            "LOCAL_EDITORIAL_PROJECT_WORKLIST_LAYOUT_ROW_WRAP");
        var scroll = FindVisual<ScrollViewer>(table)
            ?? throw new InvalidOperationException("LOCAL_EDITORIAL_PROJECT_WORKLIST_LAYOUT_SCROLL_MISSING");
        SmokeAssert.True(scroll.ComputedHorizontalScrollBarVisibility == Visibility.Visible && scroll.ScrollableWidth > 0,
            "LOCAL_EDITORIAL_PROJECT_WORKLIST_LAYOUT_SCROLL_HIDDEN");
        scroll.ScrollToRightEnd();
        idle();
        SmokeAssert.True(scroll.HorizontalOffset > 0, "LOCAL_EDITORIAL_PROJECT_WORKLIST_LAYOUT_SCROLL_INERT");
        scroll.ScrollToHome();
        idle();
    }
    private static void RunUi(string root, string plan, string cut, string outsidePlan)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                SmokeAssert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState(), "Actual WPF STA");
                var factory = typeof(LocalEditorialReviewViewModel).GetMethod("CreateOfflinePlayback",
                    BindingFlags.Static | BindingFlags.NonPublic) ?? throw new InvalidOperationException("Existing offline model absent");
                var offline = (LocalEditorialReviewViewModel)factory.Invoke(null, null)!;
                var production = new LocalEditorialReviewViewModel();
                var load = typeof(LocalEditorialReviewViewModel).GetMethod("LoadProjectWorklistAsync",
                    BindingFlags.Instance | BindingFlags.Public) ?? throw new InvalidOperationException("LOCAL_EDITORIAL_PROJECT_WORKLIST_UI_RED: worklist load absent");
                var panel = new LocalEditorialReviewPanel { Margin = new Thickness(16) };
                var body = (FrameworkElement?)panel.FindName("ProjectWorklistControls")
                    ?? throw new InvalidOperationException("Missing actual worklist controls");
                var table = (DataGrid?)panel.FindName("ProjectWorklistRows")
                    ?? throw new InvalidOperationException("Missing actual worklist table");
                SmokeAssert.True(body.Visibility == Visibility.Collapsed && !body.IsEnabled, "Unbound panel fails closed");
                SmokeAssert.True(table.IsReadOnly && !table.CanUserAddRows && !table.CanUserDeleteRows &&
                    !table.CanUserSortColumns && table.ClipboardCopyMode == DataGridClipboardCopyMode.None,
                    "Actual worklist is read-only, authored order preserved, and no new clipboard action");
                var window = new Window
                {
                    Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                    ShowActivated = false, ShowInTaskbar = false, Width = 640, Height = 480
                };
                void Idle() => Finish(Dispatcher.CurrentDispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle).Task);
                void Load(LocalEditorialReviewViewModel vm, string input, string? receipt) =>
                    Finish((Task)load.Invoke(vm, [root, input, receipt])!);
                try
                {
                    window.Show();
                    ((Expander)panel.Content).IsExpanded = true;
                    Idle();
                    panel.DataContext = production;
                    Idle();
                    SmokeAssert.True(body.Visibility == Visibility.Collapsed && !body.IsEnabled, "Production panel unchanged");
                    Load(production, plan, cut);
                    SmokeAssert.True(Get(production, "CurrentWorklist") is null, "Programmatic production worklist is inert");
                    panel.DataContext = offline;
                    Idle();
                    SmokeAssert.True(body.Visibility == Visibility.Visible && body.IsEnabled, "Actual offline worklist only");
                    Load(offline, plan, cut);
                    Idle();
                    var current = Field<object>(offline, "CurrentWorklist");
                    SmokeAssert.Equal(13, Rows(current).Length, "Actual offline model reads all planned rows");
                    SmokeAssert.Equal(13, table.Items.Count, "Actual WPF data binding displays all planned rows");
                    SmokeAssert.True(offline.Current is null && !offline.CanPlay, "Worklist comparison never enables player");
                    Load(offline, outsidePlan, null);
                    Idle();
                    SmokeAssert.True(Get(offline, "CurrentWorklist") is null && table.Items.Count == 0, "Invalid selection clears old plan");
                    Load(offline, plan, null);
                    Idle();
                    SmokeAssert.Equal(13, table.Items.Count, "Reselection works");
                    // Real 1040x720 default offline host geometry; no screenshot, media or private EDL fixture.
                    var layoutPlan = Path.Combine(root, "layout-synthetic.json");
                    var layout = Plan(28, budget: true);
                    layout["cuts"]![0]!["action"] = "A courier places a small parcel beside a tall lamp, steps back, and checks the doorway.";
                    layout["cuts"]![0]!["camera"] = "Low three-quarter tracking view; foreground object, side light and a gentle reveal.";
                    Write(layoutPlan, layout);
                    window.Width = 1040;
                    window.Height = 720;
                    Load(offline, layoutPlan, null);
                    Idle();
                    SmokeAssert.Equal(28, table.Items.Count, "Actual longer plan WPF binding");
                    CheckReadableLayout(table, Idle);
                    window.Width = 680;
                    Idle();
                    CheckReadableLayout(table, Idle);
                    panel.DataContext = new object();
                    Idle();
                    SmokeAssert.True(Get(offline, "CurrentWorklist") is null && body.Visibility == Visibility.Collapsed && !body.IsEnabled,
                        "Unbind clears plan and immediately hides controls");
                }
                finally { panel.DataContext = null; window.Close(); }
            }
            catch (Exception error) { failure = error; }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        }) { IsBackground = true, Name = "Local editorial project worklist smoke STA" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(120)))
            throw new TimeoutException("Offline project worklist STA test did not complete");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
