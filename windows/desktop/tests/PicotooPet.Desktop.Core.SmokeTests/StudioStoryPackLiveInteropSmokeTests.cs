using System.Text;
using System.Text.Json;
using PicotooPet.Desktop.Core.Networking;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.ViewModels;
using PicotooPet.Desktop.Views;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>仅在 Windows CI 的真实 2.3 Python Core localhost 进程上执行；不涉及用户设备。</summary>
internal static class StudioStoryPackLiveInteropSmokeTests
{
    /// <summary>通过真正的 HTTP/JSON/设备 Bearer 验证 3 镜头 StoryPack；所有生产许可必须保持关闭。</summary>
    public static async Task RunAsync()
    {
        var port = Environment.GetEnvironmentVariable("PICOTOO_TEST_STUDIO_PORT");
        var token = Environment.GetEnvironmentVariable("PICOTOO_TEST_STUDIO_TOKEN");
        if (!int.TryParse(port, out var numericPort) || numericPort is < 1 or > 65535
            || string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("仅允许 CI 提供的本地短期端口和临时 Token。");
        }

        var baseUri = new Uri($"http://127.0.0.1:{numericPort}/", UriKind.Absolute);
        var options = MacCoreClientOptions.CreateDefault(baseUri, token);
        await using var client = MacCoreClient.Create(options);
        var health = await client.GetHealthAsync().ConfigureAwait(false);
        SmokeAssert.Equal("ok", health.Status, "真实 Python Core 未恢复健康");

        var before = await client.GetTasksAsync().ConfigureAwait(false);
        // 真正让 Core 校验用户在 WPF 中可一键载入的剧本，而不是另一份测试专用空剧情。
        var pack = JsonElement.Parse(CreativeIntelligencePanelViewModel.MaotaiDinnerPilotDraft);
        SmokeAssert.Equal(3, pack.GetProperty("shots").GetArrayLength(),
            "UI 试片必须保留完整三镜头故事");
        SmokeAssert.True(
            pack.GetProperty("shots")[1].GetProperty("state_in").GetString()
                == pack.GetProperty("shots")[0].GetProperty("state_out").GetString()
            && pack.GetProperty("shots")[2].GetProperty("state_in").GetString()
                == pack.GetProperty("shots")[1].GetProperty("state_out").GetString(),
            "三镜状态衔接在送往 Mac 之前就必须一致");
        SmokeAssert.True(
            pack.GetProperty("shots")[0].GetProperty("action").GetString()!.Contains("荧绿色", StringComparison.Ordinal)
            && pack.GetProperty("shots")[2].GetProperty("action").GetString()!.Contains("第一口", StringComparison.Ordinal),
            "真正的 P0 剧本应包含茅台形象锚点和明确故事结局");
        var preview = await client.PreviewStudioStoryPackAsync(pack).ConfigureAwait(false);

        // 使用「真实 Core 接口返回」的 Goal 提案，而不是 Windows 假服务或自编 ProductionPlan。
        SmokeAssert.True(
            CreativeIntelligencePanelViewModel.TryGetCanonicalGoalIntake(
                preview, out var canonicalObjective, out var canonicalDigest),
            "真实 Mac 2.3 StoryPack 预览未能生成可审阅的 canonical Goal 提案");
        SmokeAssert.Equal(
            preview.GetProperty("storypack_sha256").GetString(), canonicalDigest,
            "真实 Core 返回的 Goal 绑定不一致");
        var canonicalRequest = new HumanGoalCreateRequest(
            "video.creative", canonicalObjective, "standard");
        SmokeAssert.True(
            canonicalRequest.Objective.Contains("荧绿色", StringComparison.Ordinal)
            && canonicalRequest.Objective.Contains("第一口", StringComparison.Ordinal),
            "Core 的 Human Goal 提案丢失了茅台身份或故事结局");
        // 这一步仅测试可兼容的请求形状；真实创建须用户二次点击确认。
        SmokeAssert.Equal(3, preview.GetProperty("shot_count").GetInt32(),
            "真实跨语言 HTTP 没有保留三个镜头");
        SmokeAssert.Equal(12, preview.GetProperty("output").GetProperty("planned_duration_s").GetInt32(),
            "真实跨端草稿时长不是 12 秒");
        SmokeAssert.Equal(832, preview.GetProperty("output").GetProperty("width").GetInt32(),
            "预览分辨率不符合 P0");
        SmokeAssert.Equal(480, preview.GetProperty("output").GetProperty("height").GetInt32(),
            "预览分辨率不符合 P0");
        SmokeAssert.Equal(24, preview.GetProperty("output").GetProperty("fps").GetInt32(),
            "预览帧率不符合 P0");
        // Canonical Wan 2.3 uses a 4n+1 frame family: 4 sec = 97 frames, not 96.
        SmokeAssert.Equal(97, preview.GetProperty("output").GetProperty("frames_per_shot").GetInt32(),
            "Studio 预览与真实 Wan Production 编译器的单镜帧数不一致");
        SmokeAssert.Equal(291, preview.GetProperty("output").GetProperty("planned_frames").GetInt32(),
            "三个镜头的渲染帧数必须是 3 × 97");
        SmokeAssert.True(preview.GetProperty("can_queue").ValueKind == JsonValueKind.False,
            "真实 Mac Core 意外开放 Queue");
        SmokeAssert.True(
            preview.GetProperty("production_compilation").GetProperty("executable")
                .ValueKind == JsonValueKind.False,
            "旧版 V3.1 Episode 不能被视为 2.3 ProductionPlan");
        SmokeAssert.True(
            preview.GetProperty("owner_review_subject").GetProperty("owner_approved")
                .ValueKind == JsonValueKind.False,
            "不存在正式 Owner 授权");
        SmokeAssert.True(
            preview.GetProperty("core23_compatibility").GetProperty("gpu_post_authorized")
                .ValueKind == JsonValueKind.False,
            "真实 Core 必须保留 GPU HOLD");
        SmokeAssert.Equal(
            "BLOCKED_INCOMPLETE_EVIDENCE",
            preview.GetProperty("owner_review_subject").GetProperty("status").GetString(),
            "未登记的 Maotai Master 资产不应获得批准");
        SmokeAssert.Equal(3, preview.GetProperty("asset_record_checks").GetArrayLength(),
            "三个草稿资产应分别得到真实 Core 的资产核验结果");
        foreach (var asset in preview.GetProperty("asset_record_checks").EnumerateArray())
        {
            SmokeAssert.True(
                asset.GetProperty("content_integrity_verified").ValueKind == JsonValueKind.False
                && asset.GetProperty("usable_for_generation").ValueKind == JsonValueKind.False,
                "任何 draft_ 参考资产都不得通过真实 Core 的生产信任门禁");
        }

        // 额外重复提交一次，确认指纹稳定且没有副作用。
        var repeated = await client.PreviewStudioStoryPackAsync(pack).ConfigureAwait(false);
        SmokeAssert.Equal(preview.GetProperty("storypack_sha256").GetString(),
            repeated.GetProperty("storypack_sha256").GetString(),
            "同一 StoryPack 的真实 HTTP 摘要出现非确定性变化");

        // 真实跨语言素材上传：临时项目与 CI 素材，不读取用户文件。
        var project = Environment.GetEnvironmentVariable("PICOTOO_TEST_STUDIO_PROJECT");
        if (string.IsNullOrWhiteSpace(project))
        {
            throw new InvalidOperationException("CI fixture project missing.");
        }

        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+XgZsAAAAASUVORK5CYII=");
        var style = Encoding.UTF8.GetBytes("CI fixture: local-only stylized reference");
        var vm = CreativeIntelligencePanelViewModel.CreateForSmokeTest(
            Array.Empty<CreativeEligibleSourceRecord>());
        vm.LoadMaotaiDinnerPilotDraft();
        foreach (var (role, media, bytes) in new (string, string, byte[])[]
        {
            ("character", "image/png", png),
            ("scene", "image/png", png),
            ("style", "text/plain", style),
        })
        {
            var original = vm.StoryPackJson;
            var id = await client.ImportStudioAssetAsync(project, role, media, bytes)
                .ConfigureAwait(false);
            var replay = await client.ImportStudioAssetAsync(project, role, media, bytes)
                .ConfigureAwait(false);
            SmokeAssert.Equal(id, replay, "真实 Core 资产重试必须幂等");
            SmokeAssert.True(vm.TryBindImportedAsset(original, role, id),
                "真实资产登记回执无法绑定草稿");
        }
        var registered = await client.PreviewStudioStoryPackAsync(JsonElement.Parse(vm.StoryPackJson))
            .ConfigureAwait(false);
        SmokeAssert.Equal("REVIEW_SUBJECT_PREPARED_UNAPPROVED",
            registered.GetProperty("owner_review_subject").GetProperty("status").GetString(),
            "三份真实登记资产必须允许构造未批准的审核主体");
        foreach (var asset in registered.GetProperty("asset_record_checks").EnumerateArray())
        {
            SmokeAssert.Equal("CONTENT_VERIFIED_UNAPPROVED",
                asset.GetProperty("managed_object_integrity").GetString(),
                "跨语言登记素材字节核验失败");
            SmokeAssert.True(asset.GetProperty("usable_for_generation").ValueKind == JsonValueKind.False,
                "资产登记不得隐式通过生产授权");
        }
        SmokeAssert.True(registered.GetProperty("can_queue").ValueKind == JsonValueKind.False
            && registered.GetProperty("owner_review_subject").GetProperty("owner_approved").ValueKind == JsonValueKind.False
            && registered.GetProperty("core23_compatibility").GetProperty("gpu_post_authorized").ValueKind == JsonValueKind.False,
            "真实导入后必须保留生产否决字段");
        Console.WriteLine("REAL_CORE_WINDOWS_ASSET_HTTP=PASS; REPLAY=PASS; GPU_POST=0");

        // 01. Live Windows -> REAL Python Core 3.12: register a synthetic
        //     Windows-only LoRA DIGEST. No GPU, no upload and no local model.
        var syntheticLora = Encoding.UTF8.GetBytes("ci-fixture-lora-metadata-only");
        var syntheticLoraSha = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(syntheticLora));
        var syntheticEvidence = new StudioWindowsByteEvidence(
            "synthetic-ci-only.safetensors",
            DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ",
                System.Globalization.CultureInfo.InvariantCulture));
        var loraClaim = await client.RegisterStudioWindowsLoraAsync(
            project, syntheticLoraSha, syntheticLora.Length, syntheticEvidence)
            .ConfigureAwait(false);
        var loraReplay = await client.RegisterStudioWindowsLoraAsync(
            project, syntheticLoraSha, syntheticLora.Length, syntheticEvidence)
            .ConfigureAwait(false);
        SmokeAssert.Equal(loraClaim.ArtifactId, loraReplay.ArtifactId,
            "Windows-only LoRA SHA record must be idempotent in REAL Core");
        // 02. This existing Studio CI is explicitly READ-ONLY for approvals.
        //     Registration has been verified over real HTTP; Owner request
        //     is covered by the Core P0-1 approval integration suite and the
        //     standalone Windows HTTP receipt/denial smoke test instead.
        //     Do NOT create even synthetic Pending records in this fixture.
        Console.WriteLine("REAL_CORE_WINDOWS_LORA_SHA_CLAIM=PASS; "
            + "OWNER_APPROVAL_RECORD_DELTA=0; GPU_POST=0");

        var after = await client.GetTasksAsync().ConfigureAwait(false);
        SmokeAssert.Equal(before.Length, after.Length, "预览误创建真实 Core Task");

        // 完整网络链路上的非法设备 Bearer 应得到真实 Core 的 401，不允许静默重试或提权。
        await using var denied = MacCoreClient.Create(
            MacCoreClientOptions.CreateDefault(baseUri, "invalid-test-only-token"));
        try
        {
            await denied.PreviewStudioStoryPackAsync(pack).ConfigureAwait(false);
            throw new InvalidOperationException("无效 Token 在真实 Python Core 上未被拒绝。");
        }
        catch (ApiException error)
        {
            SmokeAssert.Equal("AUTHENTICATION_REQUIRED", error.Code,
                "真实 Python API 错误码与 Windows 客户端未对齐");
            SmokeAssert.Equal(401, error.StatusCode, "真实认证拒绝必须为 HTTP 401");
        }

        Console.WriteLine("REAL_CORE_WINDOWS_STUDIO_HTTP=PASS; TASK_DELTA=0; LEASE=0; GPU_POST=0");

        // 独立的明确提交阶段：使用实际 WPF 动态示例，保留前三份已登记资产。
        vm.LoadDynamicDinnerPilotDraft();
        var dynamicPack = JsonElement.Parse(vm.StoryPackJson);
        var dynamicPreview = await client.PreviewStudioStoryPackAsync(dynamicPack).ConfigureAwait(false);
        var scope = FilmStudioAssetPanel.ParseScopedPreview(dynamicPack, dynamicPreview);
        SmokeAssert.True(scope.MotionSummary.Contains("walks left to right", StringComparison.Ordinal),
            "动态预览必须包含真实接近动作");
        SmokeAssert.True(!CreativeIntelligencePanelViewModel.TryGetCanonicalGoalIntake(
            dynamicPreview, out _, out _), "动态故事不得误走旧普通 Goal");

        var subject = "pet:ci-fixture";
        var empty = await client.GetScopedOwnerPacketsAsync(
            project, scope.CharacterRef, subject, scope.CharacterSha).ConfigureAwait(false);
        SmokeAssert.Equal(0, empty.GetProperty("packets").GetArrayLength(),
            "临时宠物不应在用户确认前具有声明");
        var evidence = JsonSerializer.SerializeToElement(new
        {
            subject_key = subject,
            photo_sha256_claim = scope.CharacterSha,
            claims = new[]
            {
                new { kind = "visible_identity", statement = "Synthetic fixture dog wears a green scarf." },
                new { kind = "visible_scene", statement = "Round steel bowl in the synthetic dining scene." },
                new { kind = "creative_intent", statement = "The pet notices, approaches and begins eating." },
            },
        });
        var packetDigest = await client.PreviewOwnerPacketAsync(evidence).ConfigureAwait(false);
        // 仅在 CI 中模拟对上面完整、无个人信息的固定声明作出明确确认。
        await client.CommitReviewedOwnerPacketAsync(evidence, packetDigest).ConfigureAwait(false);
        await client.CommitReviewedOwnerPacketAsync(evidence, packetDigest).ConfigureAwait(false);
        var reused = await client.GetScopedOwnerPacketsAsync(
            project, scope.CharacterRef, subject, scope.CharacterSha).ConfigureAwait(false);
        SmokeAssert.Equal(1, reused.GetProperty("packets").GetArrayLength(), "声明登记必须幂等");
        SmokeAssert.Equal(packetDigest, reused.GetProperty("packets")[0].GetProperty("packet_digest").GetString(),
            "读取的已有声明必须与已登记摘要一致");
        var goalId = await client.SubmitScopedStoryGoalAsync(
            dynamicPack, project, scope.CharacterRef, scope.CharacterSha, subject,
            packetDigest, scope.SubjectDigest, scope.StoryDigest, scope.MotionDigest,
            guidancePreset: MacCoreClient.SoftCgiPreset).ConfigureAwait(false);
        var replayGoal = await client.SubmitScopedStoryGoalAsync(
            dynamicPack, project, scope.CharacterRef, scope.CharacterSha, subject,
            packetDigest, scope.SubjectDigest, scope.StoryDigest, scope.MotionDigest,
            guidancePreset: MacCoreClient.SoftCgiPreset).ConfigureAwait(false);
        SmokeAssert.Equal(goalId, replayGoal, "动态 Scoped Goal 重试不能创建重复工作流");
        Console.WriteLine("REAL_CORE_WINDOWS_SCOPED_GOAL_HTTP=PASS; OWNER_PACKET_REUSE=PASS; GPU_POST=0");

        // 03. Exercise waiting through the same real HTTP client and receipt guard.
        //     This is a synthetic CI-only portrait draft, not the Owner's B assets.
        var waitingDraft = System.Text.Json.Nodes.JsonNode.Parse("""
        {
          "schema": "picotoo.storypack.v1",
          "episode_id": "ci_waiting_scoped_goal",
          "title": "Synthetic empty bowl",
          "output_profile": "design_portrait",
          "story": {
            "goal": "The pet notices that the bowl is empty.",
            "payoff": "The pet sits in place and waits."
          },
          "shots": [
            {
              "id": "S01",
              "action": "The pet lowers its head to sniff the empty bowl.",
              "state_in": "Standing beside the empty bowl.",
              "state_out": "Standing with nose above the empty bowl.",
              "because": "The pet checks for food."
            },
            {
              "id": "S02",
              "action": "The pet raises its head and looks toward the railing.",
              "state_in": "Standing with nose above the empty bowl.",
              "state_out": "Standing and looking toward the railing.",
              "because": "The bowl contains no food.",
              "depends_on": ["S01"],
              "handoff": "continuous"
            },
            {
              "id": "S03",
              "action": "The pet sits in place and waits.",
              "state_in": "Standing and looking toward the railing.",
              "state_out": "Sitting and looking toward the railing.",
              "because": "The pet waits for dinner.",
              "depends_on": ["S02"],
              "handoff": "continuous"
            }
          ],
          "dynamic_motion": {
            "policy": "dynamic-pet-waiting-v1.0.0",
            "start_location": "beside the bowl",
            "bowl_location": "beside the pet",
            "support_surface": "wood floor",
            "bowl_description": "round empty steel bowl",
            "screen_direction": "LEFT_TO_RIGHT",
            "shots": [
              {"shot_id":"S01","event":"SNIFF_EMPTY_BOWL","framing":"medium full-body shot"},
              {"shot_id":"S02","event":"LOOK_UP_DISAPPOINTED","framing":"medium full-body shot"},
              {"shot_id":"S03","event":"SIT_AND_WAIT","framing":"medium full-body shot"}
            ]
          }
        }
        """)!.AsObject();
        foreach (var role in new[] { "character_ref", "scene_ref", "style_ref" })
        {
            waitingDraft[role] = dynamicPack.GetProperty(role).GetString();
        }
        var waitingPack = JsonElement.Parse(waitingDraft.ToJsonString());
        var waitingPreview = await client.PreviewStudioStoryPackAsync(waitingPack)
            .ConfigureAwait(false);
        var waitingScope = FilmStudioAssetPanel.ParseScopedPreview(waitingPack, waitingPreview);
        SmokeAssert.True(waitingScope.MotionSummary.Contains("sniff the empty bowl",
            StringComparison.Ordinal), "Waiting preview must preserve the empty-bowl action");

        // 03a. Exercise the actual WPF parser against a real Core preview with
        //      existing asset-approval flags. No approval writes in this read-only
        //      Windows sandbox; actual approvals are covered by the Core test.
        var approvedPreview = System.Text.Json.Nodes.JsonNode.Parse(waitingPreview.GetRawText())!.AsObject();
        foreach (var asset in approvedPreview["asset_record_checks"]!.AsArray())
            asset!.AsObject()["owner_approval_verified"] = true;
        var approvedScope = FilmStudioAssetPanel.ParseScopedPreview(
            waitingPack, JsonElement.Parse(approvedPreview.ToJsonString()));
        SmokeAssert.True(waitingScope == approvedScope,
            "Already-approved asset bytes must preserve the same unapproved Goal subject");
        // 03b. The asset flag is not authority to queue, render or approve a Goal.
        foreach (var field in new[] { "owner_approval_verified", "content_integrity_verified", "usable_for_generation" })
        {
            var bad = approvedPreview.DeepClone().AsObject();
            var asset = bad["asset_record_checks"]!.AsArray()[0]!.AsObject();
            if (field == "owner_approval_verified") asset.Remove(field);
            else asset[field] = field == "usable_for_generation";
            var rejected = false;
            try
            {
                FilmStudioAssetPanel.ParseScopedPreview(waitingPack, JsonElement.Parse(bad.ToJsonString()));
            }
            catch (InvalidOperationException) { rejected = true; }
            SmokeAssert.True(rejected, "Invalid asset evidence must be rejected: " + field);
        }
        var forged = approvedPreview.DeepClone().AsObject();
        forged["owner_review_subject"]!.AsObject()["owner_approved"] = true;
        var rejectedOwner = false;
        try
        {
            FilmStudioAssetPanel.ParseScopedPreview(waitingPack, JsonElement.Parse(forged.ToJsonString()));
        }
        catch (InvalidOperationException) { rejectedOwner = true; }
        SmokeAssert.True(rejectedOwner, "Existing asset approval cannot authorize the new Goal");
        Console.WriteLine("SCOPED_APPROVED_ASSET_REUSE=PASS; GOAL_AUTHORITY_SEPARATE=PASS");

        // 04. Explicitly confirm a distinct synthetic packet, then reuse it for replay.
        const string waitingSubject = "pet:ci-waiting-fixture";
        var waitingEvidence = JsonSerializer.SerializeToElement(new
        {
            subject_key = waitingSubject,
            photo_sha256_claim = waitingScope.CharacterSha,
            claims = new[]
            {
                new { kind = "visible_identity", statement = "Synthetic fixture dog wears a green scarf." },
                new { kind = "visible_scene", statement = "An empty round steel bowl stays on the floor." },
                new { kind = "creative_intent", statement = "The pet sniffs, looks up and sits to wait." },
            },
        });
        var waitingPacket = await client.PreviewOwnerPacketAsync(waitingEvidence)
            .ConfigureAwait(false);
        await client.CommitReviewedOwnerPacketAsync(waitingEvidence, waitingPacket)
            .ConfigureAwait(false);
        var waitingGoal = await client.SubmitScopedStoryGoalAsync(
            waitingPack, project, waitingScope.CharacterRef, waitingScope.CharacterSha,
            waitingSubject, waitingPacket, waitingScope.SubjectDigest, waitingScope.StoryDigest,
            waitingScope.MotionDigest, guidancePreset: MacCoreClient.SoftCgiPreset)
            .ConfigureAwait(false);
        var waitingReplay = await client.SubmitScopedStoryGoalAsync(
            waitingPack, project, waitingScope.CharacterRef, waitingScope.CharacterSha,
            waitingSubject, waitingPacket, waitingScope.SubjectDigest, waitingScope.StoryDigest,
            waitingScope.MotionDigest, guidancePreset: MacCoreClient.SoftCgiPreset)
            .ConfigureAwait(false);
        SmokeAssert.True(!string.IsNullOrWhiteSpace(waitingGoal) && waitingGoal != goalId,
            "Waiting scoped Goal must have a distinct validated receipt");
        SmokeAssert.Equal(waitingGoal, waitingReplay, "Waiting scoped Goal replay must be idempotent");

        // 05. Keep the client fail-closed for unknown policy strings.
        waitingDraft["dynamic_motion"]!.AsObject()["policy"] = "dynamic-pet-unknown-v1.0.0";
        try
        {
            await client.SubmitScopedStoryGoalAsync(
                JsonElement.Parse(waitingDraft.ToJsonString()), project,
                waitingScope.CharacterRef, waitingScope.CharacterSha, waitingSubject,
                waitingPacket, waitingScope.SubjectDigest, waitingScope.StoryDigest,
                waitingScope.MotionDigest, guidancePreset: MacCoreClient.SoftCgiPreset)
                .ConfigureAwait(false);
            throw new InvalidOperationException("Unknown policy unexpectedly accepted");
        }
        catch (ArgumentException)
        {
            // Expected local policy rejection before HTTP submission.
        }
        Console.WriteLine("REAL_CORE_WINDOWS_WAITING_SCOPED_GOAL_HTTP=PASS; REPLAY=PASS; UNKNOWN_POLICY=REJECTED; GPU_POST=0");
    }
}
