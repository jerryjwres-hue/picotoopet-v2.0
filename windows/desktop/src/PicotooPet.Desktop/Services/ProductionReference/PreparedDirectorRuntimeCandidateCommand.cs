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
    internal static async Task<int> RunAsync(string manifest,string expectedSha,string root,CancellationToken ct)
    {
        using var overall=CancellationTokenSource.CreateLinkedTokenSource(ct);overall.CancelAfter(TimeSpan.FromMinutes(20));
        ct=overall.Token;string stage="process_image";
        try
        {
            using var executable=await CoreWorkerChallengeClient.MeasureProcessImageAsync(ct).ConfigureAwait(false);
            stage="candidate_pins";
            // The current real local GPU HOLD and existing shared journal are required, not changed.
            using var hold=P0ThreeShotAcceptanceGate.RequireRecoveryHoldAtPath(P0ThreeShotAcceptanceGate.DefaultPath);
            using var pins=await PreparedDirectorRuntimeCandidatePins.OpenAsync(manifest,expectedSha,ct).ConfigureAwait(false);
            stage="private_snapshot";
            using var snapshot=await pins.PrepareSnapshotAsync(root,ct).ConfigureAwait(false);
            var journal=new ProductionSubmissionJournal(ProductionSubmissionJournal.DefaultRoot);
            stage="owned_runtime";
            using var gpu=journal.AcquireGpu();
            var result=await PreparedDirectorOwnedRuntime.ObserveCandidateAsync(pins,snapshot,journal,gpu,ct).ConfigureAwait(false);
            stage="private_observation";
            await executable.RequireCurrentAsync(ct).ConfigureAwait(false);result["build_sha256"]=executable.Sha256;
            await PreparedDirectorOwnedRuntime.WritePrivateAsync(Path.Combine(snapshot.Root,"candidate-observation.json"),
                CanonicalJson.Serialize(result),ct).ConfigureAwait(false);
            // The observation is pending review, NOT an enrollment or a permission to render.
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
        PreparedDirectorRuntimeSnapshot snapshot,ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu,CancellationToken ct)
    {
        gpu.RequireOwnedBy(journal);pins.RequirePrivateModelPins(ct);snapshot.Recheck(ct);
        PreparedDirectorRuntimeNetworkOwnership.RequirePortsIdle();
        snapshot.RequireGuiInterpreterImage();var start=snapshot.CreateStartInfo();var runId=Guid.NewGuid().ToString("D");
        using var intent=journal.BeginPreparedDirectorRuntime(gpu,runId,snapshot.ManifestSha256,null);
        using var job=WindowsProcessJob.TryCreateSingleProcess()??throw new InvalidDataException("PREPARED_DIRECTOR_JOB_UNVERIFIED");
        _=job.RequireSingleProcessLimits();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(StartupBudget);
        using var stopped=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var pipeStop=new CancellationTokenSource();
        using var process=new Process{StartInfo=start};
        var stdout=new PipeCapture();var stderr=new PipeCapture();
        Task? outputTask=null,errorTask=null,monitor=null;OwnedGuard? guard=null;
        var stage="prestart";var started=false;var adopted=false;var identityRecorded=false;
        JsonObject? result=null;Exception? failure=null;
        try
        {
            gpu.RequireOwnedBy(journal);PreparedDirectorRuntimeNetworkOwnership.RequirePortsIdle();
            intent.MarkStartIssued();stage="start_issued";
            if(!process.Start())throw new InvalidDataException("PREPARED_DIRECTOR_RUNTIME_START_FAILED");
            started=true;
            _=process.SafeHandle;var creation=process.StartTime.ToUniversalTime().ToFileTimeUtc();
            intent.RecordOwnedProcess(process.Id,creation);identityRecorded=true;
            errorTask=stderr.ReadAsync(process.StandardError,pipeStop.Token);
            stage="before_permit";guard=new OwnedGuard(process,job,snapshot,creation,journal,gpu);
            if(!job.AdoptSingle(process))throw new InvalidDataException("PREPARED_DIRECTOR_JOB_UNVERIFIED");
            adopted=true;
            guard.Check(observeModules:false);
            monitor=guard.MonitorAsync(stopped);
            using var prepermit=CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);prepermit.CancelAfter(TimeSpan.FromSeconds(15));
            var marker=await PreparedDirectorRuntimePipe.ReadMarkerAsync(process.StandardOutput,128,prepermit.Token).ConfigureAwait(false);
            Require(marker==Waiting);guard.Check(observeModules:true);guard.RequireInterpreterImage();
            outputTask=stdout.ReadAsync(process.StandardOutput,pipeStop.Token);
            stage="permit";
            guard.Check(observeModules:true);gpu.RequireOwnedBy(journal);
            pins.RequirePrivateModelPins(stopped.Token);snapshot.Recheck(stopped.Token);
            guard.Check(observeModules:true);guard.Advance(PreparedDirectorRuntimePhase.Startup);
            await process.StandardInput.BaseStream.WriteAsync("G"u8.ToArray(),stopped.Token).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(stopped.Token).ConfigureAwait(false);
            stage="listener";
            while(!guard.HasListener())
            {
                CheckPipes(outputTask,errorTask);stopped.Token.ThrowIfCancellationRequested();
                await Task.Delay(100,stopped.Token).ConfigureAwait(false);
            }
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
                var python=await ObservePythonAsync(snapshot,guard,outputTask,errorTask,stopped.Token).ConfigureAwait(false);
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
                stopped.Cancel();Require(await JoinAsync(monitor).ConfigureAwait(false) && !guard.Failed && !guard.ExitedBeforeStop);
            }
        }
        catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException){failure=error;}
        finally
        {
            stopped.Cancel();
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
            var outputClean=await JoinAsync(outputTask).ConfigureAwait(false);
            var errorClean=await JoinAsync(errorTask).ConfigureAwait(false);
            pipeStop.Cancel();
            // Failure or truncation is never successful observation. A hung reader
            // may not be mistaken for actual pipe teardown or a safe marker retirement.
            if(!outputClean || !errorClean || stdout.Truncated || stderr.Truncated)
                failure??=new InvalidDataException("PREPARED_DIRECTOR_RUNTIME_PIPE_UNVERIFIED");
            var pipesJoined=await JoinAsync(outputTask,allowCancellation:true).ConfigureAwait(false)
                & await JoinAsync(errorTask,allowCancellation:true).ConfigureAwait(false);
            if(!pipesJoined)
                pipesJoined=(outputTask is null || outputTask.IsCompleted) && (errorTask is null || errorTask.IsCompleted);
            if(clean && guard is not null && !guard.Failed && monitorJoined && pipesJoined)
            {
                try{gpu.RequireOwnedBy(journal);intent.CompleteAfterVerifiedStop();}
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
            // Private bounded diagnostic only. Never copy raw interpreter output into
            // console, a Core proof, or public CI. The candidate root is exclusively new.
            try
            {
                Require((outputTask is null || outputTask.IsCompleted) && (errorTask is null || errorTask.IsCompleted));
                var receipt=new JsonObject{["schema"]="picotoopet.prepared-director-runtime-diagnostic/1",
                    ["stage"]=stage,["clean_stop_verified"]=clean,["guard_failed"]=guard?.Failed??true,
                    ["hresult"]=failure?.HResult??0,["stdout_characters"]=stdout.Count,["stderr_characters"]=stderr.Count,
                    ["stdout_truncated"]=stdout.Truncated,["stderr_truncated"]=stderr.Truncated,
                    ["candidate_only"]=true,["no_post"]=true,["enrollment_allowed"]=false};
                await WritePrivateAsync(Path.Combine(snapshot.Root,"candidate-diagnostic.json"),CanonicalJson.Serialize(receipt),CancellationToken.None).ConfigureAwait(false);
                await WritePrivateAsync(Path.Combine(snapshot.Root,"candidate-stdout-private.txt"),stdout.Bytes(),CancellationToken.None).ConfigureAwait(false);
                await WritePrivateAsync(Path.Combine(snapshot.Root,"candidate-stderr-private.txt"),stderr.Bytes(),CancellationToken.None).ConfigureAwait(false);
            }
            catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException){failure??=error;}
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

    private static async Task<JsonObject> ObservePythonAsync(PreparedDirectorRuntimeSnapshot snapshot,OwnedGuard guard,Task output,Task error,CancellationToken ct)
    {
        var path=Path.Combine(snapshot.Root,"python-module-observation.json");
        while(!PreparedDirectorRuntimeCandidatePins.PathExists(path))
        {
            guard.CheckReady();CheckPipes(output,error);ct.ThrowIfCancellationRequested();await Task.Delay(100,ct).ConfigureAwait(false);
        }
        using var scope=new RuntimeFileScope();
        var pin=scope.Pin(path,scope.DirectoryFor(snapshot.Root),1,MaxPythonObservation);
        var bytes=await pin.ReadBytesAsync(MaxPythonObservation,ct).ConfigureAwait(false);
        using var doc=PreparedDirectorJson.Parse(bytes,MaxPythonObservation);FinalVideoQaMediaProbe.RejectDuplicates(doc.RootElement);
        var value=doc.RootElement;PreparedDirectorJson.Exact(value,"path","pycache_prefix","site_loaded","dont_write_bytecode","modules");
        Require(value.GetProperty("site_loaded").ValueKind==JsonValueKind.False && value.GetProperty("dont_write_bytecode").ValueKind==JsonValueKind.True
            && string.Equals(Local(PreparedDirectorJson.Text(value,"pycache_prefix")),Path.Combine(snapshot.Root,"cache","pycache"),StringComparison.OrdinalIgnoreCase));
        var search=value.GetProperty("path");Require(search.ValueKind==JsonValueKind.Array && search.GetArrayLength() is >=5 and <=64);
        foreach(var directory in search.EnumerateArray())snapshot.RequirePrivateDirectory(Local(directory.GetString()!));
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
    }

    // Only observations from the retained owned PID. Windows/driver files are measured
    // as candidate identities, not automatically made part of a runtime trust allowlist.
    private sealed class OwnedGuard(Process process,WindowsProcessJob job,PreparedDirectorRuntimeSnapshot snapshot,long creation,
        ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu)
    {
        private readonly object _lock=new();
        private readonly HashSet<string> _observed=new(StringComparer.OrdinalIgnoreCase);
        private PreparedDirectorRuntimePhase _phase=PreparedDirectorRuntimePhase.BeforePermit;
        private bool _failed,_exitedBeforeStop;
        internal bool Failed{get{lock(_lock)return _failed;}}
        internal bool ExitedBeforeStop{get{lock(_lock)return _exitedBeforeStop;}}
        internal void Advance(PreparedDirectorRuntimePhase phase){lock(_lock){Require(!_failed && (int)phase>(int)_phase);_phase=phase;}}
        internal bool HasListener()
        {
            Check(observeModules:false);
            lock(_lock)
            {
                try{return PreparedDirectorRuntimeNetworkOwnership.HasOwnedListener(process.Id);}
                catch{_failed=true;throw;}
            }
        }
        internal void CheckReady()=>Check(observeModules:false);
        internal void Check(bool observeModules)
        {
            lock(_lock)
            {
                try
                {
                    Require(!_failed);gpu.RequireOwnedBy(journal);process.Refresh();
                    if(process.HasExited && job.RequireTotalProcessCount()==1 && job.RequireTerminatedProcessCount()==0)
                        {_exitedBeforeStop=true;throw new OwnedExitedException();}
                    Require(!process.HasExited && process.StartTime.ToUniversalTime().ToFileTimeUtc()==creation
                        && StringComparer.OrdinalIgnoreCase.Equals(process.MainModule?.FileName,snapshot.PythonExecutable)
                        && job.RequireActiveProcessCount()==1 && job.RequireTotalProcessCount()==1 && job.RequireTerminatedProcessCount()==0);
                    _=job.RequireSingleProcessLimits();WindowsProcessJob.RequireNoObservedChild(process.Id);
                    PreparedDirectorRuntimeNetworkOwnership.RequireOwned(process.Id,_phase);
                    if(_phase!=PreparedDirectorRuntimePhase.BeforePermit)
                        PreparedDirectorRuntimeNetworkOwnership.RequireCandidateParentPeer(process.Id,Environment.ProcessId);
                    if(observeModules)ObserveModules();
                }
                catch(OwnedExitedException){throw;}
                catch{_failed=true;throw;}
            }
        }
        internal void RequireInterpreterImage()
        {
            lock(_lock)
            {
                if(!_observed.Contains(snapshot.PythonExecutable) || !_observed.Contains(Path.Combine(snapshot.Root,"python","python313.dll"))){_failed=true;throw new InvalidDataException("PREPARED_DIRECTOR_INTERPRETER_IMAGE_UNVERIFIED");}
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
        private void ObserveModules()
        {
            foreach(ProcessModule module in process.Modules)
            {
                var path=Local(module.FileName);
                Require(snapshot.TryRequirePrivateModule(path,out _) || IsObservedWindowsPath(path));
                _observed.Add(path);Require(_observed.Count<=1024);
            }
            Require(_observed.Count>0);
        }
        internal async Task<JsonArray> MeasureObservedNativeAsync(CancellationToken ct)
        {
            string[] observed;lock(_lock)observed=_observed.OrderBy(static path=>path,StringComparer.Ordinal).ToArray();
            var rows=new JsonArray();long total=0;
            foreach(var path in observed)
            {
                ct.ThrowIfCancellationRequested();
                if(snapshot.TryRequirePrivateModule(path,out var sha))
                {
                    rows.Add(new JsonObject{["path"]=Path.GetRelativePath(snapshot.Root,path).Replace('\\','/'),
                        ["scope"]="private_snapshot",["sha256"]=sha});continue;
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
            return rows;
        }
        internal void RequireSameObservedNative(JsonArray measured){lock(_lock)Require(measured.Count==_observed.Count);}
    }
}
