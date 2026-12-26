using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using static PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>Explicit same-EXE candidate validation before ordinary App/Worker/Core/key startup.
/// No prompt, production task, project material, renderer enrollment, signing, or publication.</summary>
internal static class PreparedDirectorRuntimeCandidateCommand
{
    internal static Task<int> RunAsync(string manifest,string expectedSha,string root,CancellationToken ct)
        =>RunCoreAsync(manifest,expectedSha,null,root,null,null,ct);

    internal static Task<int> RunReuseAsync(string manifest,string expectedSha,string snapshotRoot,string root,CancellationToken ct)
        =>RunCoreAsync(manifest,expectedSha,snapshotRoot,root,null,null,ct);

    internal static Task<int> RunReviewedReuseAsync(string manifest,string expectedSha,string snapshotRoot,string root,
        string reviewedPin,string reviewedPinSha,CancellationToken ct)
        =>RunCoreAsync(manifest,expectedSha,snapshotRoot,root,reviewedPin,reviewedPinSha,ct);

    internal static Task<int> RunCleanStopSuccessorAsync(string manifest,string expectedSha,string snapshotRoot,string root,
        string successorPin,string successorPinSha,CancellationToken ct)
        =>RunCoreAsync(manifest,expectedSha,snapshotRoot,root,successorPin,successorPinSha,ct,cleanStopSuccessor:true);

    internal static Task<int> RunDiagnosticHistoryAsync(string manifest,string expectedSha,string snapshotRoot,string root,
        string historyPin,string historyPinSha,CancellationToken ct)
        =>RunCoreAsync(manifest,expectedSha,snapshotRoot,root,historyPin,historyPinSha,ct,diagnosticHistory:true);

    // Candidate-only terminal gate before descriptor-selected model/runtime pins.
    internal static async Task RequireInstalledCandidateAdmissionAsync(ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu,
        RuntimeFileScope descriptorScope,string manifest,string expectedSha,CancellationToken ct)
    {
        journal.RequireCandidateRuntimeAdmission(gpu,expectedSha);
        var descriptor=await PreparedDirectorInstalledLaunchProfile.ReadDescriptorAsync(descriptorScope,manifest,expectedSha,ct).ConfigureAwait(false);
        journal.RequireCandidateRuntimeAdmission(gpu,descriptor.OriginalSha256);
        descriptorScope.Recheck(ct);
    }

