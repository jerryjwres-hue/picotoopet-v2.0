using System.IO;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>Candidate-only bounded parent timing, never a readiness or recovery proof.
/// Measurements classify by start relative to the actual recorded G flush.
/// Cumulative elapsed samples may overlap and are not a wall-time decomposition.</summary>
internal sealed class PreparedDirectorStartupProgress
{
    internal enum Checkpoint
    {
        DeadlineStarted,StartIssued,ChildStarted,IdentityRecorded,JobAdopted,WaitingReceived,
        PermitChecksStarted,PermitChecksCompleted,GFlushed,ListenerObserved,StopRequested,
        CancellationObserved,ChildExitConfirmed,MonitorJoined,StdoutJoined,StderrJoined,
        MarkerRetired,CleanupFinished
    }
    internal enum MeasureKind{GuardCheck,SecurityRequireCurrent}
    private const long MaxElapsedMs=30*60*1000;
    private const long MaxCount=1000000;
    private const long MaxTotalMs=MaxElapsedMs*MaxCount;
    private const int MaxReportBytes=8192;
    private const string Leaf="candidate-startup-progress-private.json";
    private static readonly string[] OffsetKeys=[
        "deadline_started","start_issued","child_started","identity_recorded","job_adopted","waiting_received",
        "permit_checks_started","permit_checks_completed","g_flushed","listener_observed","stop_requested",
        "cancellation_observed","child_exit_confirmed","monitor_joined","stdout_joined","stderr_joined",
        "marker_retired","cleanup_finished"];
    private readonly object _gate=new();
    private readonly Func<long> _elapsedMilliseconds;
    private readonly long?[] _offsets=new long?[OffsetKeys.Length];
    private readonly Counter[] _counters=new Counter[4];
    private long _lastTime=-1,_active;
    private int _lastPoint=-1;
    private bool _invalid,_frozen;
    private byte[]? _report;
    private readonly record struct Counter(long Count,long? Max,long Total);

    internal PreparedDirectorStartupProgress(Func<long> elapsedMilliseconds)
        =>_elapsedMilliseconds=elapsedMilliseconds;

    private bool TryTime(out long now)
    {
        now=0;
        try
        {
            now=_elapsedMilliseconds();
            if(now<0 || now>MaxElapsedMs || now<_lastTime){_invalid=true;return false;}
            _lastTime=now;return true;
        }
        catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException)
        {_invalid=true;return false;}
    }

    internal void Mark(Checkpoint checkpoint)
    {
        lock(_gate)
        {
            if(_frozen)return;
            var index=(int)checkpoint;
            if(index<0 || index>=_offsets.Length || index<=_lastPoint || _offsets[index] is not null
                || (index<=(int)Checkpoint.ListenerObserved && index!=_lastPoint+1))
            {_invalid=true;return;}
            if(!TryTime(out var now))return;
            _offsets[index]=now;_lastPoint=index;
        }
    }

    internal IDisposable? Measure(MeasureKind kind)
    {
        lock(_gate)
        {
            if(_frozen)return null;
            if(kind is not (MeasureKind.GuardCheck or MeasureKind.SecurityRequireCurrent) || _active>=MaxCount
                || _offsets[(int)Checkpoint.DeadlineStarted] is null)
            {_invalid=true;return null;}
            if(!TryTime(out var start))return null;
            var phase=_offsets[(int)Checkpoint.GFlushed] is null?0:1;
            var sample=new Measurement(this,kind,phase,start);
            _active++;return sample;
        }
    }
    private sealed class Measurement(PreparedDirectorStartupProgress owner,MeasureKind kind,int phase,long start):IDisposable
    {
        private PreparedDirectorStartupProgress? _owner=owner;
        public void Dispose()=>Interlocked.Exchange(ref _owner,null)?.Finish(kind,phase,start);
    }
    private void Finish(MeasureKind kind,int phase,long start)
    {
        lock(_gate)
        {
            if(_frozen)return;
            if(_active<=0){_invalid=true;return;}
            _active--;
            if(!TryTime(out var end) || end<start){_invalid=true;return;}
            var duration=end-start;
            var counter=_counters[(int)kind*2+phase];
            if(counter.Count>=MaxCount || counter.Total>MaxTotalMs-duration)
            {_invalid=true;return;}
            _counters[(int)kind*2+phase]=new Counter(counter.Count+1,
                counter.Max is null?duration:Math.Max(counter.Max.Value,duration),counter.Total+duration);
        }
    }
    private static JsonObject Numbers(Counter counter)=>new()
    {
        ["count"]=counter.Count,["max_ms"]=JsonValue.Create(counter.Max),["total_ms"]=counter.Total
    };
    private JsonObject Group(MeasureKind kind)=>new()
    {
        ["pre_g"]=Numbers(_counters[(int)kind*2]),["post_g"]=Numbers(_counters[(int)kind*2+1])
    };

    // Freeze once after the existing cleanup decisions and join attempts. Missing facts
    // stay null; cancellation observed before explicit stop is optional, not invented.
    internal byte[] Freeze(bool monitorJoined,bool deadlineRequested,bool callerRequested)
    {
        lock(_gate)
        {
            if(_report is not null)return (byte[])_report.Clone();
            _frozen=true;
            var offsets=new JsonObject();
            var incomplete=_invalid || _active!=0 || !monitorJoined;
            for(var index=0;index<OffsetKeys.Length;index++)
            {
                offsets[OffsetKeys[index]]=JsonValue.Create(_offsets[index]);
                if(index!=(int)Checkpoint.CancellationObserved && _offsets[index] is null)incomplete=true;
            }
            var raw=CanonicalJson.Serialize(new JsonObject{
                ["schema"]="picotoopet.prepared-director-startup-progress/1",["candidate_only"]=true,
                ["diagnostic_only"]=true,["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,
                ["render_or_post_allowed"]=false,["incomplete"]=incomplete,
                ["deadline_cancellation_requested"]=deadlineRequested,["caller_cancellation_requested"]=callerRequested,
                ["offsets_ms"]=offsets,["guard_check"]=Group(MeasureKind.GuardCheck),
                ["security_require_current"]=Group(MeasureKind.SecurityRequireCurrent)});
            if(raw.Length>MaxReportBytes)throw new InvalidDataException("PREPARED_DIRECTOR_STARTUP_PROGRESS_SIZE");
            _report=raw;return (byte[])_report.Clone();
        }
    }

    // The caller supplies the existing exact CreateNew writer and the already bound
    // fresh run root. Nothing reads this file as a safety receipt or authority.
    internal async Task<bool> TryWriteFrozenAsync(string root,Func<string,byte[],CancellationToken,Task> write)
    {
        try
        {
            byte[] raw;
            lock(_gate)
            {
                if(_report is null)return false;
                raw=(byte[])_report.Clone();
            }
            await write(Path.Combine(root,Leaf),raw,CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException)
        {return false;}
    }
}
