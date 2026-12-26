using System.Text.Json;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Logging;
using PicotooPet.Desktop.Core.Networking;
using PicotooPet.Desktop.Core.State;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>零第三方包的核心行为验收入口。</summary>
internal static class Program
{
    /// <summary>运行确定性断言；任一失败返回非零退出码。</summary>
    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args is ["--windows-core-terminal-proof-only", var terminalProfile, var terminalSha])
            {
                try
                {
                    await WindowsCoreDirectGuiSmokeTests.RunTerminalProofAsync(terminalProfile, terminalSha).ConfigureAwait(false);
                    return 0;
                }
                catch(Exception error)
                {
                    // Exact terminal selector only. Keep the incumbent exit1
                    // failure, never render a raw exception or its stack.
                    try
                    {
                        Console.Error.WriteLine(PicotooPet.Desktop.Core.OwnerReview.TerminalPeerTrace.ApphostFailure(error));
                        Console.Error.Flush();
                    }
                    catch(Exception){ /* Logging cannot replace the denial. */ }
                    return 1;
                }
            }
            if (args is ["--windows-core-direct-gui-only", var profile, var sha])
            {
                await WindowsCoreDirectGuiSmokeTests.RunAsync(profile, sha).ConfigureAwait(false);
                return 0;
            }
            if (args.Contains("--prepared-director-completion-only", StringComparer.Ordinal))
            {
                await PreparedDirectorCompletionSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_COMPLETION=PASS; SYNTHETIC_MOCK_CORE; NO_RENDERER");
                return 0;
            }
            if (args.Contains("--prepared-director-continuation-only", StringComparer.Ordinal))
            {
                PreparedDirectorLeaseContinuationSmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_CONTINUATION_CODEC=PASS; SYNTHETIC_ED25519; NO_LIVE_AUTHORITY");
                return 0;
            }
            if (args is ["--prepared-director-installed-profile-gui-child"])
                return PreparedDirectorInstalledProfileGuiSmokeTests.Child();
            if (args is ["--prepared-director-installed-profile-gui-only"])
            {
                await PreparedDirectorInstalledProfileGuiSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_INSTALLED_PROFILE_GUI=PASS; ACTUAL_GUI_PARENT_GUI_CHILD; STRICT_JOB_NO_UNEXPECTED_CHILD; NO_RUNTIME");
                return 0;
            }
            if (args is ["--prepared-director-owned-runtime-fixture-child"])
                return await PreparedDirectorOwnedRuntimeSmokeTests.ChildAsync().ConfigureAwait(false);
            if (args is ["--prepared-director-owned-runtime-fixture-grandchild"])
                return PreparedDirectorOwnedRuntimeSmokeTests.Grandchild();
            if (args is ["--prepared-director-retained-parent-exit-fixture"])
            {
                if (!PreparedDirectorOwnedRuntimeSmokeTests.IsHostedGuiFixture())
                    throw new InvalidOperationException("PARENT_EXIT_FIXTURE_HOSTED_GUI_ONLY");
                Console.WriteLine("PARENT_EXIT_FIXTURE_WAITING");Console.Out.Flush();
                return await Console.In.ReadLineAsync().ConfigureAwait(false) == "exit" ? 17 : 3;
            }
            if (args.Contains("--prepared-director-reviewed-host-security-only", StringComparer.Ordinal))
            {
                await PreparedDirectorReviewedHostSecuritySmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_REVIEWED_HOST_SECURITY=PASS; SYNTHETIC_PIN_AND_TEMP_FILE_CUSTODY; NO_PROVIDER_LOADED");
                return 0;
            }
            if (args.Contains("--prepared-director-reuse-recovery-only", StringComparer.Ordinal))
            {
                PreparedDirectorRuntimeRecoverySmokeTests.RunReuseRecovery();
                Console.WriteLine("PREPARED_DIRECTOR_REUSE_RECOVERY=PASS; SYNTHETIC_EXACT_PROOF_AND_TEMP_ARCHIVE_CAS; NO_REAL_MARKER");
                return 0;
            }
            if (args is ["--prepared-director-terminal-current-evidence-only"])
            {
                await PreparedDirectorTerminalCurrentEvidenceSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_TERMINAL_CURRENT_EVIDENCE=PASS; SYNTHETIC_TEMP_HELD_PROTECTION_AND_TABLE_FACTS; NO_ACTUAL_CENSUS_OR_AUTHORITY");
                return 0;
            }
            if (args is ["--prepared-director-terminal-disposition-binder-only"])
            {
                await PreparedDirectorTerminalDispositionBinderSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_TERMINAL_DISPOSITION_BINDER=PASS; SYNTHETIC_HELD_TEMP_EVIDENCE; NO_RUNTIME_OR_AUTHORITY");
                return 0;
            }
            if (args is ["--prepared-director-terminal-diagnostic-disposition-only"])
            {
                PreparedDirectorTerminalDiagnosticDispositionSmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_TERMINAL_DIAGNOSTIC_DISPOSITION=PASS; SYNTHETIC_TEMP_CAS; NO_RUNTIME_OR_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-installed-abort-continuation", StringComparer.Ordinal))
            {
                PreparedDirectorInstalledAbortContinuationSmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_INSTALLED_ABORT_CONTINUATION=PASS; EXACT_TEMP_PREFIX_AND_ONE_USE; ACTUAL_HOSTED_PROCESS_IDENTITY; NO_RUNTIME_OR_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-installed-recovered-successor", StringComparer.Ordinal))
            {
                PreparedDirectorInstalledRecoveredSuccessorSmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_INSTALLED_RECOVERED_SUCCESSOR=PASS; SYNTHETIC_ARCHIVE_CHAIN_AND_ONE_USE; NO_RUNTIME_OR_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-installed-profile-recovery-only", StringComparer.Ordinal))
            {
                PreparedDirectorInstalledProfileRecoverySmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_INSTALLED_PROFILE_RECOVERY=PASS; SYNTHETIC_BEFORE_PERMIT_AND_TEMP_ARCHIVE_CAS; NO_RUNTIME_OR_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-runtime-recovery-only", StringComparer.Ordinal))
            {
                PreparedDirectorRuntimeRecoverySmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_RUNTIME_RECOVERY=PASS; SYNTHETIC_FIRST_FAILURE_AND_TEMP_ARCHIVE_CAS; NO_RUNTIME_OR_REAL_MARKER");
                return 0;
            }
            if (args.Contains("--prepared-director-diagnostic-history-only", StringComparer.Ordinal))
            {
                PreparedDirectorDiagnosticHistorySmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_DIAGNOSTIC_HISTORY=PASS; SYNTHETIC_BOUNDED_CHAIN_AND_TEMP_CUSTODY; NO_RUNTIME_OR_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-bootstrap-milestones-only", StringComparer.Ordinal))
            {
                PreparedDirectorBootstrapMilestonesSmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_BOOTSTRAP_MILESTONES=PASS; SYNTHETIC_CLOSED_BOUNDED_MARKERS; NO_RUNTIME");
                return 0;
            }
            if (args.Contains("--prepared-director-clean-stop-successor-only", StringComparer.Ordinal))
            {
                PreparedDirectorCleanStopSuccessorSmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_CLEAN_STOP_SUCCESSOR=PASS; SYNTHETIC_CROSS_BUILD_AND_TEMP_CUSTODY; NO_RUNTIME_OR_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-startup-progress-only", StringComparer.Ordinal))
            {
                await PreparedDirectorStartupProgressSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_STARTUP_PROGRESS=PASS; SYNTHETIC_MONOTONIC_AND_TEMP_SIDECAR; NO_RUNTIME");
                return 0;
            }
            if (args is ["--prepared-director-installed-mapped-module-only"])
            {
                await PreparedDirectorRuntimeCandidateSmokeTests.RunInstalledProfileAsync(verifyNativeMapping:true).ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_INSTALLED_MAPPED_MODULE=PASS; HOSTED_READ_ONLY_IMAGE_AND_EXACT_PIN; NO_RUNTIME");
                return 0;
            }
            if (args is ["--prepared-director-installed-launch-profile-only"])
            {
                await PreparedDirectorRuntimeCandidateSmokeTests.RunInstalledProfileAsync().ConfigureAwait(false);
                PreparedDirectorDiagnosticHistorySmokeTests.RunInstalledTransition();
                Console.WriteLine("PREPARED_DIRECTOR_INSTALLED_LAUNCH_PROFILE=PASS; SYNTHETIC_PINNED_LAYOUT; NO_RUNTIME_OR_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-runtime-candidate-only", StringComparer.Ordinal))
            {
                await PreparedDirectorRuntimeCandidateSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_RUNTIME_CANDIDATE=PASS; PINNED_TEMP_SNAPSHOT_AND_MARKER; NO_RUNTIME_EXECUTED");
                return 0;
            }
            if (args.Contains("--prepared-director-owned-runtime-only", StringComparer.Ordinal))
            {
                await PreparedDirectorOwnedRuntimeSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_OWNED_RUNTIME=PASS; HOSTED_JOB_AND_LOOPBACK_OWNER; NO_REAL_RENDERER");
                return 0;
            }
            if (args.Contains("--prepared-director-local-selection-only", StringComparer.Ordinal))
            {
                await PreparedDirectorLocalSelectionSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_LOCAL_SELECTION=PASS; PINNED_TEMP_ONLY; NO_RUNTIME_OR_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-host-bridge-only", StringComparer.Ordinal))
            {
                await PreparedDirectorHostBridgeSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_HOST_BRIDGE=PASS; FAKE_CORE_AND_RENDERER; TEMP_ONLY; NO_LIVE_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-core-transport-only", StringComparer.Ordinal))
            {
                await PreparedDirectorCoreTransportSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_CORE_TRANSPORT=PASS; FAKE_HTTP_HANDLER_ONLY; NO_LIVE_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-retry-completion-only", StringComparer.Ordinal))
            {
                await PreparedDirectorCompletionSmokeTests.RunRetryBindingAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_RETRY_COMPLETION=PASS; SYNTHETIC_MOCK_CORE; NO_RENDERER");
                return 0;
            }
            if (args.Contains("--prepared-director-retry-codec-only", StringComparer.Ordinal))
            {
                PreparedDirectorRetryWitnessSmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_RETRY_CODEC=PASS; SYNTHETIC_ED25519; NO_LIVE_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-renderer-wire-only", StringComparer.Ordinal))
            {
                await PreparedDirectorRendererWireSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_RENDERER_WIRE=PASS; SYNTHETIC_MOCK_TRANSPORT; NO_RENDERER");
                return 0;
            }
            if (args.Contains("--prepared-director-terminal-only", StringComparer.Ordinal))
            {
                PreparedDirectorTerminalWitnessSmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_TERMINAL_CODEC=PASS; SYNTHETIC_ED25519; NO_LIVE_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-reservation-only", StringComparer.Ordinal))
            {
                PreparedDirectorReservationWitnessSmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_RESERVATION_CODEC=PASS; SYNTHETIC_ED25519; NO_LIVE_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-claim-only", StringComparer.Ordinal))
            {
                PreparedDirectorClaimWitnessSmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_CLAIM_CODEC=PASS; SYNTHETIC_ED25519; NO_LIVE_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-availability-only", StringComparer.Ordinal))
            {
                PreparedDirectorAvailabilitySmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_AVAILABILITY_CODEC=PASS; SYNTHETIC_ED25519; NO_LIVE_AUTHORITY");
                return 0;
            }
            if (args.Contains("--prepared-director-journal-only", StringComparer.Ordinal))
            {
                await PreparedDirectorJournalSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("PREPARED_DIRECTOR_JOURNAL=PASS; SYNTHETIC_ONLY; NO_RENDERER");
                return 0;
            }
            if (args.Contains("--prepared-director-native-only", StringComparer.Ordinal))
            {
                PreparedDirectorNativeSmokeTests.Run();
                Console.WriteLine("PREPARED_DIRECTOR_NATIVE_CONTRACT=PASS; SYNTHETIC_ONLY; NO_RENDERER");
                return 0;
            }
            if (args.Contains("--local-editorial-project-worklist-only", StringComparer.Ordinal))
            {
                LocalEditorialProjectWorklistSmokeTests.Run();
                Console.WriteLine("LOCAL_EDITORIAL_PROJECT_WORKLIST_SYNTHETIC=PASS; ACTUAL_MEDIA=NO");
                return 0;
            }
            if (args.Contains("--local-editorial-playback-diagnostics-only", StringComparer.Ordinal))
            {
                LocalEditorialPlaybackDiagnosticsSmokeTests.Run();
                Console.WriteLine("LOCAL_EDITORIAL_PLAYBACK_DIAGNOSTICS_SYNTHETIC=PASS; ACTUAL_MEDIA=NO");
                return 0;
            }
            if (args.Contains("--local-editorial-playback-ui-only", StringComparer.Ordinal))
            {
                LocalEditorialPlaybackUiSmokeTests.Run();
                Console.WriteLine("LOCAL_EDITORIAL_PLAYBACK_UI_SYNTHETIC=PASS; ACTUAL_MEDIA=NO");
                return 0;
            }
            if (args.Contains("--local-editorial-playback-admission-only", StringComparer.Ordinal))
            {
                LocalEditorialPlaybackAdmissionSmokeTests.Run();
                Console.WriteLine("LOCAL_EDITORIAL_PLAYBACK_ADMISSION_SYNTHETIC=PASS; DECODING=UNVERIFIED");
                return 0;
            }
            if (args.Contains("--local-editorial-startup-classification-only", StringComparer.Ordinal))
            {
                LocalEditorialStartupSmokeTests.RunClassificationOnly();
                Console.WriteLine("LOCAL_EDITORIAL_STARTUP_CLASSIFICATION=PASS; ACTUAL_ENTRY_NOT_RUN");
                return 0;
            }
            if (args.Contains("--local-editorial-startup-only", StringComparer.Ordinal))
            {
                LocalEditorialStartupSmokeTests.Run();
                Console.WriteLine("LOCAL_EDITORIAL_STARTUP_ROUTE=PASS");
                return 0;
            }

            if (args.Contains("--local-editorial-review-only", StringComparer.Ordinal))
            {
                LocalEditorialReviewSmokeTests.Run();
                Console.WriteLine("LOCAL_EDITORIAL_REVIEW_SYNTHETIC_CONTRACT=PASS; FORMAL_RELEASE=NO");
                return 0;
            }
            // 新 Studio 只读端点的独立 CPU 合同验收；不要求 Maotai 正式 WPF 艺术资产。
            // Windows CI 专用：启动独立真实 2.3 Python Core 后才执行以下 localhost HTTP 联调。
            if (args.Contains("--studio-storypack-live-only", StringComparer.Ordinal))
            {
                await StudioStoryPackLiveInteropSmokeTests.RunAsync().ConfigureAwait(false);
                return 0;
            }

            if (args.Contains("--studio-storypack-client-only", StringComparer.Ordinal))
            {
                await StudioStoryPackClientSmokeTests.RunAsync().ConfigureAwait(false);
                await StudioAssetRegistryClientSmokeTests.RunAsync().ConfigureAwait(false);
                StudioStoryPackPanelSmokeTests.Run();
                Console.WriteLine("STUDIO_23_STORYPACK_CLIENT=PASS; LEASE=0; GPU_POST=0");
                return 0;
            }

            if (args.Contains("--reference-preview-batch-only", StringComparer.Ordinal))
            {
                var failures = new List<Exception>();
                foreach (var run in new Func<Task>[] { ReferenceBatchClientSmokeTests.RunAsync,
                    ReferencePreviewSnapshotSmokeTests.RunAsync,
                    () => { ReferenceBatchPreviewWpfSmokeTests.Run(); return Task.CompletedTask; } })
                {
                    try { await run().ConfigureAwait(false); }
                    catch (Exception error) { Console.Error.WriteLine("REFERENCE_PREVIEW_RED: " + error); failures.Add(error); }
                }
                if (failures.Count > 0) throw new AggregateException(failures);
                ApprovalCenterSmokeTests.Run();
                ApprovalsPageWpfLayoutSmokeTests.Run();
                Console.WriteLine("P0_REFERENCE_PREVIEW_BATCH=PASS; GPU_POST=0");
                return 0;
            }
            if (args.Contains(
                    "--expect-task-center-legacy-binding-failure",
                    StringComparer.Ordinal))
            {
                TaskCenterWpfLayoutSmokeTests.RunExpectingLegacyBindingFailure();
                Console.WriteLine("PHASE23_TASK_CENTER_LEGACY_BINDING_RED=PASS");
                return 0;
            }

            if (args.Contains("--ui-snapshot-backpressure-only", StringComparer.Ordinal))
            {
                // Isolated no-GPU verification for bounded WPF state notifications.
                CoalescingUiDispatcherSmokeTests.Run();
                Console.WriteLine("WINDOWS_UI_SNAPSHOT_BACKPRESSURE=PASS");
                return 0;
            }

            if (args.Contains("--ui-interaction-only", StringComparer.Ordinal))
            {
                await RunUiInteractionOnlyAsync().ConfigureAwait(false);
                Console.WriteLine("PHASE23_UI_INTERACTION_SMOKE=PASS");
                return 0;
            }

            if (args.Contains("--goal-video-return-only", StringComparer.Ordinal))
            {
                GoalVideoReturnParserSmokeTests.Run();
                GoalVideoReturnPanelWpfSmokeTests.Run();
                await GoalVideoReturnClientSmokeTests.RunAsync().ConfigureAwait(false);
                await GoalVideoContinuationViewModelSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("GOAL_VIDEO_RETURN_SMOKE=PASS");
                return 0;
            }

            if (args.Contains("--ltx-local-only", StringComparer.Ordinal))
            {
                // 01. Only synthetic local REST GETs: no paired token,
                //     real LTX Desktop process, GPU or user-owned media.
                await LtxDesktopLocalI2vPreflightSmokeTests.RunAsync().ConfigureAwait(false);
            await LtxDesktopLocalI2vResultSmokeTests.RunAsync().ConfigureAwait(false);
                await LtxDesktopLocalI2vResultSmokeTests.RunAsync().ConfigureAwait(false);
                return 0;
            }

            if (args.Contains("--goal-production-autopilot-only", StringComparer.Ordinal))
            {
                await GoalProductionAutopilotCoordinatorSmokeTests.RunAsync().ConfigureAwait(false);
                await GoalVideoContinuationViewModelSmokeTests.RunAsync().ConfigureAwait(false);
                ProductionPanelWpfSmokeTests.Run();
                ProductionRecoverySmokeTests.Run();
                ComfyWorkflowTemplateSmokeTests.Run();
                await ComfyProductionClientSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("GOAL_PRODUCTION_AUTOPILOT_SMOKE=PASS");
                return 0;
            }

            if (args.Contains("--goal-final-video-only", StringComparer.Ordinal))
            {
                await FinalVideoAssemblyServiceSmokeTests.RunAsync().ConfigureAwait(false);
                await GoalFinalVideoCoordinatorSmokeTests.RunAsync().ConfigureAwait(false);
                await GoalVideoContinuationViewModelSmokeTests.RunAsync().ConfigureAwait(false);
                GoalVideoReturnPanelWpfSmokeTests.Run();
                Console.WriteLine("GOAL_FINAL_VIDEO_SMOKE=PASS");
                return 0;
            }

            if (args.Contains("--timeline-output-profile-only", StringComparer.Ordinal))
            {
                ProductionTimelineOutputProfileSmokeTests.Run();
                ProductionRecoverySmokeTests.Run();
                ComfyWorkflowTemplateSmokeTests.Run();
                Console.WriteLine("TIMELINE_OUTPUT_PROFILE_SMOKE=PASS");
                return 0;
            }

            if (args.Contains("--narration-client-only", StringComparer.Ordinal))
            {
                await NarrationClientSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("NARRATION_CLIENT_SMOKE=PASS");
                return 0;
            }

            if (args.Contains("--narration-synthesis-only", StringComparer.Ordinal))
            {
                await NarrationSynthesisSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("NARRATION_SYNTHESIS_SMOKE=PASS");
                return 0;
            }

            if (args.Contains("--narration-real-windows-only", StringComparer.Ordinal))
            {
                await NarrationRealWindowsSmokeTests.RunAsync().ConfigureAwait(false);
                Console.WriteLine("NARRATION_REAL_WINDOWS_SMOKE=PASS");
                return 0;
            }

            // 桌宠仅保留未来扩展入口；只有手动专项调用才执行全部旧验收。
            // 不允许让未交付的桌宠 PNG 阻塞 Mac/Windows 视频生产核心测试。
            if (args.Contains("--desktop-pet-acceptance-only", StringComparer.Ordinal))
            {
            MaotaiNaturalMotionV2SmokeTests.Run();
            MaotaiRenderLoopPerformanceSmokeTests.Run();
            MaotaiJumpDynamicsSmokeTests.Run();
            MaotaiYawnTransitionSmokeTests.Run();
            MaotaiRestTransitionSmokeTests.Run();
            MaotaiNaturalMotionV2AcceptanceSmokeTests.Run();
            MaotaiAssetPixelValidationSmokeTests.Run();
            MaotaiNaturalExpressionV2SmokeTests.Run();
                Console.WriteLine("OPTIONAL_DESKTOP_PET_ACCEPTANCE=PASS");
                return 0;
            }

            VerifyLatencyPercentiles();
            VerifyReconnectBounds();
            VerifyStateDeduplication();
            CapabilitySmokeTests.Run();
            WorkerStatusSmokeTests.Run();
            StateStoreSmokeTests.Run();
            // 设备令牌在进入 HTTP/WebSocket 之前必须先通过安全地址检查。
            SecureCoreEndpointSmokeTests.Run();
            // 设备令牌在进入 HTTP/WebSocket 之前必须先通过安全地址检查。
        SecureCoreEndpointSmokeTests.Run();
        NavigationSmokeTests.Run();
            CoalescingUiDispatcherSmokeTests.Run();
            OperatorSimpleModeSmokeTests.Run();
            GoalVideoReturnParserSmokeTests.Run();
            GoalVideoReturnPanelWpfSmokeTests.Run();
            NavigationFaultBoundarySmokeTests.Run();
            NavigationContentRenderingSmokeTests.Run();
            ShellNavigationReconnectWpfSmokeTests.Run();
            TaskCenterSmokeTests.Run();
            ResultsCenterSmokeTests.Run();
            ApprovalCenterSmokeTests.Run();
            CloudDevelopmentSmokeTests.Run();
            DevBrokerPolicySmokeTests.Run();
            DevBrokerProcessSmokeTests.Run();
            DiagnosticTaskActionStateSmokeTests.Run();
            DiagnosticResultContractSmokeTests.Run();
            ProductVersionWpfSmokeTests.Run();
            TaskCenterWpfLayoutSmokeTests.Run();
            ResultsPageWpfLayoutSmokeTests.Run();
            ApprovalsPageWpfLayoutSmokeTests.Run();
            CloudDevelopmentPageWpfLayoutSmokeTests.Run();
            ProviderReviewPanelWpfLayoutSmokeTests.Run();
            PlatformFoundationPagesWpfLayoutSmokeTests.Run();
            BusinessAutomationWpfSmokeTests.Run();
            BusinessPipelineAdapterSmokeTests.Run();
            BusinessPipelinePanelWpfSmokeTests.Run();
            CreativeIntelligenceWpfSmokeTests.Run();
            ProductionPanelWpfSmokeTests.Run();
            DeepAiEscalationPanelWpfSmokeTests.Run();
            QualityEvaluationPanelWpfSmokeTests.Run();
            QualityShadowPanelWpfSmokeTests.Run();
            QualityPromotionPanelWpfSmokeTests.Run();
            ProductionRecoverySmokeTests.Run();
            ProductionTimelineOutputProfileSmokeTests.Run();
            await GoalProductionAutopilotCoordinatorSmokeTests.RunAsync().ConfigureAwait(false);
            await FinalVideoAssemblyServiceSmokeTests.RunAsync().ConfigureAwait(false);
            await GoalFinalVideoCoordinatorSmokeTests.RunAsync().ConfigureAwait(false);
            ComfyWorkflowTemplateSmokeTests.Run();
            PreparedDirectorNativeSmokeTests.Run();
            await PreparedDirectorJournalSmokeTests.RunAsync().ConfigureAwait(false);
            PreparedDirectorAvailabilitySmokeTests.Run();
            PreparedDirectorClaimWitnessSmokeTests.Run();
            PreparedDirectorReservationWitnessSmokeTests.Run();
            await PreparedDirectorRendererWireSmokeTests.RunAsync().ConfigureAwait(false);
            PreparedDirectorTerminalWitnessSmokeTests.Run();
            PreparedDirectorRetryWitnessSmokeTests.Run();
            PreparedDirectorLeaseContinuationSmokeTests.Run();
            await PreparedDirectorCompletionSmokeTests.RunAsync().ConfigureAwait(false);
            await PreparedDirectorCompletionSmokeTests.RunRetryBindingAsync().ConfigureAwait(false);
            await PreparedDirectorCoreTransportSmokeTests.RunAsync().ConfigureAwait(false);
            await PreparedDirectorHostBridgeSmokeTests.RunAsync().ConfigureAwait(false);
            await PreparedDirectorLocalSelectionSmokeTests.RunAsync().ConfigureAwait(false);
            await PreparedDirectorStartupProgressSmokeTests.RunAsync().ConfigureAwait(false);
            await PreparedDirectorRuntimeCandidateSmokeTests.RunAsync().ConfigureAwait(false);
            PreparedDirectorRuntimeRecoverySmokeTests.Run();
            await PreparedDirectorReviewedHostSecuritySmokeTests.RunAsync().ConfigureAwait(false);
            PreparedDirectorRuntimeRecoverySmokeTests.RunReuseRecovery();
            PreparedDirectorCleanStopSuccessorSmokeTests.Run();
            PreparedDirectorDiagnosticHistorySmokeTests.Run();
            PreparedDirectorBootstrapMilestonesSmokeTests.Run();
            // The actual OS fixture must run in its dedicated hosted GUI PE build. Keep
            // the normal console suite intact; the dedicated target remains mandatory.
            if (PreparedDirectorOwnedRuntimeSmokeTests.IsHostedGuiFixture())
                await PreparedDirectorOwnedRuntimeSmokeTests.RunAsync().ConfigureAwait(false);
            await VerifyEmergencyLoggerAsync().ConfigureAwait(false);
            await BusinessPipelineClientSmokeTests.RunAsync().ConfigureAwait(false);
            await StudioAssetRegistryClientSmokeTests.RunAsync().ConfigureAwait(false);
            await GoalVideoReturnClientSmokeTests.RunAsync().ConfigureAwait(false);
            await GoalVideoContinuationViewModelSmokeTests.RunAsync().ConfigureAwait(false);
            await ComfyProductionClientSmokeTests.RunAsync().ConfigureAwait(false);
            await LtxDesktopLocalI2vPreflightSmokeTests.RunAsync().ConfigureAwait(false);
            await DeepAiClientSmokeTests.RunAsync().ConfigureAwait(false);
            await QualityEvaluationClientSmokeTests.RunAsync().ConfigureAwait(false);
            await QualityShadowClientSmokeTests.RunAsync().ConfigureAwait(false);
            await QualityPromotionClientSmokeTests.RunAsync().ConfigureAwait(false);
            await RetryableOperationSmokeTests.RunAsync().ConfigureAwait(false);
            await BoundedDiagnosticResultSmokeTests.RunAsync().ConfigureAwait(false);
            await BoundedApiErrorSmokeTests.RunAsync().ConfigureAwait(false);
            await DiagnosticSnapshotSmokeTests.RunAsync().ConfigureAwait(false);
            await HandoffPreparationSmokeTests.RunAsync().ConfigureAwait(false);
            await CloudDevelopmentPhase10ASmokeTests.RunAsync().ConfigureAwait(false);
            await CodexHandoffTemplateSmokeTests.RunAsync().ConfigureAwait(false);
            await MacCoreReturnClientSmokeTests.RunAsync().ConfigureAwait(false);
            await MacCoreBrokerClientSmokeTests.RunAsync().ConfigureAwait(false);
            await ProviderSessionSmokeTests.RunAsync().ConfigureAwait(false);
            await ProviderReviewSmokeTests.RunAsync().ConfigureAwait(false);
            await ReturnValidationSmokeTests.RunAsync().ConfigureAwait(false);
            await BrokerSessionSmokeTests.RunAsync().ConfigureAwait(false);
            await CodingEscalationDecisionSmokeTests.RunAsync().ConfigureAwait(false);
            await EventStreamColdStartSmokeTests.RunAsync().ConfigureAwait(false);
            await StateSyncCoordinatorSmokeTests.RunAsync().ConfigureAwait(false);
            await DualChannelSyncSmokeTests.RunAsync().ConfigureAwait(false);
            Console.WriteLine("PHASE2_CORE_SMOKE=PASS");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"PHASE2_CORE_SMOKE=FAIL | {exception}");
            return 1;
        }
    }

    /// <summary>
    /// 只验证 Windows Control Center/UI 的真实交互合同。
    /// 桌宠在单独的 --desktop-pet-acceptance-only 入口，不属于电影主线。
    /// </summary>
    private static async Task RunUiInteractionOnlyAsync()
    {
        NavigationSmokeTests.Run();
        CoalescingUiDispatcherSmokeTests.Run();
        OperatorSimpleModeSmokeTests.Run();
        GoalVideoReturnParserSmokeTests.Run();
        GoalVideoReturnPanelWpfSmokeTests.Run();
        NavigationFaultBoundarySmokeTests.Run();
        NavigationContentRenderingSmokeTests.Run();
        ShellNavigationReconnectWpfSmokeTests.Run();
        TaskCenterSmokeTests.Run();
        ResultsCenterSmokeTests.Run();
        ApprovalCenterSmokeTests.Run();
        DiagnosticTaskActionStateSmokeTests.Run();
        DiagnosticResultContractSmokeTests.Run();
        ProductVersionWpfSmokeTests.Run();
        TaskCenterWpfLayoutSmokeTests.Run();
        ResultsPageWpfLayoutSmokeTests.Run();
        ApprovalsPageWpfLayoutSmokeTests.Run();
        CloudDevelopmentPageWpfLayoutSmokeTests.Run();
        ProviderReviewPanelWpfLayoutSmokeTests.Run();
        PlatformFoundationPagesWpfLayoutSmokeTests.Run();
        BusinessAutomationWpfSmokeTests.Run();
        BusinessPipelinePanelWpfSmokeTests.Run();
        CreativeIntelligenceWpfSmokeTests.Run();
        ProductionPanelWpfSmokeTests.Run();
        ProductionShellEntryWpfSmokeTests.Run();
        await GoalProductionAutopilotCoordinatorSmokeTests.RunAsync().ConfigureAwait(false);
        await FinalVideoAssemblyServiceSmokeTests.RunAsync().ConfigureAwait(false);
        await GoalFinalVideoCoordinatorSmokeTests.RunAsync().ConfigureAwait(false);
        DeepAiEscalationPanelWpfSmokeTests.Run();
        QualityEvaluationPanelWpfSmokeTests.Run();
        QualityShadowPanelWpfSmokeTests.Run();
        QualityPromotionPanelWpfSmokeTests.Run();
        await CodingEscalationDecisionSmokeTests.RunAsync().ConfigureAwait(false);
        await BoundedDiagnosticResultSmokeTests.RunAsync().ConfigureAwait(false);
        await BoundedApiErrorSmokeTests.RunAsync().ConfigureAwait(false);
        await GoalVideoReturnClientSmokeTests.RunAsync().ConfigureAwait(false);
        await GoalVideoContinuationViewModelSmokeTests.RunAsync().ConfigureAwait(false);
        await DualChannelSyncSmokeTests.RunAsync().ConfigureAwait(false);
    }

    /// <summary>要求 fatal 证据在方法返回前同步落盘，且继续沿用安全脱敏。</summary>
    private static async Task VerifyEmergencyLoggerAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"picotoopet-fatal-log-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var logPath   = Path.Combine(root, "desktop.log");
        var fatalPath = Path.Combine(root, "desktop-fatal.log");

        try
        {
            await using var logger = new SafeFileLogger(logPath);
            logger.EmergencyError(
                "WPF fatal fixture Bearer abcdefghijklmnopqrstuvwxyz012345",
                new InvalidOperationException(
                    "fixture-token-ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"));

            Assert(File.Exists(fatalPath), "EmergencyError 返回前必须创建 desktop-fatal.log");
            var text = File.ReadAllText(fatalPath);
            Assert(
                text.Contains("WPF fatal fixture", StringComparison.Ordinal),
                "fatal 日志缺少稳定事件名称");
            Assert(
                text.Contains("InvalidOperationException", StringComparison.Ordinal),
                "fatal 日志缺少异常类型");
            Assert(
                text.Contains("[REDACTED]", StringComparison.Ordinal),
                "fatal 日志没有沿用安全脱敏规则");
            Assert(
                !text.Contains(
                    "abcdefghijklmnopqrstuvwxyz012345",
                    StringComparison.Ordinal),
                "fatal 日志泄漏 Bearer Token");
            Assert(
                !text.Contains(
                    "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789",
                    StringComparison.Ordinal),
                "fatal 日志泄漏长 Token");
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // Windows CI 若 writer 正在收尾，不让临时目录清理影响安全合同断言。
            }
        }
    }

    private static void VerifyLatencyPercentiles()
    {
        var recorder = new LatencyRecorder(128);
        foreach (var value in Enumerable.Range(1, 100))
        {
            recorder.Add(value);
        }
        var summary = recorder.Snapshot();
        Assert(summary.P50Milliseconds == 50, "p50 计算错误");
        Assert(summary.P95Milliseconds == 95, "p95 计算错误");
        Assert(summary.P99Milliseconds == 99, "p99 计算错误");
        Assert(summary.MaximumMilliseconds == 100, "最大值错误");
    }

    private static void VerifyReconnectBounds()
    {
        var policy = new ReconnectPolicy(
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromSeconds(5),
            jitterMilliseconds: 0);
        Assert(policy.GetDelay(0) == TimeSpan.FromMilliseconds(200), "首轮重连超时");
        Assert(policy.GetDelay(8) == TimeSpan.FromSeconds(5), "重连上限错误");
    }

    private static void VerifyStateDeduplication()
    {
        var store = new AppStateStore();
        var payload = JsonSerializer.SerializeToElement(new
        {
            task_id = "task-1",
            parent_task_id = (string?)null,
            project_id = (string?)null,
            task_type = "analysis",
            status = "Queued",
            priority = 100,
            resource_tag = (string?)null,
            payload = new { },
            attempt_count = 0,
            max_attempts = 3,
            timeout_seconds = 3600,
            created_at = DateTimeOffset.UtcNow,
            updated_at = DateTimeOffset.UtcNow,
            error_code = (string?)null,
            error_message = (string?)null,
            result_id = (string?)null,
        });
        var first = new EventEnvelope(
            "2.2.0",
            1,
            "event-1",
            "task.updated",
            null,
            DateTimeOffset.UtcNow,
            payload);
        Assert(store.Apply(first), "首个事件未应用");
        Assert(!store.Apply(first), "重复事件未去重");
        Assert(store.Snapshot.Tasks.Count == 1, "任务状态数量错误");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