    internal static async Task<int> RunInstalledProfileAsync(string manifest,string expectedSha,string root,
        string approvalPin,string approvalSha,CancellationToken ct,bool recoveredSuccessor=false,bool abortContinuation=false)
    {
        using var overall=CancellationTokenSource.CreateLinkedTokenSource(ct);overall.CancelAfter(TimeSpan.FromMinutes(20));
        ct=overall.Token;string stage="process_image";
        try
        {
            using var executable=await CoreWorkerChallengeClient.MeasureProcessImageAsync(ct).ConfigureAwait(false);
            stage="candidate_pins";
            using var hold=P0ThreeShotAcceptanceGate.RequireRecoveryHoldAtPath(P0ThreeShotAcceptanceGate.DefaultPath);
            var journal=new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            using var gpu=journal.AcquireGpu();
            using var descriptorScope=new RuntimeFileScope();
            await RequireInstalledCandidateAdmissionAsync(journal,gpu,descriptorScope,manifest,expectedSha,ct).ConfigureAwait(false);
            using var profile=await PreparedDirectorInstalledLaunchProfile.OpenAsync(manifest,expectedSha,ct).ConfigureAwait(false);
            descriptorScope.Recheck(ct);
            root=Local(root);
            Require(!(recoveredSuccessor&&abortContinuation));
            using var security=abortContinuation
                ? await PreparedDirectorReviewedHostSecurityLease.OpenInstalledAbortContinuationAsync(approvalPin,approvalSha,profile,
                    executable.Sha256,root,journal,gpu,ct).ConfigureAwait(false)
                : recoveredSuccessor
                ? await PreparedDirectorReviewedHostSecurityLease.OpenInstalledRecoveredSuccessorAsync(approvalPin,approvalSha,manifest,
                    profile.ManifestSha256,profile.OriginalManifestSha256,executable.Sha256,root,journal,gpu,ct).ConfigureAwait(false)
                : await PreparedDirectorReviewedHostSecurityLease.OpenInstalledTransitionAsync(approvalPin,approvalSha,
                    profile.ManifestSha256,profile.OriginalManifestSha256,executable.Sha256,root,journal,gpu,ct).ConfigureAwait(false);
            if(recoveredSuccessor)security.ReserveRecoveredSuccessor(ct);
            if(abortContinuation)security.ReserveAbortContinuation(ct);
            stage="private_snapshot";
            using var snapshot=await profile.PrepareMirrorAsync(root,ct).ConfigureAwait(false);
            var start=snapshot.CreateStartInfo();stage="owned_runtime";security.RequireFreshRunRoot(ct);
            var result=await PreparedDirectorOwnedRuntime.ObserveCandidateAsync(profile.RuntimePins,snapshot,start,root,journal,gpu,ct,security).ConfigureAwait(false);
            stage="private_observation";
            await executable.RequireCurrentAsync(ct).ConfigureAwait(false);result["build_sha256"]=executable.Sha256;
            result["schema"]="picotoopet.prepared-director-installed-runtime-observation/1";
            result["original_runtime_manifest_sha256"]=profile.OriginalManifestSha256;
            result["launch_profile"]="standalone-gui-closed-selected-layout-v1";
            result["historical_cui_equivalence_claimed"]=false;
            result["site_policy"]="NO_SITE_USER_OR_PTH";result["base_site_policy"]="EMPTY_NO_FALLBACK";
            result["sampling_not_sandbox"]=true;result["snapshot_reused"]=false;
            result["reviewed_host_security_pin_sha256"]=security.PinSha256;
            await PreparedDirectorOwnedRuntime.WritePrivateAsync(Path.Combine(root,"candidate-observation.json"),
                CanonicalJson.Serialize(result),ct).ConfigureAwait(false);
            Console.Out.WriteLine("PREPARED_DIRECTOR_RUNTIME_CANDIDATE=OBSERVED; REVIEW_REQUIRED; NO_POST; NO_ENROLLMENT");
            return 0;
        }
        catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException)
        {
            Console.Error.WriteLine($"PREPARED_DIRECTOR_RUNTIME_CANDIDATE=HELD; STAGE={stage}; HRESULT=0x{error.HResult:X8}; NO_POST; NO_ENROLLMENT");
            return 3;
        }
    }

    private static async Task<int> RunCoreAsync(string manifest,string expectedSha,string? snapshotRoot,string root,
        string? reviewedPin,string? reviewedPinSha,CancellationToken ct,bool cleanStopSuccessor=false,bool diagnosticHistory=false)
    {
        using var overall=CancellationTokenSource.CreateLinkedTokenSource(ct);overall.CancelAfter(TimeSpan.FromMinutes(20));
        ct=overall.Token;string stage="process_image";
        try
        {
            using var executable=await CoreWorkerChallengeClient.MeasureProcessImageAsync(ct).ConfigureAwait(false);
            stage="candidate_pins";
            // Exact existing HOLD and shared GPU lock before any snapshot/new run.
            // An unresolved prior candidate marker cannot be bypassed by reuse or recopy.
            using var hold=P0ThreeShotAcceptanceGate.RequireRecoveryHoldAtPath(P0ThreeShotAcceptanceGate.DefaultPath);
            var journal=new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            using var gpu=journal.AcquireGpu();
            journal.RequireCandidateRuntimeAdmission(gpu,expectedSha);
            using var security=diagnosticHistory
                ? await PreparedDirectorReviewedHostSecurityLease.OpenDiagnosticHistoryAsync(reviewedPin!,reviewedPinSha!,expectedSha,executable.Sha256,
                    snapshotRoot!,root,journal,gpu,ct).ConfigureAwait(false)
                : cleanStopSuccessor
                ? await PreparedDirectorReviewedHostSecurityLease.OpenSuccessorAsync(reviewedPin!,reviewedPinSha!,expectedSha,executable.Sha256,
                    snapshotRoot!,root,journal,gpu,ct).ConfigureAwait(false)
                : reviewedPin is null?null:await PreparedDirectorReviewedHostSecurityLease.OpenReviewedAsync(
                    reviewedPin,reviewedPinSha!,expectedSha,executable.Sha256,snapshotRoot!,root,ct).ConfigureAwait(false);
            using var pins=await PreparedDirectorRuntimeCandidatePins.OpenAsync(manifest,expectedSha,ct).ConfigureAwait(false);
            stage="private_snapshot";
            root=PreparedDirectorRuntimeCandidatePaths.Local(root);
            using var snapshot=diagnosticHistory
                ? await pins.ReopenDiagnosticSnapshotAsync(snapshotRoot!,ct).ConfigureAwait(false)
                : snapshotRoot is null
                    ? await pins.PrepareSnapshotAsync(root,ct).ConfigureAwait(false)
                    : await pins.ReopenSnapshotAsync(snapshotRoot,ct).ConfigureAwait(false);
            var start=snapshotRoot is null?snapshot.CreateStartInfo()
                :await snapshot.CreateFreshRunAsync(root,ct).ConfigureAwait(false);
            stage="owned_runtime";
            security?.RequireFreshRunRoot(ct);
            var result=await PreparedDirectorOwnedRuntime.ObserveCandidateAsync(pins,snapshot,start,root,journal,gpu,ct,security).ConfigureAwait(false);
            stage="private_observation";
            await executable.RequireCurrentAsync(ct).ConfigureAwait(false);result["build_sha256"]=executable.Sha256;
            result["snapshot_reused"]=snapshotRoot is not null;
            if(security is not null)result["reviewed_host_security_pin_sha256"]=security.PinSha256;
            await PreparedDirectorOwnedRuntime.WritePrivateAsync(Path.Combine(root,"candidate-observation.json"),
                CanonicalJson.Serialize(result),ct).ConfigureAwait(false);
            Console.Out.WriteLine("PREPARED_DIRECTOR_RUNTIME_CANDIDATE=OBSERVED; REVIEW_REQUIRED; NO_POST; NO_ENROLLMENT");
            return 0;
        }
        catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException)
        {
            Console.Error.WriteLine($"PREPARED_DIRECTOR_RUNTIME_CANDIDATE=HELD; STAGE={stage}; HRESULT=0x{error.HResult:X8}; NO_POST; NO_ENROLLMENT");
            return 3;
        }
    }
}
// The same owned startup mechanism is the future P0 runtime provider boundary. The candidate
// route observes and shuts it down; it has no transition into production or a generic client.
internal static class PreparedDirectorOwnedRuntime
{
    private const string Waiting="PREPARED_DIRECTOR_RUNTIME_WAITING";
    private const int MaxPipeCharacters=1<<20;
    private const int MaxPythonObservation=2<<20;
    private static readonly TimeSpan StartupBudget=TimeSpan.FromMinutes(4);
    private static readonly TimeSpan StopBudget=TimeSpan.FromSeconds(10);

