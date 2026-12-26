using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using static PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths;

namespace PicotooPet.Desktop.Services.ProductionReference;

/// <summary>One explicitly reviewed, candidate-only host-protection dependency. No default,
/// discovery, publisher/directory allowlist, production transition, or provider activation.
/// Disk and mapped-name observations are not attestation of in-memory image bytes.</summary>
internal sealed class PreparedDirectorReviewedHostSecurityLease:IDisposable
{
    private const int Limit=64<<10;
    private const int ModuleLimit=16<<20;
    private const int RevocationChecks=1,ProviderFlags=0x1080,UiNone=2;
    private const uint MemImage=0x1000000,MemCommit=0x1000;
    private static readonly string[] ContextDigests=["manifest_sha256","build_sha256","reconciled_outer_receipt_sha256",
        "recovery_receipt_sha256","archived_marker_sha256","archive_intent_sha256"];
    private static readonly string[] PinFields=[..ContextDigests,"fresh_run_root","schema","candidate_only",
        "runtime_readiness_verified","enrollment_allowed","render_or_post_allowed","module"];
    private static readonly string[] ActivationRedirects=["TreatAs","AutoTreatAs","InprocServer","InprocHandler","InprocHandler32","LocalServer","LocalServer32"];
    private readonly RuntimeFileScope _scope;
    private readonly RuntimeFilePin _module;
    private readonly LocalEditorialDirectoryChain _futureParent;
    private readonly string _futureRoot,_modulePath,_moduleSha,_clsid,_publisher,_leafSha,_threading,_ntPath;
    private readonly long _bytes;
    private readonly Func<string,SafeFileHandle,JsonObject> _verify;
    private readonly Func<string,JsonObject> _registry;
    private readonly Func<SafeFileHandle,string> _heldName;
    private RuntimeFileScope? _recoveredScope;
    private RuntimeFileScope? _abortPrefixScope;
    private LocalEditorialDirectoryChain? _freshRoot;
    private JsonObject? _lastMapping;
    private ulong _observedBase;
    private bool _failed,_disposed;
    private PreparedDirectorStartupProgress? _startupProgress;
    private Action<CancellationToken>? _successorPreStart;
    private Action<CancellationToken>? _reserveRecoveredSuccessor;
    private Action<CancellationToken>? _reserveAbortContinuation;
    private Action<PreparedDirectorRuntimeIntent,CancellationToken>? _bindAbortIntent;
    internal string PinSha256{get;}
    internal string ModulePath=>_modulePath;

    private PreparedDirectorReviewedHostSecurityLease(RuntimeFileScope scope,RuntimeFilePin module,LocalEditorialDirectoryChain futureParent,
        string futureRoot,string pinSha,string moduleSha,string clsid,string publisher,string leafSha,string threading,string ntPath,
        Func<string,SafeFileHandle,JsonObject> verify,Func<string,JsonObject> registry,Func<SafeFileHandle,string> heldName)
    {
        _scope=scope;_module=module;_futureParent=futureParent;_futureRoot=futureRoot;PinSha256=pinSha;_modulePath=module.Identity.FinalPath;
        _bytes=module.Length;_moduleSha=moduleSha;_clsid=clsid;_publisher=publisher;_leafSha=leafSha;_threading=threading;_ntPath=ntPath;
        _verify=verify;_registry=registry;_heldName=heldName;
    }

    // Fixed sibling evidence files in the explicitly reviewed per-run private pin directory.
    // Actual archived bytes/intent are read only from the ordinary shared journal namespace.
    // Expected contextual hashes are derived independently, never echoed from a mutable pin.
    internal static async Task<PreparedDirectorReviewedHostSecurityLease> OpenReviewedAsync(string pinPath,string pinSha,
        string manifestSha,string buildSha,string snapshotRoot,string freshRoot,CancellationToken ct)
    {
        pinPath=Local(pinPath);snapshotRoot=Local(snapshotRoot);freshRoot=Local(freshRoot);
        var scope=new RuntimeFileScope();
        try
        {
            var directory=Path.GetDirectoryName(pinPath)!;var parent=scope.DirectoryFor(directory);
            var code=scope.DirectoryFor(snapshotRoot);
            Require(!parent.HasAncestor(code.Last)&&!code.HasAncestor(parent.Last));
            var recoveryPath=Path.Combine(directory,"recovery-receipt.json");
            var recoveryRaw=await scope.Pin(recoveryPath,parent,1,Limit).ReadBytesAsync(Limit,ct).ConfigureAwait(false);
            var recoverySha=PreparedDirectorJson.Digest(recoveryRaw);
            var archived=await PreparedDirectorRuntimeRecoveryProof.ReadArchivedRecoveryAsync(scope,recoveryPath,recoverySha,ct).ConfigureAwait(false);
            var priorOuter=await scope.Pin(Path.Combine(directory,"reconciled-outer-receipt.json"),parent,1,Limit)
                .ReadBytesAsync(Limit,ct).ConfigureAwait(false);
            var priorDiagnostic=await scope.Pin(Path.Combine(directory,"reconciled-diagnostic.json"),parent,1,Limit)
                .ReadBytesAsync(Limit,ct).ConfigureAwait(false);
            var observedPath=PreparedDirectorRuntimeRecoveryProof.RequireReconciledReuseOuter(priorOuter,priorDiagnostic,archived.Evidence);
            var recovered=archived.Evidence;
            Require(recovered.ManifestSha==manifestSha&&recovered.Build==buildSha);
            WindowsProcessJob.RequireCandidateRecoveryProcessesAbsent(recovered.PriorParentPid,recovered.PriorChildPid);
            WindowsProcessJob.RequireCandidateRecoveryProcessesAbsent(recovered.RecoveryPid,recovered.PriorChildPid);
            PreparedDirectorRuntimeNetworkOwnership.RequireCandidateRecoveryPortsIdle(recovered.PriorParentPid,recovered.PriorChildPid);
            PreparedDirectorRuntimeNetworkOwnership.RequireCandidateRecoveryPortsIdle(recovered.RecoveryPid,recovered.PriorChildPid);
            var context=new JsonObject{["manifest_sha256"]=manifestSha,["build_sha256"]=buildSha,["fresh_run_root"]=freshRoot,
                ["reconciled_outer_receipt_sha256"]=PreparedDirectorJson.Digest(priorOuter),["recovery_receipt_sha256"]=recoverySha,
                ["archived_marker_sha256"]=recovered.ArchiveSha,["archive_intent_sha256"]=recovered.IntentSha,
                ["observed_module_path"]=observedPath};
            var lease=await OpenCoreAsync(pinPath,pinSha,context,VerifyAuthenticodePinned,ReadRegistration,ReadHeldNtName,ct).ConfigureAwait(false);
            lease._recoveredScope=scope;
            try{lease.RequireCurrent(ct);return lease;}
            catch{lease.Dispose();throw;}
        }
        catch{scope.Dispose();throw;}
    }

