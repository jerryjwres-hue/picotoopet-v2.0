using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using static PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths;

namespace PicotooPet.Desktop.Services.ProductionReference;

// Source-only verified current-state adapter. It holds all 40 expected files
// (39 read-only pins plus the SAME exclusive armed HOLD stream) across both
// journal disposition callbacks. It never acquires/returns a GPU lease,
// changes policy, starts a process, or serves as owner authorization.
internal sealed class PreparedDirectorTerminalCurrentEvidence:PreparedDirectorTerminalDispositionBinder.ICurrentEvidence
{
    private readonly RuntimeFileScope _scope=new();
    private readonly ProductionSubmissionJournal _journal;
    private readonly Dictionary<string,(long Bytes,string Sha)> _expected;
    private readonly Dictionary<string,RuntimeFilePin> _pins=new(StringComparer.Ordinal);
    private readonly string _journalRoot,_holdPath,_runRoot;
    private readonly string[] _journalMembers,_protectedRoots;
    private readonly int[] _historical;
    private readonly Action _requireOwn;
    private readonly Action<int[],string[]> _processes;
    private readonly Action<int[]> _ports;
    private FileStream? _hold;
    private LocalEditorialIdentity? _holdIdentity;
    private PreparedDirectorHistoricalProcessCensus.TerminalOwnProcess? _ownIdentity;
    private int _samples;private bool _failed,_disposed;

    private PreparedDirectorTerminalCurrentEvidence(string journalRoot,ProductionSubmissionJournal journal,string holdPath,string runRoot,
        Dictionary<string,(long Bytes,string Sha)> expected,string[] journalMembers,int[] historical,string[] protectedRoots,
        Action requireOwn,Action<int[],string[]> processes,Action<int[]> ports)
    {
        _journalRoot=journalRoot;_journal=journal;_holdPath=holdPath;_runRoot=runRoot;_expected=expected;_journalMembers=journalMembers;
        _historical=(int[])historical.Clone();_protectedRoots=(string[])protectedRoots.Clone();_requireOwn=requireOwn;_processes=processes;_ports=ports;
    }

    // Actual adapter path uses fixed installed LocalAppData layout and actual
    // measured current-image/retained process identity. No public command is
    // wired to this method. A separate external exact owner release is required.
    internal static async Task<PreparedDirectorTerminalCurrentEvidence> OpenActualAsync(PreparedDirectorTerminalDispositionBinder.CurrentContract contract,
        CoreWorkerChallengeClient.ProcessImageMeasurement image,ProductionSubmissionJournal journal,CancellationToken ct)
    {
        var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Require(!string.IsNullOrWhiteSpace(local));
        var product=Path.Combine(Local(local),"PicotooPetV2");
        var own=new PreparedDirectorHistoricalProcessCensus.TerminalOwnProcess(image.Path);
        try
        {
            var result=await OpenCoreAsync(Path.Combine(product,"DesktopApp"),Path.Combine(product,"Desktop","settings.json"),P0ThreeShotAcceptanceGate.DefaultPath,
                ProductionSubmissionJournal.DefaultRoot,journal,contract.RunRoot,contract.CurrentRoot,contract.RollbackRoot,contract.CurrentVersion,contract.RollbackVersion,
                contract.ProtectedFiles,contract.Identities,contract.Roots,
                ()=>image.RequireCurrentAsync(ct).GetAwaiter().GetResult(),own.RequireAbsent,
                ids=>{PreparedDirectorRuntimeNetworkOwnership.RequireTerminalEndpointsIdle(ids,own.Pid);own.RequireCurrent();},ct).ConfigureAwait(false);
            result._ownIdentity=own;return result;
        }
        catch{own.Dispose();throw;}
    }