    internal static async Task<JsonObject> ObserveCandidateAsync(PreparedDirectorRuntimeCandidatePins pins,
        PreparedDirectorRuntimeSnapshot snapshot,ProcessStartInfo start,string runRoot,ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu,CancellationToken ct,
        PreparedDirectorReviewedHostSecurityLease? security=null)
    {
        gpu.RequireOwnedBy(journal);pins.RequirePrivateModelPins(ct);security?.RequireFreshRunRoot(ct);
        PreparedDirectorRuntimeNetworkOwnership.RequirePortsIdle();
        snapshot.RequireExpectedInterpreterImage();start=snapshot.RequireRunBinding(start,runRoot,ct);var runId=Guid.NewGuid().ToString("D");
        using var intent=journal.BeginPreparedDirectorRuntime(gpu,runId,snapshot.ManifestSha256,null);
        security?.BindAbortContinuationIntent(intent,ct);
        using var job=WindowsProcessJob.TryCreateSingleProcess()??throw new InvalidDataException("PREPARED_DIRECTOR_JOB_UNVERIFIED");
        _=job.RequireSingleProcessLimits();
        var elapsed=Stopwatch.StartNew();
        var progress=new PreparedDirectorStartupProgress(()=>elapsed.ElapsedMilliseconds);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(StartupBudget);
        progress.Mark(PreparedDirectorStartupProgress.Checkpoint.DeadlineStarted);
        using var stopped=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var pipeStop=new CancellationTokenSource();
        using var process=new Process{StartInfo=start};
        var stdout=new PipeCapture();var stderr=new PipeCapture();
        Task? outputTask=null,errorTask=null,monitor=null;OwnedGuard? guard=null;
        var stage="prestart";var started=false;var adopted=false;var identityRecorded=false;
        JsonObject? result=null;Exception? failure=null;
        var stopPointRecorded=false;var deadlineAtStop=false;var callerAtStop=false;
        void RecordStopRequest()
        {
            if(stopPointRecorded)return;
            stopPointRecorded=true;progress.Mark(PreparedDirectorStartupProgress.Checkpoint.StopRequested);
            deadlineAtStop=deadline.IsCancellationRequested;callerAtStop=ct.IsCancellationRequested;
            // This is observation before our explicit stop, not an invented time of cancellation.
            if(stopped.IsCancellationRequested)progress.Mark(PreparedDirectorStartupProgress.Checkpoint.CancellationObserved);
        }
        try
        {
            security?.SetStartupProgress(progress);
            gpu.RequireOwnedBy(journal);PreparedDirectorRuntimeNetworkOwnership.RequirePortsIdle();security?.RequireFreshRunRoot(ct);
            intent.MarkStartIssued();stage="start_issued";progress.Mark(PreparedDirectorStartupProgress.Checkpoint.StartIssued);
            security?.RequireCurrent(ct);security?.RequireSuccessorPreStartCurrent(ct);
            if(snapshot.InstalledLayout)_=snapshot.RequireRunBinding(process.StartInfo,runRoot,ct);
            if(!process.Start())throw new InvalidDataException("PREPARED_DIRECTOR_RUNTIME_START_FAILED");
            started=true;progress.Mark(PreparedDirectorStartupProgress.Checkpoint.ChildStarted);
            _=process.SafeHandle;var creation=process.StartTime.ToUniversalTime().ToFileTimeUtc();
            intent.RecordOwnedProcess(process.Id,creation);identityRecorded=true;
            progress.Mark(PreparedDirectorStartupProgress.Checkpoint.IdentityRecorded);
            errorTask=stderr.ReadAsync(process.StandardError,pipeStop.Token);
            stage="before_permit";guard=new OwnedGuard(process,job,snapshot,creation,journal,gpu,security,progress);
            guard.Adopt();
            adopted=true;progress.Mark(PreparedDirectorStartupProgress.Checkpoint.JobAdopted);
            guard.Check(observeModules:false);
            monitor=guard.MonitorAsync(stopped);
            using var prepermit=CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);prepermit.CancelAfter(TimeSpan.FromSeconds(15));
            var marker=await PreparedDirectorRuntimePipe.ReadMarkerAsync(process.StandardOutput,128,prepermit.Token).ConfigureAwait(false);
            Require(marker==Waiting);progress.Mark(PreparedDirectorStartupProgress.Checkpoint.WaitingReceived);
            guard.Check(observeModules:true);guard.RequireInterpreterImage();
            outputTask=stdout.ReadAsync(process.StandardOutput,pipeStop.Token);
            stage="permit";progress.Mark(PreparedDirectorStartupProgress.Checkpoint.PermitChecksStarted);
            guard.Check(observeModules:true);gpu.RequireOwnedBy(journal);
            pins.RequirePrivateModelPins(stopped.Token);snapshot.Recheck(stopped.Token);
            guard.Check(observeModules:true);
            if(snapshot.InstalledLayout)snapshot.Recheck(stopped.Token);
            guard.Advance(PreparedDirectorRuntimePhase.Startup);
            progress.Mark(PreparedDirectorStartupProgress.Checkpoint.PermitChecksCompleted);
            await process.StandardInput.BaseStream.WriteAsync("G"u8.ToArray(),stopped.Token).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(stopped.Token).ConfigureAwait(false);
            progress.Mark(PreparedDirectorStartupProgress.Checkpoint.GFlushed);
            stage="listener";
            while(!guard.HasListener())
            {
                CheckPipes(outputTask,errorTask);stopped.Token.ThrowIfCancellationRequested();
                await Task.Delay(100,stopped.Token).ConfigureAwait(false);
            }
            progress.Mark(PreparedDirectorStartupProgress.Checkpoint.ListenerObserved);
            guard.Advance(PreparedDirectorRuntimePhase.Ready);
            stage="owned_readiness";
            await using(var client=ComfyProductionClient.CreatePreparedReadiness())
            {
                PreparedDirectorRendererReadiness.RequireIdleQueue(await client.ReadPreparedQueueAsync(guard.CheckReady,stopped.Token).ConfigureAwait(false));
                var stats=PreparedDirectorRendererReadiness.MeasureSystemStats(await client.ReadPreparedSystemStatsAsync(guard.CheckReady,stopped.Token).ConfigureAwait(false));
                var verified=new JsonArray();
                foreach(var node in PreparedDirectorRendererReadiness.RequiredStockNodes())
                {
                    CheckPipes(outputTask,errorTask);
                    var raw=await client.ReadPreparedNodeInfoAsync(node,guard.CheckReady,stopped.Token).ConfigureAwait(false);
                    PreparedDirectorRendererReadiness.RequireStockNodeInfo(node,raw);verified.Add(node);
                }
                stage="actual_import_origins";
                guard.Check(observeModules:true);
                await process.StandardInput.BaseStream.WriteAsync("M"u8.ToArray(),stopped.Token).ConfigureAwait(false);
                await process.StandardInput.BaseStream.FlushAsync(stopped.Token).ConfigureAwait(false);
                process.StandardInput.Close();
                var python=await ObservePythonAsync(snapshot,runRoot,guard,outputTask,errorTask,stopped.Token).ConfigureAwait(false);
                stage="actual_native_modules";
                guard.Check(observeModules:true);
                var native=await guard.MeasureObservedNativeAsync(stopped.Token).ConfigureAwait(false);
                guard.Check(observeModules:true);guard.RequireSameObservedNative(native);
                PreparedDirectorRendererReadiness.RequireIdleQueue(await client.ReadPreparedQueueAsync(guard.CheckReady,stopped.Token).ConfigureAwait(false));
                pins.RequirePrivateModelPins(stopped.Token);snapshot.Recheck(stopped.Token);
                guard.Check(observeModules:true);guard.RequireSameObservedNative(native);CheckPipes(outputTask,errorTask);
                result=new JsonObject{
                    ["schema"]="picotoopet.prepared-director-runtime-observation/1",["candidate_only"]=true,
                    ["state"]="CONTROLLED_STARTUP_OBSERVED_REVIEW_REQUIRED",["runtime_readiness_verified"]=false,
                    ["enrollment_allowed"]=false,["render_or_post_allowed"]=false,
                    ["manifest_sha256"]=snapshot.ManifestSha256,["renderer_contract_sha256"]=PreparedDirectorGraphBinding.RendererContractSha256(),
                    ["run_id"]=runId,["process_id"]=process.Id,["process_creation_filetime"]=creation,
                    ["stats"]=stats,["stock_node_names"]=verified,["python_module_origins"]=python,["native_module_identities"]=native,
                    ["queue_observed_idle"]=true,["endpoint_and_job_sampling_only"]=true,
                    ["no_prompt_sent"]=true,["no_project_media"]=true,["clean_stop_verified"]=false};
                // Final complete ownership sample precedes intentional parent socket close
                // and immediate own-process stop; do not mistake our own FIN for a foreign peer.
                RecordStopRequest();stopped.Cancel();Require(await JoinAsync(monitor).ConfigureAwait(false) && !guard.Failed && !guard.ExitedBeforeStop);
            }
        }
        catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException){failure=error;}
        finally
        {
            RecordStopRequest();stopped.Cancel();
            // Terminate only the process whose own handle we retained (or its proven strict job).
            // An unverified child, endpoint, identity or accounting observation retains the marker.
            var clean=false;
            try
            {
                if(started)
                {
                    if(adopted)job.Terminate();
                    else if(!process.HasExited)process.Kill(entireProcessTree:false);
                    using var stopTimeout=new CancellationTokenSource(StopBudget);
                    await process.WaitForExitAsync(stopTimeout.Token).ConfigureAwait(false);
                    progress.Mark(PreparedDirectorStartupProgress.Checkpoint.ChildExitConfirmed);
                    clean=adopted && identityRecorded && process.HasExited
                        && await job.WaitUntilEmptyAsync(StopBudget).ConfigureAwait(false)
                        && job.RequireActiveProcessCount()==0 && job.RequireTotalProcessCount()==1 && job.RequireTerminatedProcessCount()==0;
                    PreparedDirectorRuntimeNetworkOwnership.RequirePortsIdle();
                }
            }
            catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException)
            {failure??=error;clean=false;}
            // Await teardown of our monitor and bounded readers. Closed pipe/cancellation is not
            // interpreted as renderer failure or new authority. The marker is retired only if
            // every actual ownership check was trustworthy and strict stop was established.
            var monitorJoined=await JoinAsync(monitor).ConfigureAwait(false);
            if(monitor is not null && monitorJoined)progress.Mark(PreparedDirectorStartupProgress.Checkpoint.MonitorJoined);
            if(!monitorJoined)guard?.RecordMonitorJoinFailure();
            var outputClean=await JoinAsync(outputTask).ConfigureAwait(false);
            var errorClean=await JoinAsync(errorTask).ConfigureAwait(false);
            pipeStop.Cancel();
            // Failure or truncation is never successful observation. A hung reader
            // may not be mistaken for actual pipe teardown or a safe marker retirement.
            if(!outputClean || !errorClean || stdout.Truncated || stderr.Truncated)
                failure??=new InvalidDataException("PREPARED_DIRECTOR_RUNTIME_PIPE_UNVERIFIED");
            var outputJoined=await JoinAsync(outputTask,allowCancellation:true).ConfigureAwait(false);
            var errorJoined=await JoinAsync(errorTask,allowCancellation:true).ConfigureAwait(false);
            var pipesJoined=outputJoined & errorJoined;
            if(outputTask is not null && outputJoined)progress.Mark(PreparedDirectorStartupProgress.Checkpoint.StdoutJoined);
            if(errorTask is not null && errorJoined)progress.Mark(PreparedDirectorStartupProgress.Checkpoint.StderrJoined);
            if(!pipesJoined)
                pipesJoined=(outputTask is null || outputTask.IsCompleted) && (errorTask is null || errorTask.IsCompleted);
            if(clean&&snapshot.InstalledLayout)
            {
                // A late unlisted ordinary leaf is unverified custody, even on
                // startup failure. Sampling is not a filesystem sandbox.
                try{snapshot.Recheck(CancellationToken.None);}
                catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException)
                {failure??=error;clean=false;}
            }
            if(clean && guard is not null && !guard.Failed && monitorJoined && pipesJoined)
            {
                try{gpu.RequireOwnedBy(journal);intent.CompleteAfterVerifiedStop();progress.Mark(PreparedDirectorStartupProgress.Checkpoint.MarkerRetired);}
                catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException)
                {failure??=error;clean=false;}
            }
            else clean=false;
            if(clean && result is not null && failure is null && guard is not null && !guard.ExitedBeforeStop)result["clean_stop_verified"]=true;
            else
            {
                result=null;
                failure??=new InvalidDataException("PREPARED_DIRECTOR_RUNTIME_STOP_UNVERIFIED");
            }
            progress.Mark(PreparedDirectorStartupProgress.Checkpoint.CleanupFinished);
            security?.SetStartupProgress(null);
            // Extra numeric evidence is independent of the existing safety receipt/result.
            // A missing/unwritable report never changes guard, cleanup or readiness decisions.
            try{_=progress.Freeze(monitor is not null && monitorJoined,deadlineAtStop,callerAtStop);}
            catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException){}
            // Private bounded diagnostic only. Never copy raw interpreter output into
            // console, a Core proof, or public CI. The candidate root is exclusively new.
            try
            {
                Require((outputTask is null || outputTask.IsCompleted) && (errorTask is null || errorTask.IsCompleted));
                var receipt=new JsonObject{["schema"]="picotoopet.prepared-director-runtime-diagnostic/1",
                    ["stage"]=stage,["clean_stop_verified"]=clean,["guard_failed"]=guard?.Failed??true,
                    ["guard_first_failure"]=guard?.CopyFirstFailure(),
                    ["hresult"]=failure?.HResult??0,["stdout_characters"]=stdout.Count,["stderr_characters"]=stderr.Count,
                    ["stdout_truncated"]=stdout.Truncated,["stderr_truncated"]=stderr.Truncated,
                    ["candidate_only"]=true,["no_post"]=true,["enrollment_allowed"]=false};
                await WritePrivateAsync(Path.Combine(runRoot,"candidate-diagnostic.json"),CanonicalJson.Serialize(receipt),CancellationToken.None).ConfigureAwait(false);
                await WritePrivateAsync(Path.Combine(runRoot,"candidate-stdout-private.txt"),stdout.Bytes(),CancellationToken.None).ConfigureAwait(false);
                await WritePrivateAsync(Path.Combine(runRoot,"candidate-stderr-private.txt"),stderr.Bytes(),CancellationToken.None).ConfigureAwait(false);
            }
            catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException){failure??=error;}
            _=await progress.TryWriteFrozenAsync(runRoot,WritePrivateAsync).ConfigureAwait(false);
            if(snapshot.DiagnosticOnly)
            {
                // Do not read the mutable capture until the actual stderr task
                // ended. Any unjoined/truncated/faulted stream is invalid evidence.
                var captured=errorTask is not null&&errorTask.IsCompleted&&errorJoined;
                await PreparedDirectorBootstrapMilestones.TryWriteAsync(runRoot,captured?stderr.Text():string.Empty,
                    !captured||!errorClean||stderr.Truncated,WritePrivateAsync).ConfigureAwait(false);
            }
        }
        if(failure is not null || result is null)throw new InvalidDataException("PREPARED_DIRECTOR_RUNTIME_CANDIDATE_HELD",failure);
        return result;
    }

    private static void CheckPipes(Task output,Task error)
    {
        if(output.IsCompleted||error.IsCompleted)
            throw new InvalidDataException("PREPARED_DIRECTOR_RUNTIME_PIPE_STOPPED");
    }
    private static async Task<bool> JoinAsync(Task? task,bool allowCancellation=false)
    {
        if(task is null)return true;
        try{await task.WaitAsync(StopBudget).ConfigureAwait(false);return true;}
        catch(OperationCanceledException)when(allowCancellation && task.IsCanceled){return true;}
        catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException){return false;}
    }
    internal static async Task WritePrivateAsync(string path,byte[] bytes,CancellationToken ct)
    {
        using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,8192,FileOptions.WriteThrough);
        await file.WriteAsync(bytes,ct).ConfigureAwait(false);file.Flush(flushToDisk:true);
    }

    private static async Task<JsonObject> ObservePythonAsync(PreparedDirectorRuntimeSnapshot snapshot,string runRoot,OwnedGuard guard,Task output,Task error,CancellationToken ct)
    {
        var path=Path.Combine(runRoot,"python-module-observation.json");
        while(!PreparedDirectorRuntimeCandidatePins.PathExists(path))
        {
            guard.CheckReady();CheckPipes(output,error);ct.ThrowIfCancellationRequested();await Task.Delay(100,ct).ConfigureAwait(false);
        }
        using var scope=new RuntimeFileScope();
        var pin=scope.Pin(path,scope.DirectoryFor(runRoot),1,MaxPythonObservation);
        var bytes=await pin.ReadBytesAsync(MaxPythonObservation,ct).ConfigureAwait(false);
        using var doc=PreparedDirectorJson.Parse(bytes,MaxPythonObservation);FinalVideoQaMediaProbe.RejectDuplicates(doc.RootElement);
        var value=doc.RootElement;PreparedDirectorJson.Exact(value,"path","pycache_prefix","site_loaded","dont_write_bytecode","modules");
        Require(value.GetProperty("site_loaded").ValueKind==JsonValueKind.False && value.GetProperty("dont_write_bytecode").ValueKind==JsonValueKind.True
            && string.Equals(Local(PreparedDirectorJson.Text(value,"pycache_prefix")),Path.Combine(runRoot,"cache","pycache"),StringComparison.OrdinalIgnoreCase));
        var search=value.GetProperty("path");Require(search.ValueKind==JsonValueKind.Array && search.GetArrayLength() is >=5 and <=64);
        foreach(var directory in search.EnumerateArray())snapshot.RequirePrivateDirectory(Local(directory.GetString()!));
        snapshot.RequireInstalledPythonPath(search.EnumerateArray().Select(static directory=>directory.GetString()!));
        var rows=value.GetProperty("modules");Require(rows.ValueKind==JsonValueKind.Array && rows.GetArrayLength() is >=1 and <=10000);
        var names=new HashSet<string>(StringComparer.Ordinal);var identities=new JsonArray();var withoutFile=0;
        foreach(var row in rows.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();PreparedDirectorJson.Exact(row,"name","file","paths");
            var name=PreparedDirectorJson.Text(row,"name");Require(name.Length is >=1 and <=512 && name!="site" && names.Add(name));
            var file=row.GetProperty("file");var paths=row.GetProperty("paths");
            Require(paths.ValueKind==JsonValueKind.Array && paths.GetArrayLength()<=64);
            foreach(var directory in paths.EnumerateArray())snapshot.RequirePrivateDirectory(Local(directory.GetString()!));
            if(file.ValueKind==JsonValueKind.Null){withoutFile++;continue;}
            var origin=Local(file.GetString()!);Require(snapshot.TryRequirePrivateModule(origin,out var sha));
            identities.Add(new JsonObject{["module"]=name,["path"]=Path.GetRelativePath(snapshot.Root,origin).Replace('\\','/'),["sha256"]=sha});
        }
        Require(names.Contains("torch") && names.Contains("yaml") && identities.Count>0);
        guard.CheckReady();
        return new JsonObject{["observed_module_count"]=names.Count,["no_file_module_count"]=withoutFile,
            ["private_file_origins"]=identities,["observed_site_absent"]=true,["not_a_complete_import_attestation"]=true};
    }

    private sealed class PipeCapture
    {
        private readonly StringBuilder _value=new();
        internal int Count=>_value.Length;
        internal bool Truncated{get;private set;}
        internal async Task ReadAsync(TextReader reader,CancellationToken ct)
        {
            var buffer=new char[4096];
            while(true)
            {
                var count=await reader.ReadAsync(buffer.AsMemory(),ct).ConfigureAwait(false);if(count==0)return;
                var remaining=MaxPipeCharacters-_value.Length;
                if(count>remaining)
                {
                    _value.Append(buffer,0,remaining);Truncated=true;
                    throw new InvalidDataException("PREPARED_DIRECTOR_RUNTIME_PIPE_LIMIT");
                }
                _value.Append(buffer,0,count);
            }
        }
        internal byte[] Bytes()=>Encoding.UTF8.GetBytes(_value.ToString());
        internal string Text()=>_value.ToString();
    }

    // Only observations from the retained owned PID. Windows/driver files are measured
    // as candidate identities, not automatically made part of a runtime trust allowlist.
    private sealed class OwnedGuard(Process process,WindowsProcessJob job,PreparedDirectorRuntimeSnapshot snapshot,long creation,
        ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu,PreparedDirectorReviewedHostSecurityLease? security,
        PreparedDirectorStartupProgress progress)
    {
        private readonly object _lock=new();
        private readonly HashSet<string> _observed=new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _caseAliasedPrivate=new(StringComparer.Ordinal);
        private readonly PreparedDirectorRuntimeGuardEvidence _evidence=new();
        private PreparedDirectorRuntimePhase _phase=PreparedDirectorRuntimePhase.BeforePermit;
        private bool _failed,_exitedBeforeStop;
        internal bool Failed{get{lock(_lock)return _failed;}}
        internal bool ExitedBeforeStop{get{lock(_lock)return _exitedBeforeStop;}}
        internal JsonObject? CopyFirstFailure()=>_evidence.CopyFirst();
        private void Fail(string stage,Exception error,JsonObject? actual)
        {
            lock(_lock)
            {
                _failed=true;
                // A diagnostic shape error cannot swallow or replace the original failure.
                try{_evidence.Record(stage,error.HResult,actual);}
                catch(InvalidDataException){_evidence.Record(stage,error.HResult,null);}
            }
        }
        internal void RecordMonitorJoinFailure()=>Fail("monitor_join",new InvalidDataException("PREPARED_DIRECTOR_MONITOR_UNVERIFIED"),null);
        private static void ChildFacts(JsonObject facts,uint pid,uint parent,string? basename)
        {
            facts["observed_pid"]=pid;facts["observed_parent_pid"]=parent;
            PreparedDirectorRuntimeGuardEvidence.AddIdentity(facts,"observed_basename",basename);
        }
        private static void MergeFacts(JsonObject facts,JsonObject observed)
        {
            foreach(var pair in observed)facts[pair.Key]=pair.Value?.DeepClone();
        }

        internal void Adopt()
        {
            lock(_lock)
            {
                var stage="job_adopt";var facts=new JsonObject();
                try
                {
                    Require(job.AdoptSingleObserved(process,(pid,parent,name)=>
                    {stage="child_identity";ChildFacts(facts,pid,parent,name);}));
                }
                catch(Exception error){Fail(stage,error,facts);throw;}
            }
        }
        internal void Advance(PreparedDirectorRuntimePhase phase)
        {
            lock(_lock)
            {
                try{Require(!_failed && (int)phase>(int)_phase);_phase=phase;}
                catch(Exception error){Fail("phase_transition",error,null);throw;}
            }
        }
        internal bool HasListener()
        {
            Check(observeModules:false);
            lock(_lock)
            {
                var stage="listener_owner";var facts=new JsonObject();
                try
                {
                    return PreparedDirectorRuntimeNetworkOwnership.HasOwnedListenerObserved(process.Id,(reason,row)=>
                    {stage=reason;MergeFacts(facts,row);});
                }
                catch(Exception error){Fail(stage,error,facts);throw;}
            }
        }
        internal void CheckReady()=>Check(observeModules:false);
        internal void Check(bool observeModules)
        {
            using var measurement=progress.Measure(PreparedDirectorStartupProgress.MeasureKind.GuardCheck);
            lock(_lock)
            {
                var stage="gpu_lease";var facts=new JsonObject();
                try
                {
                    Require(!_failed);gpu.RequireOwnedBy(journal);
                    stage="process_identity";process.Refresh();facts["process_id"]=process.Id;
                    var exited=process.HasExited;
                    stage="job_accounting";
                    var accounting=job.RequireSingleProcessAccounting();
                    facts["job_active"]=accounting.Active;facts["job_total"]=accounting.Total;
                    facts["job_limit_terminated"]=accounting.LimitTerminated;
                    if(exited && accounting.Total==1 && accounting.LimitTerminated==0)
                    {_exitedBeforeStop=true;throw new OwnedExitedException();}
                    stage="process_identity";Require(!exited);
                    var actualCreation=process.StartTime.ToUniversalTime().ToFileTimeUtc();
                    if(actualCreation>0)facts["creation_filetime"]=actualCreation;
                    var image=process.MainModule?.FileName;
                    if(actualCreation!=creation||!StringComparer.OrdinalIgnoreCase.Equals(image,snapshot.PythonExecutable))
                    {
                        PreparedDirectorRuntimeGuardEvidence.AddIdentity(facts,"observed_path",image);Require(false);
                    }
                    stage="job_accounting";Require(accounting.Active==1&&accounting.Total==1&&accounting.LimitTerminated==0);
                    stage="job_limits";var limits=job.RequireSingleProcessLimits();
                    facts["job_limit_flags"]=limits.LimitFlags;facts["job_active_limit"]=limits.ActiveLimit;
                    stage="child_table";WindowsProcessJob.RequireNoObservedChildWithEvidence(process.Id,(pid,parent,name)=>
                    {stage="child_identity";ChildFacts(facts,pid,parent,name);});
                    stage="endpoint_table";PreparedDirectorRuntimeNetworkOwnership.RequireOwnedObserved(process.Id,_phase,(reason,row)=>
                    {stage=reason;MergeFacts(facts,row);});
                    if(_phase!=PreparedDirectorRuntimePhase.BeforePermit)
                    {
                        stage="endpoint_peer";PreparedDirectorRuntimeNetworkOwnership.RequireCandidateParentPeerObserved(process.Id,Environment.ProcessId,(reason,row)=>
                        {stage=reason;MergeFacts(facts,row);});
                    }
                    if(observeModules){stage="module_inventory";ObserveModules(ref stage,facts);}
                }
                catch(OwnedExitedException){throw;}
                catch(Exception error){Fail(stage,error,facts);throw;}
            }
        }
        internal void RequireInterpreterImage()
        {
            lock(_lock)
            {
                var gui=_observed.Contains(snapshot.PythonExecutable);
                var dll=_observed.Contains(snapshot.PythonNativeDll);
                if(!gui||!dll)
                {
                    var error=new InvalidDataException("PREPARED_DIRECTOR_INTERPRETER_IMAGE_UNVERIFIED");
                    Fail("interpreter_image",error,new JsonObject{["module_count"]=_observed.Count,
                        ["expected_image_observed"]=gui,["expected_dll_observed"]=dll});throw error;
                }
            }
        }
        internal async Task MonitorAsync(CancellationTokenSource stop)
        {
            var counter=0;
            try
            {
                while(!stop.IsCancellationRequested)
                {Check(observeModules:counter++%10==0);await Task.Delay(100,stop.Token).ConfigureAwait(false);}
            }
            catch(OperationCanceledException)when(stop.IsCancellationRequested){}
            catch(OwnedExitedException){stop.Cancel();}
            catch{stop.Cancel();throw;}
        }
        private sealed class OwnedExitedException : IOException {}
        private static bool IsObservedWindowsPath(string path)
        {
            var windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return path.StartsWith(Path.Combine(windows,"System32")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(Path.Combine(windows,"WinSxS")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
        }
        private void ObserveModules(ref string stage,JsonObject facts)
        {
            if(security is not null)
            {
                stage="module_scope";PreparedDirectorRuntimeGuardEvidence.AddIdentity(facts,"observed_path",security.ModulePath);
                security.RequireCurrent(CancellationToken.None);
                facts.Remove("observed_path");facts.Remove("identity_unavailable");
            }
            var sawReviewed=false;
            var seenPrivate=snapshot.InstalledLayout?new HashSet<string>(StringComparer.Ordinal):null;
            foreach(ProcessModule module in process.Modules)
            {
                facts["module_count"]=_observed.Count;stage="module_scope";
                var observed=module.FileName;
                PreparedDirectorRuntimeGuardEvidence.AddIdentity(facts,"observed_path",observed);
                var path=Local(observed);
                var privateModule=snapshot.TryRequirePrivateModule(path,out _);
                if(snapshot.InstalledLayout&&(!privateModule||_caseAliasedPrivate.Contains(path)))
                {
                    var address=unchecked((ulong)module.BaseAddress.ToInt64());
                    if(snapshot.TryRequireInstalledMappedPrivateModule(observed,process,address,out var selected))
                    {
                        Require(!privateModule||selected==path);
                        if(!privateModule)_caseAliasedPrivate.Add(selected);
                        path=selected;privateModule=true;
                    }
                    else Require(!privateModule);
                }
                if(privateModule&&seenPrivate is not null)Require(seenPrivate.Add(path));
                if(!privateModule&&!IsObservedWindowsPath(path))
                {
                    Require(security is not null&&path==security.ModulePath&&!sawReviewed);
                    var address=unchecked((ulong)module.BaseAddress.ToInt64());
                    security!.RequireObservedModule(path,address,PreparedDirectorReviewedHostSecurityLease.MeasureMappedImage(process,address),CancellationToken.None);
                    sawReviewed=true;
                }
                facts.Remove("observed_path");facts.Remove("identity_unavailable");
                stage="module_inventory";_observed.Add(path);facts["module_count"]=_observed.Count;Require(_observed.Count<=1024);
            }
            if(security is not null&&_observed.Contains(security.ModulePath)&&!sawReviewed)
            {
                stage="module_scope";PreparedDirectorRuntimeGuardEvidence.AddIdentity(facts,"observed_path",security.ModulePath);Require(false);
            }
            Require(_observed.Count>0);
        }
        internal async Task<JsonArray> MeasureObservedNativeAsync(CancellationToken ct)
        {
            string[] observed;lock(_lock)observed=_observed.OrderBy(static path=>path,StringComparer.Ordinal).ToArray();
            var rows=new JsonArray();long total=0;string? observedPath=null;
            try
            {
                foreach(var path in observed)
                {
                    ct.ThrowIfCancellationRequested();observedPath=path;
                    if(snapshot.TryRequirePrivateModule(path,out var sha))
                    {
                        if(snapshot.InstalledLayout)lock(_lock)
                        {
                            if(_caseAliasedPrivate.Contains(path))
                            {
                                // Re-observe the actual retained child, not the
                                // earlier accepted spelling or image allocation.
                                process.Refresh();Require(!process.HasExited);
                                var matching=process.Modules.Cast<ProcessModule>()
                                    .Where(m=>StringComparer.OrdinalIgnoreCase.Equals(m.FileName,path)).Take(2).ToArray();
                                Require(matching.Length==1);
                                var address=unchecked((ulong)matching[0].BaseAddress.ToInt64());
                                Require(snapshot.TryRequireInstalledMappedPrivateModule(matching[0].FileName,process,address,out var selected)
                                    &&selected==path);
                            }
                        }
                        rows.Add(new JsonObject{["path"]=Path.GetRelativePath(snapshot.Root,path).Replace('\\','/'),
                            ["scope"]="private_snapshot",["sha256"]=sha});continue;
                    }
                    if(security is not null&&path==security.ModulePath)
                    {
                        lock(_lock)
                        {
                            // Re-enumerate the actual retained child, not a stale module-list
                            // name, and re-query the actual image allocation before measurement.
                            process.Refresh();Require(!process.HasExited);
                            var matching=process.Modules.Cast<ProcessModule>().Where(m=>m.FileName==path).ToArray();
                            Require(matching.Length==1);
                            var address=unchecked((ulong)matching[0].BaseAddress.ToInt64());
                            security.RequireObservedModule(path,address,PreparedDirectorReviewedHostSecurityLease.MeasureMappedImage(process,address),ct);
                            var row=security.MeasureObservedModule(ct);Require(row is not null);rows.Add(row);
                        }
                        continue;
                    }
                    Require(IsObservedWindowsPath(path));
                    // System-managed DLLs may be hard-linked. This observed identity is deliberately
                    // not treated as an ordinary private file or a new production authorization.
                    var attributes=File.GetAttributes(path);Require((attributes&(FileAttributes.Directory|FileAttributes.ReparsePoint))==0);
                    var before=new FileInfo(path);var length=before.Length;var written=before.LastWriteTimeUtc;
                    Require(length>0 && length<=2L<<30);total=checked(total+length);Require(total<=4L<<30);
                    using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,64<<10,FileOptions.SequentialScan);
                    Require(file.Length==length);
                    var digest=Convert.ToHexStringLower(await SHA256.HashDataAsync(file,ct).ConfigureAwait(false));
                    var after=new FileInfo(path);Require(file.Length==length&&after.Length==length&&after.LastWriteTimeUtc==written);
                    rows.Add(new JsonObject{["path"]=path,["scope"]="observed_windows_not_allowlisted",["bytes"]=length,["sha256"]=digest});
                }
                if(security is not null)Require(rows.Any(row=>row?["scope"]?.GetValue<string>()=="reviewed_host_security_provider"));
                return rows;
            }
            catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
            catch(Exception error)
            {
                var facts=new JsonObject{["module_count"]=rows.Count};
                PreparedDirectorRuntimeGuardEvidence.AddIdentity(facts,"observed_path",observedPath);
                Fail("native_measurement",error,facts);throw;
            }
        }
        internal void RequireSameObservedNative(JsonArray measured)
        {
            lock(_lock)
            {
                if(measured.Count!=_observed.Count)
                {
                    var error=new InvalidDataException("PREPARED_DIRECTOR_NATIVE_MODULE_SET_CHANGED");
                    Fail("module_inventory",error,new JsonObject{["module_count"]=_observed.Count});throw error;
                }
            }
        }
    }
}
