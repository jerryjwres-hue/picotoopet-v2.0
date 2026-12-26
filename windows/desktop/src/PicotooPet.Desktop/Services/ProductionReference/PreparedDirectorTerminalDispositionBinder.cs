using System.Globalization;
using System.IO;
using System.Text.Json;
using PicotooPet.Desktop.Core.Contracts;
using PicotooPet.Desktop.Core.Production;
using static PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths;

namespace PicotooPet.Desktop.Services.ProductionReference;

// Internal inactive binder with verified-current path and explicit synthetic
// test seam. No shipping command or default owner release. The trusted
// future operator must independently verify the exact external release.
// Digests and self-written local JSON do not authenticate a user.
internal static class PreparedDirectorTerminalDispositionBinder
{
    private const int Limit=64<<10,ManifestLimit=16<<20;
    private const string ActionName="QUARANTINE_TERMINAL_DIAGNOSTIC_NO_RETRY";
    private static readonly string[] Authority=["runtime_readiness_verified","enrollment_allowed","render_or_post_allowed","successor_allowed"];
    private static readonly string[] ScopeHashes=["new_outer_artifact_sha256","new_zip_sha256","new_build_sha256","old_build_sha256",
        "profile_manifest_sha256","original_manifest_sha256","marker_sha256","original_consumed_use_sha256","continuation_use_sha256"];
    private static readonly string[] ScopeFields=[..Authority,..ScopeHashes,"schema","action","candidate_only","no_post","new_source_head","new_source_ref",
        "new_github_run_id","new_number","new_artifact_id","new_zip_path","new_zip_bytes","new_executable_path","new_executable_bytes","old_run_id",
        "predecessor_run_id","old_source_head","old_github_run_id","fresh_run_root","evidence"];
    private static readonly string[] RoleNames=["outer","parent","precheck","verifier","mirror","continuation_pin","profile","original_manifest",
        "official_receipt","official_manifest","official_exe","current_observation","protected_precheck"];
    private static readonly string[] ProofLeaves=["terminal-disposition-scope.json","terminal-disposition-owner-decision.json","terminal-disposition-pin.json"];
    private static readonly string[] RunDirectories=["appdata","base","cache","ComfyUI","cwd","home","input","localappdata","output","previews","standalone-env","temp","user","web"];
    private static readonly string[] CurrentTrue=["candidate_only","no_post","protected_unchanged","journal_unchanged","installed_unchanged","rollback_unchanged",
        "explicit_hold","identities_absent","retained_paths_idle","fixed_ports_idle","marker_unchanged","flux_absent","observations_absent"];
    private sealed record Role(string Path,long Bytes,string Sha);
    internal sealed record CurrentContract(string ScopeSha,string CurrentSha,string RunRoot,string CurrentRoot,string RollbackRoot,string CurrentVersion,
        string RollbackVersion,int[] Identities,string[] Roots,(string Path,long Bytes,string Sha)[] ProtectedFiles);
    internal interface ICurrentEvidence:IDisposable{void RequireCurrent(CancellationToken ct);}
    private sealed class InjectedCurrent(CurrentContract contract,Action<string,string,int[],string[],(string Path,long Bytes,string Sha)[]> sample):ICurrentEvidence
    {
        public void RequireCurrent(CancellationToken ct)
        {ct.ThrowIfCancellationRequested();sample(contract.ScopeSha,contract.CurrentSha,(int[])contract.Identities.Clone(),(string[])contract.Roots.Clone(),
            ((string Path,long Bytes,string Sha)[])contract.ProtectedFiles.Clone());}
        public void Dispose(){}
    }
    // TEMP-only injection seam; the verified path below does not accept a
    // caller-supplied current callback. Neither path has a shipping entry.
    internal static Task ReconcileCoreAsync(string proofRoot,string scopeSha,string decisionSha,string pinSha,
        string measuredImagePath,string measuredImageSha,string journalRoot,ProductionSubmissionJournal journal,
        Action<string,string,string,string> requireExternalOwnerRelease,Action<string,string,int[],string[],(string Path,long Bytes,string Sha)[]> requireCurrent,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requireCurrent);
        return ReconcileBoundAsync(proofRoot,scopeSha,decisionSha,pinSha,measuredImagePath,measuredImageSha,journalRoot,journal,requireExternalOwnerRelease,
            contract=>Task.FromResult<ICurrentEvidence>(new InjectedCurrent(contract,requireCurrent)),ct);
    }
    // The later terminal-only EXE entry must supply independently verified
    // external release of these exact digests. No default/no-op verifier,
    // owner authentication mechanism, or Program route is introduced here.
    internal static async Task ReconcileVerifiedCurrentAsync(string proofRoot,string scopeSha,string decisionSha,string pinSha,
        Action<string,string,string,string> requireExternalOwnerRelease,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requireExternalOwnerRelease);
        using var image=await CoreWorkerChallengeClient.MeasureProcessImageAsync(ct).ConfigureAwait(false);
        var root=ProductionSubmissionJournal.DefaultRoot;var journal=new ProductionSubmissionJournal(root);
        await ReconcileBoundAsync(proofRoot,scopeSha,decisionSha,pinSha,image.Path,image.Sha256,root,journal,requireExternalOwnerRelease,
            async contract=>await PreparedDirectorTerminalCurrentEvidence.OpenActualAsync(contract,image,journal,ct).ConfigureAwait(false),ct).ConfigureAwait(false);
    }
    private static async Task ReconcileBoundAsync(string proofRoot,string scopeSha,string decisionSha,string pinSha,
        string measuredImagePath,string measuredImageSha,string journalRoot,ProductionSubmissionJournal journal,
        Action<string,string,string,string> requireExternalOwnerRelease,Func<CurrentContract,Task<ICurrentEvidence>> openCurrent,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(journal);ArgumentNullException.ThrowIfNull(requireExternalOwnerRelease);ArgumentNullException.ThrowIfNull(openCurrent);
        ct.ThrowIfCancellationRequested();
        foreach(var hash in new[]{scopeSha,decisionSha,pinSha,measuredImageSha})Require(PreparedDirectorRuntimeCandidatePins.IsHash(hash));
        // Separate external release before any proof path is opened.
        requireExternalOwnerRelease(scopeSha,decisionSha,measuredImageSha,pinSha);
        proofRoot=Local(proofRoot);journalRoot=Local(journalRoot);measuredImagePath=Local(measuredImagePath);
        Require(journal.TerminalDispositionJournalRoot==journalRoot);
        using var scope=new RuntimeFileScope();
        var proofDir=scope.DirectoryFor(proofRoot);var journalDir=scope.DirectoryFor(journalRoot);
        Require(proofDir.Last.FinalPath==proofRoot&&journalDir.Last.FinalPath==journalRoot&&!proofDir.HasAncestor(journalDir.Last)&&!journalDir.HasAncestor(proofDir.Last));
        RequireMembership(proofDir,ProofLeaves,[]);
        var scopeRaw=await ReadFixedAsync(scope,proofDir,ProofLeaves[0],scopeSha,ct).ConfigureAwait(false);
        var decisionRaw=await ReadFixedAsync(scope,proofDir,ProofLeaves[1],decisionSha,ct).ConfigureAwait(false);
        var pinRaw=await ReadFixedAsync(scope,proofDir,ProofLeaves[2],pinSha,ct).ConfigureAwait(false);
        using var scopeDoc=Canonical(scopeRaw);var value=scopeDoc.RootElement;
        PreparedDirectorJson.Exact(value,ScopeFields);RequireNoAuthority(value,"picotoopet.prepared-director-terminal-disposition-scope/1");
        foreach(var hash in ScopeHashes)_=Hash(value,hash);
        Require(IsCommit(Text(value,"new_source_head"))&&IsCommit(Text(value,"old_source_head"))&&Text(value,"new_source_head")!=Text(value,"old_source_head")
            &&Digits(Text(value,"new_github_run_id"))&&Digits(Text(value,"old_github_run_id"))&&Text(value,"new_github_run_id")!=Text(value,"old_github_run_id")
            &&Digits(Text(value,"new_number"))&&Digits(Text(value,"new_artifact_id"))&&Label(Text(value,"new_source_ref"),256)
            &&PreparedDirectorJournalPolicy.IsId(Text(value,"old_run_id"))&&PreparedDirectorJournalPolicy.IsId(Text(value,"predecessor_run_id"))
            &&Text(value,"old_run_id")!=Text(value,"predecessor_run_id")&&Hash(value,"new_build_sha256")==measuredImageSha
            &&Hash(value,"new_build_sha256")!=Hash(value,"old_build_sha256")&&ExactPath(value,"new_executable_path")==measuredImagePath);
        using var decisionDoc=Canonical(decisionRaw);var decision=decisionDoc.RootElement;
        PreparedDirectorJson.Exact(decision,"schema","action","scope_sha256","approval_request_id","approval_response_id","approved_utc","new_build_sha256","old_run_id",
            "marker_sha256","original_consumed_use_sha256","continuation_use_sha256","candidate_only","no_post","successor_allowed","runtime_readiness_verified","enrollment_allowed","render_or_post_allowed");
        RequireNoAuthority(decision,"picotoopet.prepared-director-terminal-disposition-owner-decision/1");
        Require(Hash(decision,"scope_sha256")==scopeSha&&Label(Text(decision,"approval_request_id"),256)&&Label(Text(decision,"approval_response_id"),256)
            &&Text(decision,"approval_request_id")!=Text(decision,"approval_response_id")&&Utc(Text(decision,"approved_utc")));
        foreach(var hash in new[]{"new_build_sha256","marker_sha256","original_consumed_use_sha256","continuation_use_sha256"})Require(Hash(decision,hash)==Hash(value,hash));
        Require(Text(decision,"old_run_id")==Text(value,"old_run_id"));
        var map=value.GetProperty("evidence");PreparedDirectorJson.Exact(map,RoleNames);
        var roles=new Dictionary<string,Role>(StringComparer.Ordinal);var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var name in RoleNames)
        {
            var row=map.GetProperty(name);PreparedDirectorJson.Exact(row,"path","bytes","sha256");
            var path=ExactPath(row,"path");var max=name=="official_exe"?512L<<20:name=="original_manifest"?ManifestLimit:Limit;
            Require(seen.Add(path)&&!Inside(path,proofRoot)&&!Inside(path,journalRoot));
            roles.Add(name,new(path,Number(row,"bytes",1,max),Hash(row,"sha256")));
        }
        var runRoot=ExactPath(value,"fresh_run_root");var witness=Path.GetDirectoryName(runRoot)!;
        var witnessDir=scope.DirectoryFor(witness);var runDir=scope.DirectoryFor(runRoot);
        Require(witnessDir.Last.FinalPath==witness&&runDir.Last.FinalPath==runRoot&&runDir.HasAncestor(witnessDir.Last)
            &&Path.GetFileName(runRoot)=="candidate-run"&&Path.GetFileName(witness)=="installed-abort-continuation-"+Hash(value,"original_consumed_use_sha256"));
        Require(!witnessDir.HasAncestor(proofDir.Last)&&!proofDir.HasAncestor(witnessDir.Last)&&!witnessDir.HasAncestor(journalDir.Last)&&!journalDir.HasAncestor(witnessDir.Last));
        foreach(var pair in new[]{("outer","outer-acceptance-private.json"),("parent","own-parent.json"),("precheck","precheck.json"),("verifier","outer-startup-progress-verification-private.json")})
            Require(roles[pair.Item1].Path==Path.Combine(witness,pair.Item2));
        Require(roles["mirror"].Path==Path.Combine(runRoot,"prepared-runtime-snapshot.json")
            &&Path.GetFileName(roles["continuation_pin"].Path)=="installed-profile-abort-continuation-pin.json"
            &&roles["official_exe"].Path==measuredImagePath&&roles["official_exe"].Sha==measuredImageSha
            &&roles["official_exe"].Bytes==Number(value,"new_executable_bytes",1,512L<<20)
            &&roles["profile"].Sha==Hash(value,"profile_manifest_sha256")&&roles["original_manifest"].Sha==Hash(value,"original_manifest_sha256"));
        foreach(var role in RoleNames.Except(["outer","parent","precheck","verifier","mirror"],StringComparer.Ordinal))Require(!Inside(roles[role].Path,witness));
        // Keep all evidence file/ancestor identities held through both current
        // checks. The live marker is deliberately NOT permanently read-pinned.
        var files=new Dictionary<string,RuntimeFilePin>(StringComparer.Ordinal);
        var raw=new Dictionary<string,byte[]>(StringComparer.Ordinal);
        foreach(var role in RoleNames)
        {
            ct.ThrowIfCancellationRequested();var row=roles[role];var pin=scope.Pin(row.Path,null,row.Bytes,row.Bytes);Require(pin.Identity.FinalPath==row.Path);
            files.Add(role,pin);
            if(role=="official_exe"){await pin.RequireHashAsync(row.Sha,ct).ConfigureAwait(false);continue;}
            var bytes=await pin.ReadBytesAsync(role=="original_manifest"?ManifestLimit:Limit,ct).ConfigureAwait(false);
            Require(PreparedDirectorJson.Digest(bytes)==row.Sha);raw.Add(role,bytes);
        }
        RequireOfficial(value,roles,raw);
        using var currentDoc=PreparedDirectorJson.Parse(raw["current_observation"],Limit);var observed=currentDoc.RootElement;
        var protectedFiles=RequireObservedCurrent(observed,value,roles["protected_precheck"].Sha,raw["protected_precheck"],journalRoot);
        using var corePinDoc=Canonical(pinRaw);var corePin=corePinDoc.RootElement;
        Require(Hash(corePin,"historical_evidence_sha256")==scopeSha&&Hash(corePin,"owner_decision_sha256")==decisionSha
            &&Hash(corePin,"current_observation_sha256")==roles["current_observation"].Sha&&Hash(corePin,"build_sha256")==Hash(value,"old_build_sha256")
            &&Text(corePin,"source")==Text(value,"old_source_head")&&Text(corePin,"github_run_id")==Text(value,"old_github_run_id")
            &&Text(corePin,"run_id")==Text(value,"old_run_id")&&Text(corePin,"predecessor_run_id")==Text(value,"predecessor_run_id")
            &&Text(corePin,"fresh_run_root")==runRoot);
        foreach(var hash in new[]{"profile_manifest_sha256","original_manifest_sha256","marker_sha256","original_consumed_use_sha256","continuation_use_sha256"})
            Require(Hash(corePin,hash)==Hash(value,hash));
        var evidence=PreparedDirectorTerminalDiagnosticDisposition.Parse(pinRaw,pinSha,raw["outer"],raw["parent"],raw["precheck"],raw["verifier"],raw["mirror"],raw["continuation_pin"]);
        var approvedSettled=protectedFiles.Where(row=>Path.GetDirectoryName(row.Path)==journalRoot&&Path.GetFileName(row.Path).EndsWith(".submission.json",StringComparison.Ordinal))
            .Select(static row=>(FileName:Path.GetFileName(row.Path),Sha256:row.Sha)).ToArray();
        Require(ProductionSubmissionJournal.TerminalSettledBaselineSha(approvedSettled)==evidence.Digest("settled_baseline_sha256"));
        var profile=await PreparedDirectorInstalledLaunchProfile.ReadDescriptorAsync(scope,roles["profile"].Path,roles["profile"].Sha,ct).ConfigureAwait(false);
        Require(profile.OriginalPath==roles["original_manifest"].Path&&profile.OriginalSha256==roles["original_manifest"].Sha);
        var summary=await PreparedDirectorRuntimeCandidatePins.ReadDocumentSummaryAsync(scope,profile.OriginalPath,profile.OriginalSha256,ct).ConfigureAwait(false);
        using var mirrorDoc=PreparedDirectorJson.Parse(raw["mirror"],Limit);
        Require(Number(mirrorDoc.RootElement,"files_count",summary.MirrorFileCount,summary.MirrorFileCount)==summary.MirrorFileCount
            &&Number(mirrorDoc.RootElement,"bytes",summary.MirrorBytes,summary.MirrorBytes)==summary.MirrorBytes);
        var old=await PreparedDirectorInstalledAbortContinuationProof.ReadForTerminalAsync(scope,roles["continuation_pin"].Path,roles["continuation_pin"].Sha,
            profile,summary,evidence.Digest("build_sha256"),runRoot,journalRoot,ct).ConfigureAwait(false);
        Require(old.Prior.Failed.Recovery.RunId==evidence.PredecessorRunId&&old.UseSha==evidence.Digest("original_consumed_use_sha256")
            &&old.OuterSha==evidence.Digest("original_aborted_outer_sha256")&&old.PinSha==evidence.Digest("continuation_pin_sha256")
            &&old.BuildSha==Hash(value,"old_build_sha256")&&old.Identities.All(item=>item.Creation<evidence.ParentCreation));
        var lineage=old.Prior.Failed.Transition;
        Require(Hash(value,"new_build_sha256")!=old.Prior.BuildSha&&Hash(value,"new_build_sha256")!=old.Prior.RecoveryBuild
            &&Hash(value,"new_build_sha256")!=old.Prior.Failed.Recovery.PriorBuildSha256&&!lineage.HistoricalBuilds.Contains(Hash(value,"new_build_sha256"),StringComparer.Ordinal)
            &&Text(value,"new_source_head")!=old.Prior.Source&&Text(value,"new_source_head")!=old.Prior.RecoverySource&&Text(value,"new_source_head")!=old.Prior.Failed.Source
            &&!lineage.HistoricalSources.Contains(Text(value,"new_source_head"),StringComparer.Ordinal)&&Text(value,"new_github_run_id")!=old.Prior.WorkflowRun
            &&Text(value,"new_github_run_id")!=old.Prior.RecoveryWorkflow&&Text(value,"new_github_run_id")!=old.Prior.Failed.WorkflowRun
            &&!lineage.HistoricalWorkflows.Contains(Text(value,"new_github_run_id"),StringComparer.Ordinal));
        PreparedDirectorInstalledPartialPrefix.RequireRecordedEvidence(scope,old.AbortedRoot,summary.CopyEntries,old.Partial,ct);
        using var outerDoc=PreparedDirectorJson.Parse(raw["outer"],Limit);var outer=outerDoc.RootElement;
        using var preDoc=PreparedDirectorJson.Parse(raw["precheck"],Limit);var pre=preDoc.RootElement;
        Require(Text(pre,"current")==Text(observed,"current_version")&&Text(pre,"rollback")==Text(observed,"rollback_version"));
        var ids=old.Identities.Select(static item=>item.Pid).Append(evidence.ParentPid).Append(evidence.ChildPid)
            .Concat(outer.GetProperty("unexpected_processes").EnumerateArray().Select(item=>(int)Number(item,"pid",1,int.MaxValue))).ToArray();
        Require(ids.Length is >4 and <=32&&ids.Distinct().Count()==ids.Length);
        var roots=old.ProtectedRoots.Concat([witness,runRoot,proofRoot,journalRoot,Path.GetDirectoryName(measuredImagePath)!])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();Require(roots.Length is >0 and <=128);
        var oldUse=Path.Combine(journalRoot,"prepared-director-installed-successor-"+evidence.PredecessorRunId+".intent.json");
        var newUse=Path.Combine(journalRoot,"prepared-director-installed-abort-continuation-"+evidence.PredecessorRunId+".intent.json");
        foreach(var item in new[]{(oldUse,"original_consumed_use_sha256"),(newUse,"continuation_use_sha256")})
        {
            var pin=scope.Pin(item.Item1,journalDir,1,Limit);Require(pin.Identity.FinalPath==item.Item1);
            await pin.RequireHashAsync(evidence.Digest(item.Item2),ct).ConfigureAwait(false);
        }
        PreparedDirectorInstalledAbortContinuationProof.RequireWitnessMembership(witnessDir,ct);
        var cache=PreparedDirectorInstalledAbortContinuationProof.ReadCacheMembers(scope,witnessDir,ct);
        RequireRun(scope,runDir,ct);
        // Current observations are freshly provided twice by the trusted
        // adapter under the Core GPU lock, not inferred from captured JSON.
        // No production adapter or external release implementation is shipped.
        // Acquire the verified read-only HOLD/protection custody before Core's
        // exclusive disposal lock, retain it until after the CAS returns.
        requireExternalOwnerRelease(scopeSha,decisionSha,measuredImageSha,pinSha);
        var contract=new CurrentContract(scopeSha,roles["current_observation"].Sha,runRoot,ExactPath(observed,"current_root"),ExactPath(observed,"rollback_root"),
            Text(observed,"current_version"),Text(observed,"rollback_version"),ids,roots,protectedFiles);
        using var currentEvidence=await openCurrent(contract).ConfigureAwait(false);
        journal.QuarantinePreparedDirectorTerminalDiagnostic(evidence,approvedSettled,()=>
        {
            ct.ThrowIfCancellationRequested();requireExternalOwnerRelease(scopeSha,decisionSha,measuredImageSha,pinSha);
            scope.Recheck(ct);RequireMembership(proofDir,ProofLeaves,[]);
            PreparedDirectorInstalledAbortContinuationProof.RequireDocumentsCurrent(scope,old,ct);
            PreparedDirectorInstalledAbortContinuationProof.RequireWitnessMembership(witnessDir,ct);
            Require(cache.SequenceEqual(PreparedDirectorInstalledAbortContinuationProof.ReadCacheMembers(scope,witnessDir,ct),StringComparer.Ordinal));
            RequireRun(scope,runDir,ct);
            // Same no-follow held bytes/hash but release before the journal CAS
            // needs atomic rename. Core rechecks raw marker under both locks.
            using(var markerScope=new RuntimeFileScope())
            {
                var markerPath=Path.Combine(journalRoot,"prepared-director-runtime-in-progress.json");
                var marker=markerScope.Pin(markerPath,null,1,4096);Require(marker.Identity.FinalPath==markerPath);
                var bytes=marker.ReadBytesAsync(4096,ct).GetAwaiter().GetResult();
                Require(bytes.AsSpan().SequenceEqual(evidence.MarkerBytes())&&PreparedDirectorJson.Digest(bytes)==evidence.MarkerSha);
            }
            currentEvidence.RequireCurrent(ct);
            scope.Recheck(ct);RequireRun(scope,runDir,ct);ct.ThrowIfCancellationRequested();
        });
    }

    private static void RequireOfficial(JsonElement scope,Dictionary<string,Role> roles,Dictionary<string,byte[]> raw)
    {
        using var receiptDoc=PreparedDirectorJson.Parse(raw["official_receipt"],Limit);var receipt=receiptDoc.RootElement;
        PreparedDirectorJson.Exact(receipt,"verdict","number","run","source_head","source_ref","zip","zip_sha256","zip_size","manifest","manifest_sha256",
            "payload_count","immutable_lifecycle_files","exe","native");
        var official=Path.GetDirectoryName(roles["official_receipt"].Path)!;var image=roles["official_exe"];
        Require(Path.GetFileName(roles["official_receipt"].Path)=="independent-r9-windows-artifact-verification.json"
            &&roles["official_manifest"].Path==Path.Combine(official,"release-manifest.json")
            &&image.Path==Path.Combine(official,"isolated-payload-only-"+Text(scope,"new_number"),"Picotoo Pet AI.exe")
            &&Path.GetDirectoryName(ExactPath(scope,"new_zip_path"))==official&&Text(receipt,"verdict")=="VERIFIED_OFFICIAL_R9_EVALUATION_ARTIFACT_NOT_INSTALLED"
            &&Text(receipt,"number")==Text(scope,"new_number")&&Text(receipt,"run")==Text(scope,"new_github_run_id")
            &&Text(receipt,"source_head")==Text(scope,"new_source_head")&&Text(receipt,"source_ref")==Text(scope,"new_source_ref")
            &&ExactPath(receipt,"zip")==ExactPath(scope,"new_zip_path")&&Hash(receipt,"zip_sha256")==Hash(scope,"new_zip_sha256")
            &&Number(receipt,"zip_size",1,512L<<20)==Number(scope,"new_zip_bytes",1,512L<<20)
            &&ExactPath(receipt,"manifest")==roles["official_manifest"].Path&&Hash(receipt,"manifest_sha256")==roles["official_manifest"].Sha);
        _=Number(receipt,"payload_count",15,15);_=Number(receipt,"immutable_lifecycle_files",9,9);
        var exe=receipt.GetProperty("exe");var native=receipt.GetProperty("native");
        foreach(var row in new[]{exe,native})PreparedDirectorJson.Exact(row,"path","sha256","size_bytes");
        Require(Text(exe,"path")=="Picotoo Pet AI.exe"&&Hash(exe,"sha256")==image.Sha&&Number(exe,"size_bytes",image.Bytes,image.Bytes)==image.Bytes
            &&Text(native,"path")=="media-native/PicotooPet.LocalEditorialMedia.v1.dll");_=Hash(native,"sha256");_=Number(native,"size_bytes",1,10L<<20);
        using var manifestDoc=PreparedDirectorJson.Parse(raw["official_manifest"],Limit);var manifest=manifestDoc.RootElement;
        PreparedDirectorJson.Exact(manifest,"schema_version","release_type","version","product_version","target","sdk_version","validation_scope","full_release",
            "p0_hold_aware","secure_tunnel_package","built_at","commit","build_commit","source_head","source_ref","github_repository","github_run_id","github_run_attempt",
            "github_workflow_ref","native_ci_verified","user_install_allowed","signature","files");
        Require(Text(manifest,"schema_version")=="2.3.0"&&Text(manifest,"release_type")=="prebuilt"&&Text(manifest,"target")=="win-x64"
            &&Text(manifest,"validation_scope")=="windows-ui-preview"&&Text(manifest,"commit")==Text(scope,"new_source_head")
            &&Text(manifest,"build_commit")==Text(scope,"new_source_head")&&Text(manifest,"source_head")==Text(scope,"new_source_head")
            &&Text(manifest,"source_ref")==Text(scope,"new_source_ref")&&Text(manifest,"github_run_id")==Text(scope,"new_github_run_id")
            &&Digits(Text(manifest,"github_run_attempt"))&&Label(Text(manifest,"product_version"),128)&&Label(Text(manifest,"sdk_version"),128)
            &&Utc(Text(manifest,"built_at"))&&Text(manifest,"version")==Text(manifest,"product_version")+"-ui-preview-"+Text(scope,"new_number")+"-"+Text(scope,"new_source_head")[..12]
            &&Text(manifest,"github_workflow_ref")==Text(manifest,"github_repository")+"/.github/workflows/windows-ui-preview-release.yml@refs/heads/"+Text(scope,"new_source_ref"));
        Flags(manifest,["p0_hold_aware","secure_tunnel_package","native_ci_verified","user_install_allowed"],true);Flags(manifest,["full_release"],false);
        var signature=manifest.GetProperty("signature");PreparedDirectorJson.Exact(signature,"status","note");
        Require(Text(signature,"status")=="unsigned-ci"&&Label(Text(signature,"note"),1024)); // not a signature or authority
        var files=manifest.GetProperty("files");Require(files.ValueKind==JsonValueKind.Array&&files.GetArrayLength()==15);var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var exactExe=false;var exactNative=false;
        foreach(var file in files.EnumerateArray())
        {
            PreparedDirectorJson.Exact(file,"path","sha256","size_bytes");var path=Text(file,"path");_=Relative(official,path);
            Require(names.Add(path));_=Hash(file,"sha256");_=Number(file,"size_bytes",1,512L<<20);
            if(path==Text(exe,"path")){Require(Hash(file,"sha256")==Hash(exe,"sha256")&&Number(file,"size_bytes",image.Bytes,image.Bytes)==image.Bytes);exactExe=true;}
            if(path==Text(native,"path")){Require(Hash(file,"sha256")==Hash(native,"sha256")&&Number(file,"size_bytes",1,10L<<20)==Number(native,"size_bytes",1,10L<<20));exactNative=true;}
        }
        Require(exactExe&&exactNative); // outer ZIP stream/CI independently verified by external owner adapter
    }
    private static (string Path,long Bytes,string Sha)[] RequireObservedCurrent(JsonElement current,JsonElement scope,string protectionSha,byte[] protectionRaw,string journalRoot)
    {
        PreparedDirectorJson.Exact(current,[..CurrentTrue,"runtime_readiness_verified","enrollment_allowed","render_or_post_allowed","schema","state","run_id",
            "marker_sha256","original_consumed_use_sha256","continuation_use_sha256","new_build_sha256","protected_precheck_sha256","protected_count","journal_count","current_version","rollback_version","current_root","rollback_root","protected_files"]);
        Require(Text(current,"schema")=="picotoopet.private-terminal-disposition-current-observation/1"&&Text(current,"state")=="READ_ONLY_CURRENT_OBSERVATION_NO_AUTHORITY"
            &&Text(current,"run_id")==Text(scope,"old_run_id")&&Hash(current,"protected_precheck_sha256")==protectionSha);
        Flags(current,CurrentTrue,true);Flags(current,["runtime_readiness_verified","enrollment_allowed","render_or_post_allowed"],false);
        foreach(var field in new[]{"marker_sha256","original_consumed_use_sha256","continuation_use_sha256","new_build_sha256"})Require(Hash(current,field)==Hash(scope,field));
        _=Number(current,"protected_count",40,40);_=Number(current,"journal_count",28,28);
        Require(Label(Text(current,"current_version"),128)&&Label(Text(current,"rollback_version"),128)&&Text(current,"current_version")!=Text(current,"rollback_version"));
        using var protectionDoc=PreparedDirectorJson.Parse(protectionRaw,Limit);var p=protectionDoc.RootElement;
        PreparedDirectorJson.Exact(p,"classification","source","git_cpp_blob","exe_sha","fixture_sha","exe_signature","system_modules","original_protected",
            "production_gui_worker_count","audio_track","user_install_allowed");
        var rows=p.GetProperty("original_protected");Require(rows.ValueKind==JsonValueKind.Array&&rows.GetArrayLength()==34);
        var names=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);var other=new HashSet<string>(StringComparer.Ordinal);var submissions=0;
        foreach(var item in rows.EnumerateArray())
        {
            PreparedDirectorJson.Exact(item,"path","sha");var path=ExactPath(item,"path");Require(names.TryAdd(path,Hash(item,"sha")));
            var leaf=Path.GetFileName(path);
            if(leaf.EndsWith(".submission.json",StringComparison.Ordinal))
            {Require(Path.GetDirectoryName(path)==journalRoot);submissions++;}
            else Require(other.Add(leaf));
        }
        Require(submissions==28&&other.SetEquals(["current_version.json","previous_version.json","settings.json","maintenance-exit-policy.v1",
            "three-shot-acceptance.json","three-shot-acceptance.json.armed"]));
        var active=ExactPath(current,"current_root");var rollback=ExactPath(current,"rollback_root");
        Require(Path.GetFileName(active)==Text(current,"current_version")&&Path.GetFileName(rollback)==Text(current,"rollback_version")
            &&!Inside(active,rollback)&&!Inside(rollback,active));
        var expected=names.Keys.ToHashSet(StringComparer.Ordinal);
        foreach(var root in new[]{active,rollback})foreach(var leaf in new[]{"Picotoo Pet AI.exe","tools/diagnostics/PicotooPet.Desktop.Diagnostics.exe","media-native/PicotooPet.LocalEditorialMedia.v1.dll"})
            Require(expected.Add(Relative(root,leaf)));
        var currentRows=current.GetProperty("protected_files");Require(currentRows.ValueKind==JsonValueKind.Array&&currentRows.GetArrayLength()==40&&expected.Count==40);
        var result=new List<(string Path,long Bytes,string Sha)>();
        foreach(var row in currentRows.EnumerateArray())
        {
            PreparedDirectorJson.Exact(row,"path","bytes","sha256");var path=ExactPath(row,"path");var sha=Hash(row,"sha256");
            Require(expected.Remove(path));
            if(names.TryGetValue(path,out var oldSha)&&Path.GetFileName(path) is not ("current_version.json" or "previous_version.json"))Require(sha==oldSha);
            result.Add((path,Number(row,"bytes",0,512L<<20),sha));
        }
        Require(expected.Count==0);
        // Current hashes/40 membership/HOLD same-held adapter remains mandatory;
        // these are exact immutable expected data, not a live measurement.
        return result.OrderBy(static row=>row.Path,StringComparer.Ordinal).ToArray();
    }
    private static void RequireRun(RuntimeFileScope scope,LocalEditorialDirectoryChain run,CancellationToken ct)
    {
        RequireMembership(run,["models-exact.yaml","prepared-runtime-snapshot.json"],RunDirectories);
        foreach(var leaf in RunDirectories){ct.ThrowIfCancellationRequested();var top=scope.DirectoryFor(Path.Combine(run.Last.FinalPath,leaf));Require(top.HasAncestor(run.Last));}
        foreach(var leaf in new[]{"input","output","previews"})Require(!Directory.EnumerateFileSystemEntries(Path.Combine(run.Last.FinalPath,leaf)).Any());
        var modelConfig=scope.Pin(Path.Combine(run.Last.FinalPath,"models-exact.yaml"),run,1,Limit);Require(modelConfig.Identity.FinalPath==Path.Combine(run.Last.FinalPath,"models-exact.yaml"));
        run.Recheck();
    }
    private static void RequireMembership(LocalEditorialDirectoryChain dir,string[] files,string[] dirs)
    {
        dir.Recheck();var wanted=files.Concat(dirs).ToHashSet(StringComparer.Ordinal);
        foreach(var path in Directory.EnumerateFileSystemEntries(dir.Last.FinalPath).Take(wanted.Count+1))
        {
            var leaf=Path.GetFileName(path);var attr=File.GetAttributes(path);
            Require(wanted.Remove(leaf)&&(attr&FileAttributes.ReparsePoint)==0&&((attr&FileAttributes.Directory)!=0)==dirs.Contains(leaf,StringComparer.Ordinal));
        }
        Require(wanted.Count==0);dir.Recheck();
    }
    private static async Task<byte[]> ReadFixedAsync(RuntimeFileScope scope,LocalEditorialDirectoryChain dir,string leaf,string expected,CancellationToken ct)
    {
        var path=Path.Combine(dir.Last.FinalPath,leaf);var pin=scope.Pin(path,dir,1,Limit);Require(pin.Identity.FinalPath==path);
        var raw=await pin.ReadBytesAsync(Limit,ct).ConfigureAwait(false);Require(PreparedDirectorJson.Digest(raw)==expected);return raw;
    }
    private static JsonDocument Canonical(byte[] raw)
    {
        var doc=PreparedDirectorJson.Parse(raw,Limit);
        try{FinalVideoQaMediaProbe.RejectDuplicates(doc.RootElement);Require(raw.AsSpan().SequenceEqual(CanonicalJson.Serialize(System.Text.Json.Nodes.JsonNode.Parse(raw)!)));return doc;}
        catch{doc.Dispose();throw;}
    }
    private static void RequireNoAuthority(JsonElement row,string schema)
    {Require(Text(row,"schema")==schema&&Text(row,"action")==ActionName);Flags(row,["candidate_only","no_post"],true);Flags(row,Authority,false);}
    private static string Text(JsonElement row,string name)=>PreparedDirectorJson.Text(row,name);
    private static string Hash(JsonElement row,string name){var result=PreparedDirectorJson.Hash(row,name);Require(PreparedDirectorRuntimeCandidatePins.IsHash(result));return result;}
    private static long Number(JsonElement row,string field,long min,long max)
    {var v=row.GetProperty(field);var result=0L;Require(v.ValueKind==JsonValueKind.Number&&v.TryGetInt64(out result)&&result>=min&&result<=max);return result;}
    private static string ExactPath(JsonElement row,string field){var text=Text(row,field);var path=Local(text);Require(text==path);return path;}
    private static bool Inside(string path,string root)=>path.Equals(root,StringComparison.OrdinalIgnoreCase)||path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    private static void Flags(JsonElement row,string[] fields,bool expected){foreach(var field in fields)Require(row.GetProperty(field).ValueKind==(expected?JsonValueKind.True:JsonValueKind.False));}
    private static bool IsCommit(string value)=>value.Length==40&&value.Any(static c=>c!='0')&&value.All(static c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool Digits(string value)=>value.Length is >=1 and <=20&&value[0]!='0'&&value.All(char.IsAsciiDigit);
    private static bool Label(string value,int max)=>value.Length>0&&value.Length<=max&&!value.Any(char.IsControl);
    private static bool Utc(string value)=>value.Length is >=20 and <=40&&value.EndsWith('Z')&&DateTimeOffset.TryParse(value,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var parsed)&&parsed.Offset==TimeSpan.Zero;
}