    // Pure TEMP test seam for injected current process/endpoint facts. This
    // has no production caller except OpenActualAsync above, which supplies
    // actual native observations. All protected file and journal work is real.
    internal static async Task<PreparedDirectorTerminalCurrentEvidence> OpenCoreAsync(string appRoot,string settingsPath,string holdPath,string journalRoot,
        ProductionSubmissionJournal journal,string runRoot,string currentRoot,string rollbackRoot,string currentVersion,string rollbackVersion,
        (string Path,long Bytes,string Sha)[] expected,int[] historical,string[] protectedRoots,Action requireOwn,Action<int[],string[]> processes,
        Action<int[]> ports,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(journal);ArgumentNullException.ThrowIfNull(requireOwn);ArgumentNullException.ThrowIfNull(processes);ArgumentNullException.ThrowIfNull(ports);
        ct.ThrowIfCancellationRequested();
        appRoot=ExactLocal(appRoot);settingsPath=ExactLocal(settingsPath);holdPath=ExactLocal(holdPath);journalRoot=ExactLocal(journalRoot);
        runRoot=ExactLocal(runRoot);currentRoot=ExactLocal(currentRoot);rollbackRoot=ExactLocal(rollbackRoot);
        Require(journal.TerminalDispositionJournalRoot==journalRoot&&holdPath==Path.Combine(journalRoot,"three-shot-acceptance.json")
            &&Path.GetFileName(settingsPath)=="settings.json"&&currentRoot==Path.Combine(appRoot,"versions",currentVersion)
            &&rollbackRoot==Path.Combine(appRoot,"versions",rollbackVersion)&&currentVersion!=rollbackVersion
            &&Path.GetFileName(currentRoot)==currentVersion&&Path.GetFileName(rollbackRoot)==rollbackVersion
            &&historical.Length is >0 and <=32&&historical.All(static id=>id>0)&&historical.Distinct().Count()==historical.Length
            &&protectedRoots.Length is >0 and <=128&&protectedRoots.All(value=>ExactLocal(value)==value)&&expected.Length==40);
        var map=new Dictionary<string,(long Bytes,string Sha)>(StringComparer.Ordinal);
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var row in expected)Require(ExactLocal(row.Path)==row.Path&&row.Bytes is >=0 and <=512L<<20
            &&PreparedDirectorRuntimeCandidatePins.IsHash(row.Sha)&&seen.Add(row.Path)&&map.TryAdd(row.Path,(row.Bytes,row.Sha)));
        var currentPointer=Path.Combine(appRoot,"current_version.json");var previousPointer=Path.Combine(appRoot,"previous_version.json");
        var exact=new HashSet<string>([currentPointer,previousPointer,settingsPath,Path.Combine(appRoot,"maintenance-exit-policy.v1"),holdPath,holdPath+".armed"],StringComparer.Ordinal);
        foreach(var install in new[]{currentRoot,rollbackRoot})
        {
            Require(exact.Add(Path.Combine(install,"Picotoo Pet AI.exe")));
            Require(exact.Add(Path.Combine(install,"tools","diagnostics","PicotooPet.Desktop.Diagnostics.exe")));
            Require(exact.Add(Path.Combine(install,"media-native","PicotooPet.LocalEditorialMedia.v1.dll")));
        }
        var members=map.Keys.Where(path=>Path.GetDirectoryName(path)==journalRoot&&Path.GetFileName(path).EndsWith(".submission.json",StringComparison.Ordinal))
            .OrderBy(static path=>path,StringComparer.Ordinal).ToArray();
        Require(members.Length==28);
        foreach(var member in members)Require(PreparedDirectorRuntimeCandidatePins.IsHash(Path.GetFileName(member)[..^".submission.json".Length])&&exact.Add(member));
        Require(exact.SetEquals(map.Keys));
        var result=new PreparedDirectorTerminalCurrentEvidence(journalRoot,journal,holdPath,runRoot,map,members,historical,protectedRoots,requireOwn,processes,ports);
        try
        {
            // All directories are pinned before path use. The policy is never
            // opened with a conflicting shared pin; use existing exact armed
            // HOLD acquisition, then verify its SAME exclusive handle.
            foreach(var dir in new[]{appRoot,currentRoot,rollbackRoot,journalRoot,Path.GetDirectoryName(settingsPath)!,runRoot})
                Require(result._scope.DirectoryFor(dir).Last.FinalPath==dir);
            var hold=P0ThreeShotAcceptanceGate.RequireRecoveryHoldAtPath(holdPath);
            if(hold is not FileStream stream){hold.Dispose();throw Invalid();}
            result._hold=stream;result._holdIdentity=LocalEditorialIdentity.Read(stream.SafeFileHandle,directory:false);
            Require(result._holdIdentity.FinalPath==holdPath);
            result.RequireHeldPolicy(ct);
            foreach(var row in map)
            {
                if(row.Key==holdPath)continue;
                ct.ThrowIfCancellationRequested();var pin=result._scope.Pin(row.Key,null,row.Value.Bytes,row.Value.Bytes);Require(pin.Identity.FinalPath==row.Key);
                await pin.RequireHashAsync(row.Value.Sha,ct).ConfigureAwait(false);result._pins.Add(row.Key,pin);
            }
            await result.RequirePointerAsync(currentPointer,currentRoot,currentVersion,ct).ConfigureAwait(false);
            await result.RequirePointerAsync(previousPointer,rollbackRoot,rollbackVersion,ct).ConfigureAwait(false);
            foreach(var leaf in new[]{"input","output","previews"})
            {
                var path=Path.Combine(runRoot,leaf);Require(result._scope.DirectoryFor(path).Last.FinalPath==path);
            }
            result.RequireFileState(ct);return result;
        }
        catch{result.Dispose();throw;}
    }

    // Two actual samples when called by the existing Core disposition CAS,
    // under its exclusive GPU lock and outside journal.lock. A late failed
    // sample permanently poisons this retained adapter; never retry.
    internal void RequireCurrent(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);Require(!_failed&&_samples<2);
        try
        {
            ct.ThrowIfCancellationRequested();RequireFileState(ct);
            _requireOwn();
            _processes((int[])_historical.Clone(),(string[])_protectedRoots.Clone());
            _ports((int[])_historical.Clone());
            RequireFileState(ct);ct.ThrowIfCancellationRequested();_samples++;
        }
        catch{_failed=true;throw;}
    }

    void PreparedDirectorTerminalDispositionBinder.ICurrentEvidence.RequireCurrent(CancellationToken ct)=>RequireCurrent(ct);
    private void RequireFileState(CancellationToken ct)
    {
        // The original expected hashes were measured on these SAME ordinary
        // handles. Read sharing excludes write/delete, and all parent/file
        // identities and lengths are rechecked each sample. The small policy
        // bytes are rehashed directly from its exclusive handle every time.
        _scope.Recheck(ct);RequireHeldPolicy(ct);
        var paths=Directory.EnumerateFileSystemEntries(_journalRoot,"*.submission.json").Take(29).OrderBy(static path=>path,StringComparer.Ordinal).ToArray();
        Require(paths.SequenceEqual(_journalMembers,StringComparer.Ordinal)&&_journal.Pending(pruneSettled:false).Count==0);
        Require(!PreparedDirectorRuntimeCandidatePins.PathExists(Path.Combine(_journalRoot,"flux-draft-in-progress.json")));
        foreach(var leaf in new[]{"input","output","previews"})
        {
            var dir=_scope.DirectoryFor(Path.Combine(_runRoot,leaf));dir.Recheck();Require(!Directory.EnumerateFileSystemEntries(dir.Last.FinalPath).Any());
        }
        _scope.Recheck(ct);
    }

    private void RequireHeldPolicy(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();_scope.DirectoryFor(Path.GetDirectoryName(_holdPath)!).Recheck();
        var stream=_hold??throw Invalid();var identity=_holdIdentity??throw Invalid();var expected=_expected[_holdPath];
        Require(identity==LocalEditorialIdentity.Read(stream.SafeFileHandle,directory:false)&&identity.FinalPath==_holdPath
            &&identity.Length==expected.Bytes&&stream.Length==expected.Bytes&&expected.Bytes is >0 and <=512);
        stream.Position=0;
        try
        {
            var bytes=new byte[(int)expected.Bytes];stream.ReadExactly(bytes);
            Require(stream.ReadByte()==-1&&PreparedDirectorJson.Digest(bytes)==expected.Sha);
            using var doc=PreparedDirectorJson.Parse(bytes,512);var root=doc.RootElement;PreparedDirectorJson.Exact(root,"schema_version","mode");
            Require(PreparedDirectorJson.Text(root,"schema_version")=="1.0"&&PreparedDirectorJson.Text(root,"mode")=="hold"
                &&identity==LocalEditorialIdentity.Read(stream.SafeFileHandle,directory:false));
        }
        finally{stream.Position=0;}
    }

    private async Task RequirePointerAsync(string pointer,string versionRoot,string version,CancellationToken ct)
    {
        var bin=Path.Combine(versionRoot,"Picotoo Pet AI.exe");var diag=Path.Combine(versionRoot,"tools","diagnostics","PicotooPet.Desktop.Diagnostics.exe");
        var bytes=await _pins[pointer].ReadBytesAsync(64<<10,ct).ConfigureAwait(false);
        using var doc=PreparedDirectorJson.Parse(bytes,64<<10);FinalVideoQaMediaProbe.RejectDuplicates(doc.RootElement);var root=doc.RootElement;
        PreparedDirectorJson.Exact(root,"version","product_version","path","executable","activated_at","executable_sha256","diagnostic_sha256","shortcut_state");
        var product=PreparedDirectorJson.Text(root,"product_version");var activated=PreparedDirectorJson.Text(root,"activated_at");
        Require(product.Length is >0 and <=128&&activated.Length is >0 and <=64
            &&DateTimeOffset.TryParse(activated,CultureInfo.InvariantCulture,DateTimeStyles.None,out var activatedUtc)&&activatedUtc.Offset==TimeSpan.Zero
            &&PreparedDirectorJson.Text(root,"version")==version&&PreparedDirectorJson.Text(root,"path")==versionRoot&&PreparedDirectorJson.Text(root,"executable")==bin
            &&PreparedDirectorJson.Hash(root,"executable_sha256")==_expected[bin].Sha&&PreparedDirectorJson.Hash(root,"diagnostic_sha256")==_expected[diag].Sha);
        var shortcuts=root.GetProperty("shortcut_state");Require(shortcuts.ValueKind==JsonValueKind.Array&&shortcuts.GetArrayLength()<=32);
    }
    private static string ExactLocal(string value){var path=Local(value);Require(path==value);return path;}
    private static InvalidDataException Invalid()=>new("PREPARED_DIRECTOR_TERMINAL_CURRENT_EVIDENCE_HELD");
    public void Dispose()
    {
        if(_disposed)return;_disposed=true;
        try{_hold?.Dispose();}finally{try{_scope.Dispose();}finally{_ownIdentity?.Dispose();}}
    }
}
