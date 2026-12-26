using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using PicotooPet.Desktop.Core.Contracts;
using static PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths;

namespace PicotooPet.Desktop.Services.ProductionReference;

// A measured interrupted installed mirror is retained evidence only. Every
// selected prefix leaf is complete; nothing from this tree is reused to run.
internal sealed class PreparedDirectorInstalledPartialPrefix
{
    private readonly RuntimeFileScope _scope;
    private readonly LocalEditorialDirectoryChain _root;
    private readonly HashSet<string> _directories,_leaves;
    private PreparedDirectorInstalledPartialPrefix(RuntimeFileScope scope,LocalEditorialDirectoryChain root,HashSet<string> directories,HashSet<string> leaves)
    {_scope=scope;_root=root;_directories=directories;_leaves=leaves;}
    // Terminal only: validate the recorded prefix facts against the held
    // historical manifest document and retained root identity. No historical
    // code leaf is read, no current prefix byte/membership claim is made.
    internal static void RequireRecordedEvidence(RuntimeFileScope scope,string path,
        PreparedDirectorRuntimeCandidatePins.RuntimeEntry[] entries,JsonElement receipt,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();path=Local(path);var root=scope.DirectoryFor(path);Require(root.Last.FinalPath==path);
        PreparedDirectorJson.Exact(receipt,"root_final_path","root_file_id","files_count","dirs_count","bytes","expected_prefix_bytes","full_leaves",
            "last_leaf_index","last_leaf","last_leaf_actual_bytes","last_leaf_expected_bytes","last_leaf_sha256","next_selected_leaf",
            "ordered_file_facts_sha256","held_dir_facts_sha256","held_ancestor_count","complete_marker_absent","unexpected_paths_absent","all_no_reparse_ordinary","all_membership_rechecked");
        Require(Text(receipt,"root_final_path")==path&&Text(receipt,"root_file_id")==Identity(root.Last));
        var count=(int)Number(receipt,"files_count",1,entries.Length-1);
        _=Number(receipt,"full_leaves",count,count);_=Number(receipt,"last_leaf_index",count-1,count-1);
        var relatives=entries.Select(static entry=>(entry.Root switch{"comfy"=>"ComfyUI","python"=>"standalone-env",
            "site_packages"=>"ComfyUI/.venv/Lib/site-packages",_=>throw new InvalidDataException()})+"/"+entry.RelativePath).ToArray();
        var dirs=new HashSet<string>(StringComparer.Ordinal){Relative(path,"standalone-env"),Relative(path,"standalone-env/Lib"),
            Relative(path,"standalone-env/Lib/site-packages"),Relative(path,"ComfyUI")};
        foreach(var relative in relatives)for(var parent=Path.GetDirectoryName(Relative(path,relative))!;parent!=path;parent=Path.GetDirectoryName(parent)!)dirs.Add(parent);
        _=Number(receipt,"dirs_count",dirs.Count,dirs.Count);var last=entries[count-1];var bytes=entries.Take(count).Sum(static entry=>entry.Bytes);
        Require(Text(receipt,"last_leaf")==relatives[count-1]&&Text(receipt,"next_selected_leaf")==relatives[count]&&Text(receipt,"last_leaf_sha256")==last.Sha256);
        _=Number(receipt,"last_leaf_actual_bytes",last.Bytes,last.Bytes);_=Number(receipt,"last_leaf_expected_bytes",last.Bytes,last.Bytes);
        _=Number(receipt,"bytes",bytes,bytes);_=Number(receipt,"expected_prefix_bytes",bytes,bytes);_=Number(receipt,"held_ancestor_count",1,128);
        foreach(var field in new[]{"ordered_file_facts_sha256","held_dir_facts_sha256"})Require(PreparedDirectorRuntimeCandidatePins.IsHash(PreparedDirectorJson.Hash(receipt,field)));
        foreach(var flag in new[]{"complete_marker_absent","unexpected_paths_absent","all_no_reparse_ordinary","all_membership_rechecked"})Require(receipt.GetProperty(flag).ValueKind==JsonValueKind.True);
        root.Recheck();
    }

