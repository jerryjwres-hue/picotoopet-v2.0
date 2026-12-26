namespace PicotooPet.Desktop.Core.Production;

/// <summary>Local evidence only for the exact shared-GPU owned runtime startup. Never a Core
/// claim, ready proof, or execution authority. An issued startup remains held after disposal/crash
/// until verified cleanup; unknown prior evidence has no automatic reset.</summary>
internal sealed record PreparedDirectorRuntimeMarker(string Schema,string RunId,string ManifestSha256,
    string? RevisionDigest,string Phase,int? Pid=null,long? CreationFiletime=null);

internal sealed class PreparedDirectorRuntimeIntent : IDisposable
{
    private readonly ProductionSubmissionJournal _journal;
    private readonly ProductionSubmissionJournal.GpuLease _gpu;
    private PreparedDirectorRuntimeMarker _current;
    private bool _disposed,_completed;
    internal PreparedDirectorRuntimeIntent(ProductionSubmissionJournal journal,ProductionSubmissionJournal.GpuLease gpu,
        PreparedDirectorRuntimeMarker current)
    {_journal=journal;_gpu=gpu;_current=current;}

    // Explicit same-owner prestart marker evidence only. The continuation gate
    // compares these exact bytes under its existing journal lock; this grants no
    // permission to replace, retire, or adopt any other marker.
    internal PreparedDirectorRuntimeMarker RequireCandidatePrestartMarker(ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,string profileSha,bool requirePrepared=false)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);gpu.RequireOwnedBy(journal);
        if(_completed||!ReferenceEquals(_journal,journal)||!ReferenceEquals(_gpu,gpu)||_current.ManifestSha256!=profileSha
            ||_current.RevisionDigest is not null||_current.Pid is not null||_current.CreationFiletime is not null
            ||_current.Phase is not ("Prepared" or "StartIssued")||requirePrepared&&_current.Phase!="Prepared")
            throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RUNTIME_SCOPE_INVALID");
        return _current;
    }
    internal void MarkStartIssued()
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        if(_completed || _current.Phase!="Prepared")throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RUNTIME_SCOPE_INVALID");
        var next=_current with{Phase="StartIssued"};
        _journal.CompareRuntimeMarker(_gpu,_current,next);_current=next;
    }

    // Only the actual owned controller calls this from its retained process handle,
    // before releasing the bootstrap permit. Crash before this leaves unknown intent.
    internal void RecordOwnedProcess(int pid,long creationFiletime)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        if(_completed || _current.Phase!="StartIssued" || pid<=0 || creationFiletime<=0)
            throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RUNTIME_SCOPE_INVALID");
        var next=_current with{Phase="OwnedWaiting",Pid=pid,CreationFiletime=creationFiletime};
        _journal.CompareRuntimeMarker(_gpu,_current,next);_current=next;
    }

    // Internal use only after the actual retained process identity exited, strict Job
    // accounting is empty, and fixed ports are verified idle. Never a recovery bypass.
    internal void CompleteAfterVerifiedStop()
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        if(_completed || _current.Phase!="OwnedWaiting")
            throw new ProductionWorkerException("MEDIA_PREPARED_DIRECTOR_RUNTIME_SCOPE_INVALID");
        _journal.CompareRuntimeMarker(_gpu,_current,null);_completed=true;
    }

    public void Dispose()
    {
        if(_disposed)return;_disposed=true;
        // Only the exact same in-memory owner may abandon a known never-issued startup.
        // A changed marker or released GPU denies deletion; a possible start is retained.
        if(!_completed && _current.Phase=="Prepared")
            _journal.CompareRuntimeMarker(_gpu,_current,null);
    }
}

/// <summary>Typed local, candidate-only prior identity. This is not a Core claim, a new
/// approval, or evidence the former guard was clean. The trusted local recovery command
/// must validate the exact reviewed outer/parent/diagnostic receipts and current HOLD.</summary>
internal sealed record PreparedDirectorRuntimeCandidateRecovery(string RunId,string ManifestSha256,string PriorBuildSha256,
    int ParentPid,long ParentCreationFiletime,int ChildPid,long ChildCreationFiletime,string MarkerSha256,
    string OuterReceiptSha256,string ParentReceiptSha256,string DiagnosticSha256);