    // Distinct, explicit newer-build clean-stop context. No v1 receipt relaxation
    // or marker recovery. The one actual production path supplies the same shared
    // journal/GPU lease plus hard-wired process, endpoint and host observations.
    internal static Task<PreparedDirectorReviewedHostSecurityLease> OpenSuccessorAsync(string pinPath,string pinSha,
        string manifestSha,string buildSha,string snapshotRoot,string freshRoot,ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,CancellationToken ct)
        =>OpenSuccessorCoreAsync(pinPath,pinSha,manifestSha,buildSha,snapshotRoot,freshRoot,ProductionSubmissionJournal.DefaultRoot,
            journal,gpu,VerifyAuthenticodePinned,ReadRegistration,ReadHeldNtName,WindowsProcessJob.RequireCandidateRecoveryProcessesAbsent,
            PreparedDirectorRuntimeNetworkOwnership.RequireCandidateRecoveryPortsIdle,ct);

    private static async Task<PreparedDirectorReviewedHostSecurityLease> OpenSuccessorCoreAsync(string pinPath,string pinSha,
        string manifestSha,string buildSha,string snapshotRoot,string freshRoot,string journalRoot,ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,Func<string,SafeFileHandle,JsonObject> verify,Func<string,JsonObject> registry,
        Func<SafeFileHandle,string> heldName,Action<int,int> requireProcessesAbsent,Action<int,int> requirePortsIdle,CancellationToken ct)
    {
        gpu.RequireOwnedBy(journal);ct.ThrowIfCancellationRequested();Require(journal.Pending(pruneSettled:false).Count==0);
        var scope=new RuntimeFileScope();
        try
        {
            var proof=await PreparedDirectorRuntimeCleanStopSuccessorProof.ReadAsync(scope,pinPath,pinSha,manifestSha,buildSha,
                snapshotRoot,freshRoot,journalRoot,ct).ConfigureAwait(false);
            void Current(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);scope.Recheck(token);
                Require(journal.Pending(pruneSettled:false).Count==0);
                Require(!PreparedDirectorRuntimeCandidatePins.PathExists(Path.Combine(proof.JournalRoot,"flux-draft-in-progress.json")));
                requireProcessesAbsent(proof.ArchivedParentPid,proof.ArchivedChildPid);
                requireProcessesAbsent(proof.RecoveryPid,proof.ArchivedChildPid);
                requireProcessesAbsent(proof.CleanParentPid,proof.CleanChildPid);
                requirePortsIdle(proof.ArchivedParentPid,proof.ArchivedChildPid);
                requirePortsIdle(proof.RecoveryPid,proof.ArchivedChildPid);
                requirePortsIdle(proof.CleanParentPid,proof.CleanChildPid);
                scope.Recheck(token);token.ThrowIfCancellationRequested();
            }
            Current(ct);
            var lease=await OpenModuleLeaseAsync(scope,proof.FutureParent,proof.FreshRoot,pinSha,proof.Module,
                verify,registry,heldName,ct).ConfigureAwait(false);
            try
            {
                Current(ct);lease._successorPreStart=Current;return lease;
            }
            catch{lease.Dispose();throw;}
        }
        catch{scope.Dispose();throw;}
    }

    // Only the explicit bounded /2 diagnostic route opens this history context.
    // Current process, port, pending, flux and module checks are the same held
    // candidate safeguards, without requiring absence of our own later marker.
    internal static Task<PreparedDirectorReviewedHostSecurityLease> OpenDiagnosticHistoryAsync(string pinPath,string pinSha,
        string manifestSha,string buildSha,string snapshotRoot,string freshRoot,ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,CancellationToken ct)
        =>OpenDiagnosticHistoryCoreAsync(pinPath,pinSha,manifestSha,buildSha,snapshotRoot,freshRoot,ProductionSubmissionJournal.DefaultRoot,
            journal,gpu,VerifyAuthenticodePinned,ReadRegistration,ReadHeldNtName,WindowsProcessJob.RequireCandidateRecoveryProcessesAbsent,
            PreparedDirectorRuntimeNetworkOwnership.RequireCandidateRecoveryPortsIdle,ct);

    private static async Task<PreparedDirectorReviewedHostSecurityLease> OpenDiagnosticHistoryCoreAsync(string pinPath,string pinSha,
        string manifestSha,string buildSha,string snapshotRoot,string freshRoot,string journalRoot,ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,Func<string,SafeFileHandle,JsonObject> verify,Func<string,JsonObject> registry,
        Func<SafeFileHandle,string> heldName,Action<int,int> requireProcessesAbsent,Action<int,int> requirePortsIdle,CancellationToken ct)
    {
        gpu.RequireOwnedBy(journal);ct.ThrowIfCancellationRequested();Require(journal.Pending(pruneSettled:false).Count==0);
        var scope=new RuntimeFileScope();
        try
        {
            var proof=await PreparedDirectorRuntimeDiagnosticHistoryProof.ReadAsync(scope,pinPath,pinSha,manifestSha,buildSha,
                snapshotRoot,freshRoot,journalRoot,ct).ConfigureAwait(false);
            void Current(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);scope.Recheck(token);
                Require(journal.Pending(pruneSettled:false).Count==0);
                Require(!PreparedDirectorRuntimeCandidatePins.PathExists(Path.Combine(proof.JournalRoot,"flux-draft-in-progress.json")));
                foreach(var pair in proof.Pairs)requireProcessesAbsent(pair.Parent,pair.Child);
                foreach(var pair in proof.Pairs)requirePortsIdle(pair.Parent,pair.Child);
                scope.Recheck(token);PreparedDirectorRuntimeDiagnosticHistoryProof.RequireMembership(proof.ProofRoot,proof.ProofLeaves,token);
                token.ThrowIfCancellationRequested();
            }
            Current(ct);
            var lease=await OpenModuleLeaseAsync(scope,proof.FutureParent,proof.FreshRoot,pinSha,proof.Module,
                verify,registry,heldName,ct).ConfigureAwait(false);
            try{Current(ct);lease._successorPreStart=Current;return lease;}
            catch{lease.Dispose();throw;}
        }
        catch{scope.Dispose();throw;}
    }

    // The separate installed-profile transition binds a completed old history
    // and the new exact manifest/build, then uses the same provider and idle checks.
    internal static Task<PreparedDirectorReviewedHostSecurityLease> OpenInstalledTransitionAsync(string pinPath,string pinSha,
        string profileSha,string originalSha,string buildSha,string freshRoot,ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,CancellationToken ct)
        =>OpenInstalledTransitionCoreAsync(pinPath,pinSha,profileSha,originalSha,buildSha,freshRoot,ProductionSubmissionJournal.DefaultRoot,
            journal,gpu,VerifyAuthenticodePinned,ReadRegistration,ReadHeldNtName,WindowsProcessJob.RequireCandidateRecoveryProcessesAbsent,
            PreparedDirectorRuntimeNetworkOwnership.RequireCandidateRecoveryPortsIdle,ct);

    private static async Task<PreparedDirectorReviewedHostSecurityLease> OpenInstalledTransitionCoreAsync(string pinPath,string pinSha,
        string profileSha,string originalSha,string buildSha,string freshRoot,string journalRoot,ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,Func<string,SafeFileHandle,JsonObject> verify,Func<string,JsonObject> registry,
        Func<SafeFileHandle,string> heldName,Action<int,int> requireProcessesAbsent,Action<int,int> requirePortsIdle,CancellationToken ct)
    {
        gpu.RequireOwnedBy(journal);ct.ThrowIfCancellationRequested();Require(journal.Pending(pruneSettled:false).Count==0);
        // A new initial /1 pin cannot omit an already archived failure of
        // this exact installed descriptor. Recovery evidence-only reads are unchanged.
        journal.RequireInstalledArchiveLineage(gpu,profileSha,null);
        var scope=new RuntimeFileScope();
        try
        {
            var proof=await PreparedDirectorInstalledRuntimeTransitionProof.ReadAsync(scope,pinPath,pinSha,profileSha,originalSha,buildSha,
                freshRoot,journalRoot,ct).ConfigureAwait(false);
            void Current(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);scope.Recheck(token);
                journal.RequireInstalledArchiveLineage(gpu,profileSha,null);
                Require(journal.Pending(pruneSettled:false).Count==0);
                Require(!PreparedDirectorRuntimeCandidatePins.PathExists(Path.Combine(proof.JournalRoot,"flux-draft-in-progress.json")));
                foreach(var pair in proof.Pairs)requireProcessesAbsent(pair.Parent,pair.Child);
                foreach(var pair in proof.Pairs)requirePortsIdle(pair.Parent,pair.Child);
                scope.Recheck(token);PreparedDirectorRuntimeDiagnosticHistoryProof.RequireMembership(proof.OldProofRoot,proof.OldProofLeaves,token);
                PreparedDirectorInstalledRuntimeTransitionProof.RequireMembership(proof.ProofRoot,token);token.ThrowIfCancellationRequested();
            }
            Current(ct);
            var lease=await OpenModuleLeaseAsync(scope,proof.FutureParent,proof.FreshRoot,pinSha,proof.Module,
                verify,registry,heldName,ct).ConfigureAwait(false);
            try{Current(ct);lease._successorPreStart=Current;return lease;}
            catch{lease.Dispose();throw;}
        }
        catch{scope.Dispose();throw;}
    }

    internal static Task<PreparedDirectorReviewedHostSecurityLease> OpenInstalledRecoveredSuccessorAsync(string pinPath,string pinSha,
        string profilePath,string profileSha,string originalSha,string buildSha,string freshRoot,ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,CancellationToken ct)
        =>OpenInstalledRecoveredSuccessorCoreAsync(pinPath,pinSha,profilePath,profileSha,originalSha,buildSha,freshRoot,
            ProductionSubmissionJournal.DefaultRoot,journal,gpu,VerifyAuthenticodePinned,ReadRegistration,ReadHeldNtName,
            WindowsProcessJob.RequireCandidateRecoveryProcessesAbsent,PreparedDirectorRuntimeNetworkOwnership.RequireCandidateRecoveryPortsIdle,ct);

    private static async Task<PreparedDirectorReviewedHostSecurityLease> OpenInstalledRecoveredSuccessorCoreAsync(string pinPath,string pinSha,
        string profilePath,string profileSha,string originalSha,string buildSha,string freshRoot,string journalRoot,ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,Func<string,SafeFileHandle,JsonObject> verify,Func<string,JsonObject> registry,
        Func<SafeFileHandle,string> heldName,Action<int,int> requireProcessesAbsent,Action<int,int> requirePortsIdle,CancellationToken ct)
    {
        gpu.RequireOwnedBy(journal);ct.ThrowIfCancellationRequested();Require(journal.Pending(pruneSettled:false).Count==0);
        var scope=new RuntimeFileScope();
        try
        {
            var proof=await PreparedDirectorInstalledRecoveredSuccessorProof.ReadAsync(scope,pinPath,pinSha,profilePath,profileSha,originalSha,
                buildSha,freshRoot,journalRoot,ct).ConfigureAwait(false);
            var predecessor=proof.Failed.Recovery;RuntimeFilePin? reserved=null;
            var usePath=journal.InstalledSuccessorIntentPath(predecessor.RunId);
            var journalPin=scope.DirectoryFor(proof.Failed.Transition.JournalRoot);
            Require(Path.GetDirectoryName(usePath)==journalPin.Last.FinalPath);
            void Current(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);scope.Recheck(token);
                Require(journal.Pending(pruneSettled:false).Count==0);
                Require(!PreparedDirectorRuntimeCandidatePins.PathExists(Path.Combine(journalPin.Last.FinalPath,"flux-draft-in-progress.json")));
                if(reserved is null)journal.RequireInstalledSuccessorAvailable(gpu,profileSha,predecessor.RunId);
                else{journal.RequireInstalledArchiveLineage(gpu,profileSha,predecessor.RunId);reserved.Recheck();}
                foreach(var pair in proof.Pairs)requireProcessesAbsent(pair.Parent,pair.Child);
                foreach(var pair in proof.Pairs)requirePortsIdle(pair.Parent,pair.Child);
                PreparedDirectorInstalledRecoveredSuccessorProof.RequireCurrent(scope,proof,token);token.ThrowIfCancellationRequested();
            }
            Current(ct);
            var lease=await OpenModuleLeaseAsync(scope,proof.FutureParent,proof.FreshRoot,pinSha,proof.Failed.Transition.Module,
                verify,registry,heldName,ct).ConfigureAwait(false);
            try
            {
                Current(ct);lease._successorPreStart=Current;
                lease._reserveRecoveredSuccessor=token=>
                {
                    Require(reserved is null&&!PreparedDirectorRuntimeCandidatePins.PathExists(proof.FreshRoot));
                    lease.RequireCurrent(token);Current(token);token.ThrowIfCancellationRequested();
                    // The existing journal lock durably consumes this predecessor
                    // before private mirror construction. A failure after this
                    // write deliberately retains the one-use intent.
                    var raw=journal.ReserveInstalledRecoveredSuccessor(gpu,predecessor,proof.PinSha,proof.BuildSha,proof.FreshRoot,
                        proof.ArchiveIntentSha,proof.RecoveryOuterSha);
                    reserved=scope.Pin(usePath,journalPin,raw.Length,raw.Length);Require(reserved.Identity.FinalPath==usePath);
                    reserved.RequireHashAsync(PreparedDirectorJson.Digest(raw),token).GetAwaiter().GetResult();
                    Current(token);
                };
                return lease;
            }
            catch{lease.Dispose();throw;}
        }
        catch{scope.Dispose();throw;}
    }

    internal static Task<PreparedDirectorReviewedHostSecurityLease> OpenInstalledAbortContinuationAsync(string pinPath,string pinSha,
        PreparedDirectorInstalledLaunchProfile profile,string buildSha,string freshRoot,ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,CancellationToken ct)
        =>OpenInstalledAbortContinuationCoreAsync(pinPath,pinSha,profile,buildSha,freshRoot,ProductionSubmissionJournal.DefaultRoot,
            journal,gpu,VerifyAuthenticodePinned,ReadRegistration,ReadHeldNtName,PreparedDirectorHistoricalProcessCensus.RequireAbsent,
            PreparedDirectorRuntimeNetworkOwnership.RequireAbortContinuationPortsIdle,ct);

    private static async Task<PreparedDirectorReviewedHostSecurityLease> OpenInstalledAbortContinuationCoreAsync(string pinPath,string pinSha,
        PreparedDirectorInstalledLaunchProfile profile,string buildSha,string freshRoot,string journalRoot,ProductionSubmissionJournal journal,
        ProductionSubmissionJournal.GpuLease gpu,Func<string,SafeFileHandle,JsonObject> verify,Func<string,JsonObject> registry,Func<SafeFileHandle,string> heldName,
        Action<(int Pid,long Creation)[],string[]> requireProcessesAbsent,Action<int,int> requirePortsIdle,CancellationToken ct)
    {
        gpu.RequireOwnedBy(journal);ct.ThrowIfCancellationRequested();Require(journal.Pending(pruneSettled:false).Count==0);
        var scope=new RuntimeFileScope();var prefixScope=new RuntimeFileScope();
        try
        {
            var proof=await PreparedDirectorInstalledAbortContinuationProof.ReadAsync(scope,prefixScope,pinPath,pinSha,profile,
                buildSha,freshRoot,journalRoot,ct).ConfigureAwait(false);
            var predecessor=proof.Prior.Failed.Recovery.RunId;RuntimeFilePin? reserved=null;string? reservedSha=null;PreparedDirectorRuntimeIntent? ownIntent=null;
            var journalPin=scope.DirectoryFor(journalRoot);var usePath=journal.InstalledAbortContinuationIntentPath(predecessor);
            Require(Path.GetDirectoryName(usePath)==journalPin.Last.FinalPath);
            // Both process and port observations are freshly repeated. No prior
            // numeric PID exception is cached or carried across the next scan.
            void Current(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();gpu.RequireOwnedBy(journal);
                journal.RequireInstalledAbortContinuation(gpu,proof.ProfileSha,predecessor,proof.UseSha,reservedSha,ownIntent);
                reserved?.Recheck();
                requireProcessesAbsent(proof.Identities,proof.ProtectedRoots);
                foreach(var pair in proof.Pairs)requirePortsIdle(pair.Parent,pair.Child);
                requireProcessesAbsent(proof.Identities,proof.ProtectedRoots);
                PreparedDirectorInstalledAbortContinuationProof.RequireCurrent(scope,proof,token);token.ThrowIfCancellationRequested();
            }
            Current(ct);
            var lease=await OpenModuleLeaseAsync(scope,proof.FutureParent,proof.FreshRoot,pinSha,proof.Prior.Failed.Transition.Module,
                verify,registry,heldName,ct).ConfigureAwait(false);
            lease._abortPrefixScope=prefixScope;
            try
            {
                Current(ct);lease._successorPreStart=Current;
                lease._bindAbortIntent=(intent,token)=>
                {
                    Require(reserved is not null&&reservedSha is not null&&ownIntent is null);
                    _=intent.RequireCandidatePrestartMarker(journal,gpu,proof.ProfileSha,requirePrepared:true);
                    ownIntent=intent;Current(token);
                };
                lease._reserveAbortContinuation=token=>
                {
                    Require(reserved is null&&!PreparedDirectorRuntimeCandidatePins.PathExists(proof.FreshRoot));
                    lease.RequireCurrent(token);Current(token);token.ThrowIfCancellationRequested();
                    var raw=journal.ReserveInstalledAbortContinuation(gpu,predecessor,proof.UseSha,proof.OuterSha,proof.PinSha,
                        proof.ProfileSha,proof.BuildSha,proof.FreshRoot);
                    reserved=scope.Pin(usePath,journalPin,raw.Length,raw.Length);Require(reserved.Identity.FinalPath==usePath);
                    reservedSha=PreparedDirectorJson.Digest(raw);reserved.RequireHashAsync(reservedSha,token).GetAwaiter().GetResult();
                    Current(token);
                };
                return lease;
            }
            catch{lease.Dispose();throw;}
        }
        catch{prefixScope.Dispose();scope.Dispose();throw;}
    }


    // One private deterministic boundary. Only OpenReviewedAsync is called by the
    // candidate route with hardwired actual measurement; synthetic fixtures use
    // reflection and owned temporary files, never live registry or a provider.
    private static async Task<PreparedDirectorReviewedHostSecurityLease> OpenCoreAsync(string pinPath,string pinSha,JsonObject expectedContext,
        Func<string,SafeFileHandle,JsonObject> verify,Func<string,JsonObject> registry,Func<SafeFileHandle,string> heldName,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();Require(PreparedDirectorRuntimeCandidatePins.IsHash(pinSha));
        using var expected=PreparedDirectorJson.Parse(CanonicalJson.Serialize(expectedContext),Limit);
        PreparedDirectorJson.Exact(expected.RootElement,[..ContextDigests,"fresh_run_root","observed_module_path"]);
        var scope=new RuntimeFileScope();
        try
        {
            pinPath=Local(pinPath);
            var pin=scope.Pin(pinPath,null,1,Limit);Require(pin.Identity.FinalPath==pinPath);
            var raw=await pin.ReadBytesAsync(Limit,ct).ConfigureAwait(false);
            Require(PreparedDirectorJson.Digest(raw)==pinSha);
            using var document=PreparedDirectorJson.Parse(raw,Limit);var root=document.RootElement;
            PreparedDirectorJson.Exact(root,PinFields);
            Require(PreparedDirectorJson.Text(root,"schema")=="picotoopet.prepared-director-reviewed-host-security/1");
            Flag(root,"candidate_only",true);Flag(root,"runtime_readiness_verified",false);
            Flag(root,"enrollment_allowed",false);Flag(root,"render_or_post_allowed",false);
            foreach(var field in ContextDigests)Require(Hash(root,field)==Hash(expected.RootElement,field));
            var freshRoot=Local(PreparedDirectorJson.Text(root,"fresh_run_root"));
            Require(freshRoot==PreparedDirectorJson.Text(expected.RootElement,"fresh_run_root")&&!PreparedDirectorRuntimeCandidatePins.PathExists(freshRoot));
            var parent=scope.DirectoryFor(Path.GetDirectoryName(freshRoot)!);
            Require(Path.Combine(parent.Last.FinalPath,Path.GetFileName(freshRoot))==freshRoot);
            var m=root.GetProperty("module");PreparedDirectorJson.Exact(m,"canonical_path","bytes","sha256","provider_clsid","publisher","signer_leaf_der_sha256","threading_model");
            var path=PreparedDirectorJson.Text(m,"canonical_path");
            Require(path==PreparedDirectorJson.Text(expected.RootElement,"observed_module_path"));
            return await OpenModuleLeaseAsync(scope,parent,freshRoot,pinSha,m,verify,registry,heldName,ct).ConfigureAwait(false);
        }
        catch{scope.Dispose();throw;}
    }

    private static async Task<PreparedDirectorReviewedHostSecurityLease> OpenModuleLeaseAsync(RuntimeFileScope scope,
        LocalEditorialDirectoryChain parent,string freshRoot,string pinSha,JsonElement m,Func<string,SafeFileHandle,JsonObject> verify,
        Func<string,JsonObject> registry,Func<SafeFileHandle,string> heldName,CancellationToken ct)
    {
        // Exactly the same ordinary-file identity, signer, registry and mapped
        // module lease as v1. The successor parser cannot broaden the module row.
        var path=PreparedDirectorJson.Text(m,"canonical_path");
        Require(path==Local(path)&&path.EndsWith(".dll",StringComparison.OrdinalIgnoreCase)
            && !path.StartsWith(freshRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase));
        var size=PreparedDirectorJson.Integer(m,"bytes",1,ModuleLimit);var sha=Hash(m,"sha256");
        var clsid=PreparedDirectorJson.Text(m,"provider_clsid");Require(PreparedDirectorJournalPolicy.IsId(clsid));
        var publisher=PreparedDirectorJson.Text(m,"publisher");Require(publisher.Length is >=1 and <=256&&!publisher.Any(char.IsControl));
        var leaf=Hash(m,"signer_leaf_der_sha256");var threading=PreparedDirectorJson.Text(m,"threading_model");Require(threading=="Both");
        var file=scope.Pin(path,null,size,size);Require(file.Identity.FinalPath==path);
        await file.RequireHashAsync(sha,ct).ConfigureAwait(false);
        var ntPath=heldName(file.Handle);Require(ValidNtPath(ntPath));
        var lease=new PreparedDirectorReviewedHostSecurityLease(scope,file,parent,freshRoot,pinSha,sha,clsid,publisher,leaf,threading,ntPath,verify,registry,heldName);
        lease.RequireCurrent(ct);return lease;
    }

    private static bool ValidNtPath(string value)=>value.Length is >=8 and <=32767
        && value.StartsWith(@"\Device\",StringComparison.OrdinalIgnoreCase)&&!value.Any(char.IsControl);
    private static string Hash(JsonElement root,string field)
    {var value=PreparedDirectorJson.Hash(root,field);Require(PreparedDirectorRuntimeCandidatePins.IsHash(value));return value;}
    private static void Flag(JsonElement root,string field,bool value)
        =>Require(root.GetProperty(field).ValueKind==(value?JsonValueKind.True:JsonValueKind.False));
    private void RequireTrust()
    {
        using var document=PreparedDirectorJson.Parse(CanonicalJson.Serialize(_verify(_modulePath,_module.Handle)),Limit);
        var r=document.RootElement;PreparedDirectorJson.Exact(r,"verify_status","close_status","revocation_checks","provider_flags","ui_choice",
            "selected_leaf_der_sha256","publisher","selected_leaf_from_wvt");
        Require(PreparedDirectorJson.Integer(r,"verify_status",0,0)==0&&PreparedDirectorJson.Integer(r,"close_status",0,0)==0
            && PreparedDirectorJson.Integer(r,"revocation_checks",RevocationChecks,RevocationChecks)==RevocationChecks
            && PreparedDirectorJson.Integer(r,"provider_flags",ProviderFlags,ProviderFlags)==ProviderFlags
            && PreparedDirectorJson.Integer(r,"ui_choice",UiNone,UiNone)==UiNone);
        Flag(r,"selected_leaf_from_wvt",true);
        Require(Hash(r,"selected_leaf_der_sha256")==_leafSha&&PreparedDirectorJson.Text(r,"publisher")==_publisher);
    }
    private void RequireRegistration()
    {
        using var document=PreparedDirectorJson.Parse(CanonicalJson.Serialize(_registry(_clsid)),Limit);
        var r=document.RootElement;PreparedDirectorJson.Exact(r,"registry_view","provider_clsid","machine_provider_present","machine_inproc_path",
            "effective_inproc_path","threading_model","hkcu_clsid_override_present","registration_indirection_absent");
        Require(PreparedDirectorJson.Integer(r,"registry_view",64,64)==64&&PreparedDirectorJson.Text(r,"provider_clsid")==_clsid
            && PreparedDirectorJson.Text(r,"machine_inproc_path")==_modulePath&&PreparedDirectorJson.Text(r,"effective_inproc_path")==_modulePath
            && PreparedDirectorJson.Text(r,"threading_model")==_threading);
        Flag(r,"machine_provider_present",true);Flag(r,"hkcu_clsid_override_present",false);Flag(r,"registration_indirection_absent",true);
    }
    // Attached only during the existing owned-candidate deadline window. No extra checks.
    internal void SetStartupProgress(PreparedDirectorStartupProgress? progress)
        =>Volatile.Write(ref _startupProgress,progress);
    internal void RequireCurrent(CancellationToken ct)
    {
        using var measurement=Volatile.Read(ref _startupProgress)?.Measure(PreparedDirectorStartupProgress.MeasureKind.SecurityRequireCurrent);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed,this);Require(!_failed);ct.ThrowIfCancellationRequested();
            _scope.Recheck(ct);_recoveredScope?.Recheck(ct);
            _module.RequireHashAsync(_moduleSha,ct).GetAwaiter().GetResult();
            Require(_module.Length==_bytes&&_heldName(_module.Handle)==_ntPath);
            RequireRegistration();RequireTrust();RequireRegistration();
            _scope.Recheck(ct);ct.ThrowIfCancellationRequested();
        }
        catch{_failed=true;throw;}
    }
    internal void RequireFreshRunRoot(CancellationToken ct)
    {
        try
        {
            RequireCurrent(ct);_futureParent.Recheck();
            var root=_scope.DirectoryFor(_futureRoot);
            Require(root.Last.FinalPath==_futureRoot&&root.HasAncestor(_futureParent.Last));
            if(_freshRoot is not null)Require(_freshRoot.Last.SameDirectory(root.Last));
            _freshRoot=root;RequireCurrent(ct);RequireSuccessorPreStartCurrent(ct);
        }
        catch{_failed=true;throw;}
    }
    // Successor only. After the final existing trust recheck, re-observe
    // retained prior identities/ports/pending under the same GPU lease.
    // The old v1 path has no callback and does not add any OS observations.
    internal void RequireSuccessorPreStartCurrent(CancellationToken ct)
    {
        var current=_successorPreStart;if(current is null)return;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed,this);Require(!_failed);
            current(ct);
        }
        catch{_failed=true;throw;}
    }
    internal void ReserveRecoveredSuccessor(CancellationToken ct)
    {
        try
        {
            ObjectDisposedException.ThrowIf(_disposed,this);Require(!_failed);
            var reserve=_reserveRecoveredSuccessor;Require(reserve is not null);reserve!(ct);
        }
        catch{_failed=true;throw;}
    }
    internal void BindAbortContinuationIntent(PreparedDirectorRuntimeIntent intent,CancellationToken ct)
    {
        var bind=_bindAbortIntent;if(bind is null)return; // legacy candidate/recovery routes unchanged
        try{ObjectDisposedException.ThrowIf(_disposed,this);Require(!_failed);bind(intent,ct);}
        catch{_failed=true;throw;}
    }
    internal void ReserveAbortContinuation(CancellationToken ct)
    {
        try
        {
            ObjectDisposedException.ThrowIf(_disposed,this);Require(!_failed);
            var reserve=_reserveAbortContinuation;Require(reserve is not null);reserve!(ct);
        }
        catch{_failed=true;throw;}
    }
    private void ValidateMapped(string path,ulong moduleBase,JsonObject mapped)
    {
        Require(_freshRoot is not null&&path==_modulePath&&moduleBase!=0);
        using var document=PreparedDirectorJson.Parse(CanonicalJson.Serialize(mapped),Limit);
        var r=document.RootElement;PreparedDirectorJson.Exact(r,"allocation_base","memory_type","mapped_nt_path","query_complete","mapped_name_complete");
        Flag(r,"query_complete",true);Flag(r,"mapped_name_complete",true);
        Require(PreparedDirectorJson.Unsigned(r,"allocation_base")==moduleBase&&PreparedDirectorJson.Unsigned(r,"memory_type")==MemImage
            && PreparedDirectorJson.Text(r,"mapped_nt_path")==_ntPath);
    }
    internal void RequireObservedModule(string path,ulong moduleBase,JsonObject mapped,CancellationToken ct)
    {
        try
        {
            RequireCurrent(ct);ValidateMapped(path,moduleBase,mapped);
            Require(_lastMapping is null||_observedBase==moduleBase);
            _lastMapping=mapped.DeepClone().AsObject();_observedBase=moduleBase;
        }
        catch{_failed=true;throw;}
    }
    internal JsonObject? MeasureObservedModule(CancellationToken ct)
    {
        try
        {
            RequireCurrent(ct);if(_lastMapping is null)return null;
            ValidateMapped(_modulePath,_observedBase,_lastMapping);RequireCurrent(ct);
            return new JsonObject{["scope"]="reviewed_host_security_provider",["path"]=_modulePath,["bytes"]=_bytes,["sha256"]=_moduleSha,
                ["provider_clsid"]=_clsid,["publisher"]=_publisher,["signer_leaf_der_sha256"]=_leafSha};
        }
        catch{_failed=true;throw;}
    }
    public void Dispose()
    {
        if(_disposed)return;_disposed=true;_scope.Dispose();_recoveredScope?.Dispose();_abortPrefixScope?.Dispose();
    }

    // Registry keys are read-only observations, not immutable locks. One exact
    // Registry64 provider and machine/effective in-process class, no per-user override.
    private static JsonObject ReadRegistration(string clsid)
    {
        Require(PreparedDirectorJournalPolicy.IsId(clsid));var key="{"+clsid+"}";
        using var machine=RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,RegistryView.Registry64);
        using var effective=RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot,RegistryView.Registry64);
        using var user=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64);
        using var provider=machine.OpenSubKey(@"SOFTWARE\Microsoft\AMSI\Providers\"+key,false);
        using var machineClass=machine.OpenSubKey(@"SOFTWARE\Classes\CLSID\"+key,false);
        using var effectiveClass=effective.OpenSubKey(@"CLSID\"+key,false);
        using var userClass=user.OpenSubKey(@"Software\Classes\CLSID\"+key,false);
        using var userProvider=user.OpenSubKey(@"Software\Microsoft\AMSI\Providers\"+key,false);
        Require(provider is not null&&machineClass is not null&&effectiveClass is not null);
        using var machineInproc=machineClass!.OpenSubKey("InprocServer32",false);
        using var effectiveInproc=effectiveClass!.OpenSubKey("InprocServer32",false);
        Require(machineInproc is not null&&effectiveInproc is not null);
        static string Value(RegistryKey r,string name)
        {
            Require(r.GetValueKind(name)==RegistryValueKind.String);
            var value=r.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
            Require(value is string);return (string)value!;
        }
        static bool Direct(RegistryKey klass,RegistryKey inproc)
            =>!klass.GetSubKeyNames().Any(name=>ActivationRedirects.Contains(name,StringComparer.OrdinalIgnoreCase))
                && inproc.GetSubKeyNames().Length==0
                && inproc.GetValueNames().All(name=>name.Length==0||name.Equals("ThreadingModel",StringComparison.OrdinalIgnoreCase));
        var machinePath=Value(machineInproc!,"");var effectivePath=Value(effectiveInproc!,"");
        var threading=Value(machineInproc!,"ThreadingModel");Require(Value(effectiveInproc!,"ThreadingModel")==threading);
        return new JsonObject{["registry_view"]=64,["provider_clsid"]=clsid,["machine_provider_present"]=true,
            ["machine_inproc_path"]=machinePath,["effective_inproc_path"]=effectivePath,["threading_model"]=threading,
            ["hkcu_clsid_override_present"]=userClass is not null||userProvider is not null,
            ["registration_indirection_absent"]=Direct(machineClass!,machineInproc!)&&Direct(effectiveClass!,effectiveInproc!)};
    }

    // Native held NT file name and actual mapped IMAGE allocation from the
    // retained child handle. Never read or claim verification of process memory.
    internal static string ReadHeldNtName(SafeFileHandle handle)
    {
        var buffer=new char[32768];var length=GetFinalPathNameByHandleW(handle,buffer,buffer.Length,2);
        Require(length>0&&length<buffer.Length);var name=new string(buffer,0,length);Require(ValidNtPath(name));return name;
    }
    internal static JsonObject MeasureMappedImage(Process process,ulong moduleBase)
    {
        Require(moduleBase>0&&IntPtr.Size==8&&moduleBase<=long.MaxValue);
        var address=new IntPtr((long)moduleBase);var handle=process.SafeHandle;
        var queried=VirtualQueryEx(handle,address,out var memory,(nuint)Marshal.SizeOf<MemoryInformation>());
        var complete=queried==(nuint)Marshal.SizeOf<MemoryInformation>()&&memory.BaseAddress==address
            && memory.AllocationBase==address&&memory.State==MemCommit&&memory.RegionSize>0;
        var buffer=new char[32768];var length=K32GetMappedFileNameW(handle,address,buffer,(uint)buffer.Length);
        var nameComplete=length>0&&length<buffer.Length;
        var name=nameComplete?new string(buffer,0,(int)length):string.Empty;
        return new JsonObject{["allocation_base"]=unchecked((ulong)memory.AllocationBase.ToInt64()),["memory_type"]=memory.Type,
            ["mapped_nt_path"]=name,["query_complete"]=complete,["mapped_name_complete"]=nameComplete&&ValidNtPath(name)};
    }

    // Actual Authenticode trust over the already-held ordinary file. The selected
    // leaf comes from verified WVT state, not a separately extracted embedded cert.
    private static JsonObject VerifyAuthenticodePinned(string path,SafeFileHandle handle)
    {
        Require(IntPtr.Size==8&&!handle.IsInvalid&&!handle.IsClosed);
        var action=new Guid("00aac56b-cd44-11d0-8cc2-00c04fc295ee");
        var pathPointer=IntPtr.Zero;var filePointer=IntPtr.Zero;var addRef=false;
        int status,close;string? leaf=null,publisher=null;var selected=false;
        var data=new TrustData{Size=(uint)Marshal.SizeOf<TrustData>(),UiChoice=UiNone,RevocationChecks=RevocationChecks,
            UnionChoice=1,StateAction=1,ProviderFlags=ProviderFlags};
        try
        {
            handle.DangerousAddRef(ref addRef);pathPointer=Marshal.StringToCoTaskMemUni(path);
            var file=new TrustFile{Size=(uint)Marshal.SizeOf<TrustFile>(),Path=pathPointer,File=handle.DangerousGetHandle()};
            filePointer=Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());Marshal.StructureToPtr(file,filePointer,false);data.FileInfo=filePointer;
            try
            {
                status=WinVerifyTrust(new IntPtr(-1),ref action,ref data);
                if(status==0)
                {
                    Require(data.StateData!=IntPtr.Zero);
                    var provider=WTHelperProvDataFromStateData(data.StateData);Require(provider!=IntPtr.Zero);
                    var signer=WTHelperGetProvSignerFromChain(provider,0,false,0);
                    Require(signer!=IntPtr.Zero&&WTHelperGetProvSignerFromChain(provider,1,false,0)==IntPtr.Zero);
                    var signerInfo=Marshal.PtrToStructure<ProviderSigner>(signer);
                    Require(signerInfo.Size>=(uint)Marshal.SizeOf<ProviderSigner>()&&signerInfo.CertificateCount>0
                        && signerInfo.Error==0&&signerInfo.Signer!=IntPtr.Zero&&signerInfo.CertificateChain!=IntPtr.Zero);
                    var certificate=WTHelperGetProvCertFromChain(signer,0);Require(certificate!=IntPtr.Zero);
                    var providerCert=Marshal.PtrToStructure<ProviderCert>(certificate);
                    Require(providerCert.Size>=(uint)Marshal.SizeOf<ProviderCert>()&&providerCert.Certificate!=IntPtr.Zero
                        && providerCert.Error==0&&providerCert.TestCertificate==0&&providerCert.SelfSigned==0);
                    var context=Marshal.PtrToStructure<CertificateContext>(providerCert.Certificate);
                    Require(context.Encoded!=IntPtr.Zero&&context.EncodedLength is >0 and <=Limit);
                    var der=new byte[checked((int)context.EncodedLength)];Marshal.Copy(context.Encoded,der,0,der.Length);
                    using var cert=X509CertificateLoader.LoadCertificate(der);
                    leaf=Convert.ToHexStringLower(SHA256.HashData(der));publisher=cert.GetNameInfo(X509NameType.SimpleName,false);
                    Require(publisher.Length is >=1 and <=256&&!publisher.Any(char.IsControl));selected=true;
                }
            }
            finally{data.StateAction=2;close=WinVerifyTrust(new IntPtr(-1),ref action,ref data);}
        }
        finally
        {
            if(filePointer!=IntPtr.Zero)Marshal.FreeHGlobal(filePointer);
            if(pathPointer!=IntPtr.Zero)Marshal.FreeCoTaskMem(pathPointer);
            if(addRef)handle.DangerousRelease();
        }
        return new JsonObject{["verify_status"]=status,["close_status"]=close,["revocation_checks"]=RevocationChecks,
            ["provider_flags"]=ProviderFlags,["ui_choice"]=UiNone,["selected_leaf_der_sha256"]=leaf,["publisher"]=publisher,
            ["selected_leaf_from_wvt"]=selected};
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInformation
    {
        public IntPtr BaseAddress,AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State,Protect,Type;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile
    {
        public uint Size;
        public IntPtr Path,File,KnownSubject;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData,SipClientData;
        public int UiChoice,RevocationChecks,UnionChoice;
        public IntPtr FileInfo;
        public int StateAction;
        public IntPtr StateData,UrlReference;
        public int ProviderFlags,UiContext;
        public IntPtr SignatureSettings;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderSigner
    {
        public uint Size,VerifyTimeLow,VerifyTimeHigh,CertificateCount;
        public IntPtr CertificateChain;
        public uint SignerType;
        public IntPtr Signer;
        public uint Error,CounterSignerCount;
        public IntPtr CounterSigners,ChainContext;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCert
    {
        public uint Size;
        public IntPtr Certificate;
        public int Commercial,TrustedRoot,SelfSigned,TestCertificate;
        public uint RevokedReason,Confidence,Error;
        public IntPtr TrustListContext;
        public int TrustListSigner;
        public IntPtr CtlContext;
        public uint CtlError;
        public int IsCyclic;
        public IntPtr ChainElement;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct CertificateContext
    {
        public uint Encoding;
        public IntPtr Encoded;
        public uint EncodedLength;
        public IntPtr CertInfo,Store;
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern int GetFinalPathNameByHandleW(SafeFileHandle file,[Out] char[] path,int size,int flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    private static extern nuint VirtualQueryEx(SafeProcessHandle process,IntPtr address,out MemoryInformation information,nuint length);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern uint K32GetMappedFileNameW(SafeProcessHandle process,IntPtr address,[Out] char[] path,uint size);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll",ExactSpelling=true)]
    private static extern int WinVerifyTrust(IntPtr window,ref Guid action,ref TrustData data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll",ExactSpelling=true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll",ExactSpelling=true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider,uint signer,[MarshalAs(UnmanagedType.Bool)] bool counter,uint counterSigner);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll",ExactSpelling=true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer,uint cert);
}