    internal static async Task<PreparedDirectorInstalledPartialPrefix> OpenAsync(RuntimeFileScope scope,string path,
        PreparedDirectorRuntimeCandidatePins.RuntimeEntry[] entries,LocalEditorialIdentity[] originalRoots,JsonElement receipt,CancellationToken ct)
    {
        path=Local(path);var root=scope.DirectoryFor(path);Require(root.Last.FinalPath==path);
        foreach(var original in originalRoots)Require(!root.HasAncestor(original)&&!original.FinalPath.StartsWith(path+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase));
        PreparedDirectorJson.Exact(receipt,"root_final_path","root_file_id","files_count","dirs_count","bytes","expected_prefix_bytes","full_leaves",
            "last_leaf_index","last_leaf","last_leaf_actual_bytes","last_leaf_expected_bytes","last_leaf_sha256","next_selected_leaf",
            "ordered_file_facts_sha256","held_dir_facts_sha256","held_ancestor_count","complete_marker_absent","unexpected_paths_absent","all_no_reparse_ordinary","all_membership_rechecked");
        Require(Text(receipt,"root_final_path")==path&&Text(receipt,"root_file_id")==Identity(root.Last));
        var count=(int)Number(receipt,"files_count",1,entries.Length-1);
        Require(Number(receipt,"full_leaves",count,count)==count&&Number(receipt,"last_leaf_index",count-1,count-1)==count-1);
        var relatives=entries.Select(static entry=>(entry.Root switch{"comfy"=>"ComfyUI","python"=>"standalone-env",
            "site_packages"=>"ComfyUI/.venv/Lib/site-packages",_=>throw new InvalidDataException()})+"/"+entry.RelativePath).ToArray();
        var destinations=relatives.Select(value=>Relative(path,value)).ToArray();
        var directories=new HashSet<string>(StringComparer.Ordinal){Relative(path,"standalone-env"),Relative(path,"standalone-env/Lib"),
            Relative(path,"standalone-env/Lib/site-packages"),Relative(path,"ComfyUI")};
        foreach(var destination in destinations)
            for(var parent=Path.GetDirectoryName(destination)!;parent!=path;parent=Path.GetDirectoryName(parent)!)directories.Add(parent);
        var leaves=destinations.Take(count).ToHashSet(StringComparer.Ordinal);
        Require(leaves.Count==count&&directories.Count==Number(receipt,"dirs_count",1,30000));
        var last=entries[count-1];
        Require(Text(receipt,"last_leaf")==relatives[count-1]&&Text(receipt,"next_selected_leaf")==relatives[count]
            &&Text(receipt,"last_leaf_sha256")==last.Sha256&&Number(receipt,"last_leaf_actual_bytes",last.Bytes,last.Bytes)==last.Bytes
            &&Number(receipt,"last_leaf_expected_bytes",last.Bytes,last.Bytes)==last.Bytes);
        // Measurement count also included evidence ancestor chains. It is
        // a bounded recorded diagnostic, not a root-depth security assertion.
        _=Number(receipt,"held_ancestor_count",1,128);
        foreach(var field in new[]{"complete_marker_absent","unexpected_paths_absent","all_no_reparse_ordinary","all_membership_rechecked"})
            Require(receipt.GetProperty(field).ValueKind==JsonValueKind.True);
        var context=new PreparedDirectorInstalledPartialPrefix(scope,root,directories,leaves);
        context.RequireMembership(ct);
        var dirFacts=new StringBuilder();foreach(var directory in directories.OrderBy(static value=>value,StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();var dir=scope.DirectoryFor(directory);
            Require(dir.Last.FinalPath==directory&&dir.HasAncestor(root.Last));
            dirFacts.Append(directory[(path.Length+1)..].Replace('\\','/')).Append('|').Append(Identity(dir.Last)).Append('\n');
        }
        var fileFacts=new StringBuilder();var total=0L;
        for(var i=0;i<count;i++)
        {
            ct.ThrowIfCancellationRequested();var entry=entries[i];var file=scope.Pin(destinations[i],root,entry.Bytes,entry.Bytes);
            Require(file.Identity.FinalPath==destinations[i]);
            await file.RequireHashAsync(entry.Sha256,ct).ConfigureAwait(false);
            total=checked(total+entry.Bytes);
            fileFacts.Append(FormattableString.Invariant($"{i}|{relatives[i]}|{entry.Bytes}|{entry.Sha256}|{Identity(file.Identity)}|{file.Identity.Created}|{file.Identity.Written}")).Append('\n');
        }
        Require(Number(receipt,"bytes",total,total)==total&&Number(receipt,"expected_prefix_bytes",total,total)==total
            &&Text(receipt,"ordered_file_facts_sha256")==PreparedDirectorJson.Digest(Encoding.UTF8.GetBytes(fileFacts.ToString()))
            &&Text(receipt,"held_dir_facts_sha256")==PreparedDirectorJson.Digest(Encoding.UTF8.GetBytes(dirFacts.ToString())));
        scope.Recheck(ct);context.RequireMembership(ct);return context;
    }
    internal void RequireCurrent(CancellationToken ct){_scope.Recheck(ct);RequireMembership(ct);}
    internal void RequireMembership(CancellationToken ct)
    {
        _root.Recheck();var directories=new HashSet<string>(StringComparer.Ordinal);var files=new HashSet<string>(StringComparer.Ordinal);
        var pending=new Stack<string>();pending.Push(_root.Last.FinalPath);
        while(pending.Count>0)
        {
            ct.ThrowIfCancellationRequested();var directory=pending.Pop();
            var held=_scope.DirectoryFor(directory);Require(held.Last.FinalPath==directory&&held.HasAncestor(_root.Last));
            foreach(var path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();var attr=File.GetAttributes(path);Require((attr&FileAttributes.ReparsePoint)==0);
                if((attr&FileAttributes.Directory)!=0){Require(_directories.Contains(path)&&directories.Add(path));pending.Push(path);}
                else Require(_leaves.Contains(path)&&files.Add(path));
            }
        }
        Require(directories.SetEquals(_directories)&&files.SetEquals(_leaves));_root.Recheck();
    }
    private static string Identity(LocalEditorialIdentity value)=>string.Create(CultureInfo.InvariantCulture,$"{value.Volume}:{value.High}:{value.Low}");
    private static string Text(JsonElement value,string key)=>PreparedDirectorJson.Text(value,key);
    private static long Number(JsonElement value,string key,long min,long max)
    {var v=value.GetProperty(key);var n=0L;Require(v.ValueKind==JsonValueKind.Number&&v.TryGetInt64(out n)&&n>=min&&n<=max);return n;}
}
