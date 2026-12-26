using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using PicotooPet.Desktop.Core.Contracts;
using static PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeCandidatePaths;

namespace PicotooPet.Desktop.Services.ProductionReference;

// Scoped to the explicitly reviewed abort continuation. The older recovery
// and strict owned Job checks retain their original conservative PID rules.
internal static class PreparedDirectorHistoricalProcessCensus
{
    private const int MaximumRows=100000,MaximumHistorical=32;
    private static readonly string[] RendererNames=["python.exe","pythonw.exe","comfy.exe","comfyui.exe","picotoopet.exe","picotoopet.desktop.exe","Picotoo Pet AI.exe"];
    internal sealed class HeldException(JsonObject facts):IOException("PREPARED_DIRECTOR_HISTORICAL_PROCESS_HELD")
    {
        internal JsonObject Facts{get;}=facts;
    }
    private static bool SafeImage(string path)=>IsSafeSyntax(path)&&!path.Contains('~')&&path==Path.GetFullPath(path);
    private static bool RendererImageName(string leaf)=>RendererNames.Contains(leaf,StringComparer.OrdinalIgnoreCase)
        ||leaf.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)&&(leaf.StartsWith("ComfyUI",StringComparison.OrdinalIgnoreCase)
            ||leaf.StartsWith("Picotoo",StringComparison.OrdinalIgnoreCase)&&leaf.Contains("Pet",StringComparison.OrdinalIgnoreCase));
    private static bool Inside(string path,string root)=>path.Equals(root,StringComparison.OrdinalIgnoreCase)
        ||path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    private static bool Bool(JsonObject row,string key)=>row[key] is JsonValue v&&v.TryGetValue<bool>(out var value)&&value;
    private static long? Number(JsonObject? row,string key)=>row?[key] is JsonValue v&&v.TryGetValue<long>(out var n)?n:
        row?[key] is JsonValue i&&i.TryGetValue<int>(out var k)?k:null;
    private static string? Text(JsonObject? row,string key)=>row?[key] is JsonValue v&&v.TryGetValue<string>(out var text)?text:null;
    internal static JsonObject ClassifyHistoricalRow(int expectedPid,long expectedCreation,int observedPid,int observedParentPid,
        JsonObject? current,string[] protectedRoots,bool historicalEndpoint)
    {
        Require(expectedPid>0&&expectedCreation>0&&observedPid>0&&observedParentPid>=0&&protectedRoots.Length<=128);
        var creation=Number(current,"creation_filetime");var path=Text(current,"canonical_image_path");
        var imageSafe=path is {Length:>0 and <=4096}&&SafeImage(path);
        var leaf=imageSafe?Path.GetFileName(path!):null;
        var classification=historicalEndpoint?"HISTORICAL_ENDPOINT_OWNER":
            observedParentPid==expectedPid?"HISTORICAL_PARENT_ROW":
            observedPid!=expectedPid?"HISTORICAL_IDENTITY_AMBIGUOUS":
            current is null||Number(current,"pid")!=observedPid||creation is null||creation<=0?"HISTORICAL_IDENTITY_UNVERIFIED":
            creation<=expectedCreation?"HISTORICAL_IDENTITY_NOT_NEWER":
            !Bool(current,"ordinary")||!Bool(current,"single_link")||!Bool(current,"no_reparse")||!Bool(current,"stable")||!imageSafe
                ?"HISTORICAL_IMAGE_UNVERIFIED":
            (leaf is not null&&RendererImageName(leaf))||protectedRoots.Any(root=>Inside(path!,root))
                ?"HISTORICAL_IMAGE_IN_PROTECTED_SCOPE":"LATER_UNRELATED_INCARNATION";
        if(leaf is {Length:>255} || leaf?.Any(char.IsControl)==true)leaf=null;
        return new JsonObject{["allowed"]=classification=="LATER_UNRELATED_INCARNATION",["classification"]=classification,
            ["expected_pid"]=expectedPid,["expected_creation_filetime"]=expectedCreation,["observed_pid"]=observedPid,
            ["observed_parent_pid"]=observedParentPid,["observed_creation_filetime"]=creation,["image_basename"]=leaf,
            ["image_path_sha256"]=imageSafe?Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path!))):null,
            ["hresult"]=classification=="LATER_UNRELATED_INCARNATION"?0:unchecked((int)0x80131501)};
    }
    // The process and ordinary image handles remain held across both full
    // census samples. A signaled process, unknown query or changed row is HOLD.
    private sealed class Observation:IDisposable
    {
        private readonly SafeProcessHandle _process;
        private readonly RuntimeFileScope _scope=new();
        private readonly RuntimeFilePin _image;
        private readonly int _pid;private readonly long _creation;private readonly string _reportedPath;
        internal Observation(int pid)
        {
            _pid=pid;_process=OpenProcess(0x00100000u|0x1000u,false,(uint)pid);
            try
            {
                Require(!_process.IsInvalid);_creation=Creation();_reportedPath=Image();Require(SafeImage(_reportedPath));
                _image=_scope.Pin(_reportedPath,null,1,long.MaxValue);
                Require(string.Equals(_image.Identity.FinalPath,_reportedPath,StringComparison.OrdinalIgnoreCase));
                Recheck();
            }
            catch{_scope.Dispose();_process.Dispose();throw;}
        }
        private long Creation()
        {
            Require(WaitForSingleObject(_process,0)==258&&GetProcessId(_process)==(uint)_pid);
            Require(GetProcessTimes(_process,out var creation,out _,out _,out _)&&creation>0);
            return creation;
        }
        private string Image()
        {
            var value=new char[32768];var length=(uint)value.Length;
            Require(QueryFullProcessImageNameW(_process,0,value,ref length)&&length is >0 and <4096);
            return new string(value,0,(int)length);
        }
        internal void Recheck()
        {
            _scope.Recheck(CancellationToken.None);
            Require(Creation()==_creation&&Image()==_reportedPath&&WaitForSingleObject(_process,0)==258);
        }
        internal JsonObject Facts()
        {
            Recheck();return new JsonObject{["pid"]=_pid,["creation_filetime"]=_creation,["canonical_image_path"]=_image.Identity.FinalPath,
                ["ordinary"]=true,["single_link"]=true,["no_reparse"]=true,["stable"]=true};
        }
        public void Dispose(){_scope.Dispose();_process.Dispose();}
    }
    internal static JsonObject MeasureStableIdentity(int pid)
    {using var observed=new Observation(pid);return observed.Facts();}
    private sealed record Row(int Pid,int Parent,string Name);
    private static Row[] Snapshot()
    {
        using var table=CreateToolhelp32Snapshot(2,0);
        Require(!table.IsInvalid);var row=new ProcessEntry{Size=(uint)Marshal.SizeOf<ProcessEntry>(),Name=""};
        Require(Process32FirstW(table,ref row));var rows=new List<Row>();var ids=new HashSet<int>();
        do
        {
            Require(rows.Count<MaximumRows&&row.Pid<=int.MaxValue&&row.Parent<=int.MaxValue);
            if(row.Pid==0)continue;
            Require(ids.Add((int)row.Pid));rows.Add(new((int)row.Pid,(int)row.Parent,row.Name));
        }while(Process32NextW(table,ref row));
        Require(Marshal.GetLastWin32Error()==18);return rows.ToArray();
    }
    // Disposition only. Strict numeric historical PID/PPID, no reuse
    // exception; no child of the terminal disposer is legitimate. Unknown
    // relevant image/name is HOLD, not a global claim about unrelated OS rows.
    internal static bool IsTerminalProcessRowClear(int[] historical,string[] roots,int ownPid,long ownCreation,string ownPath,
        int pid,int parent,string name,string? reportedPath,long? creation,bool ownVerified)
    {
        if(pid<=0||parent<0||string.IsNullOrEmpty(name)||name.Length>255||name.Any(char.IsControl)||name.Contains('\\')||name.Contains('/'))return false;
        if(historical.Contains(pid)||historical.Contains(parent)||parent==ownPid)return false;
        if(pid==ownPid)return ownVerified&&creation==ownCreation&&reportedPath==ownPath&&SafeImage(ownPath)
            &&Path.GetFileName(ownPath).Equals(name,StringComparison.OrdinalIgnoreCase);
        if(RendererImageName(name))return false;
        return reportedPath is null||SafeImage(reportedPath)&&!RendererImageName(Path.GetFileName(reportedPath))
            &&!roots.Any(root=>Inside(reportedPath,root));
    }
    // Only the current process gets a retained exact identity; the ordinary
    // reported paths of other rows are observations used exclusively to deny
    // a relevant path. Unrelated inaccessible OS processes are not attested.
    internal sealed class TerminalOwnProcess:IDisposable
    {
        private readonly Observation _own;
        internal int Pid{get;}
        internal long Creation{get;}
        internal string Path{get;}
        internal TerminalOwnProcess(string expectedImage)
        {
            Pid=Environment.ProcessId;_own=new Observation(Pid);
            try
            {
                var facts=_own.Facts();Path=Text(facts,"canonical_image_path")!;Creation=Number(facts,"creation_filetime")??0;
                Require(Path==expectedImage&&Creation>0);
            }
            catch{_own.Dispose();throw;}
        }
        internal void RequireAbsent(int[] historical,string[] roots)
        {
            Require(historical.Length is >0 and <=MaximumHistorical&&historical.All(static id=>id>0)
                &&historical.Distinct().Count()==historical.Length&&!historical.Contains(Pid)&&roots.Length is >0 and <=128);
            _own.Recheck();var seen=false;
            foreach(var row in Snapshot())
            {
                if(row.Pid==Pid)
                {
                    var facts=_own.Facts();Require(!seen&&IsTerminalProcessRowClear(historical,roots,Pid,Creation,Path,row.Pid,row.Parent,row.Name,
                        Text(facts,"canonical_image_path"),Number(facts,"creation_filetime"),true));seen=true;continue;
                }
                // Reject known related/renderer names before trying any query.
                Require(IsTerminalProcessRowClear(historical,roots,Pid,Creation,Path,row.Pid,row.Parent,row.Name,null,null,false));
                var image=ReportedImage(row.Pid);
                Require(IsTerminalProcessRowClear(historical,roots,Pid,Creation,Path,row.Pid,row.Parent,row.Name,image,null,false));
            }
            Require(seen);_own.Recheck();
        }
        internal void RequireCurrent()=>_own.Recheck();
        public void Dispose()=>_own.Dispose();
    }
    private static string? ReportedImage(int pid)
    {
        using var handle=OpenProcess(0x00100000u|0x1000u,false,(uint)pid);
        if(handle.IsInvalid||WaitForSingleObject(handle,0)!=258||GetProcessId(handle)!=(uint)pid)return null;
        var path=new char[32768];var length=(uint)path.Length;
        if(!QueryFullProcessImageNameW(handle,0,path,ref length)||length is 0 or >=4096)return null;
        // Even if the unrelated process later exits, a reported relevant path
        // in this sample remains a denial. Never log unrelated image paths.
        return new string(path,0,(int)length);
    }
    private static HeldException Hold(Row row,int expectedPid,long creation,string[] roots,JsonObject? identity=null,int? queryHResult=null)
    {
        var facts=ClassifyHistoricalRow(expectedPid,creation,row.Pid,row.Parent,identity,roots,false);
        facts["observed_toolhelp_basename"]=row.Name is {Length:>0 and <=255} name&&!name.Any(char.IsControl)&&!name.Contains('\\')&&!name.Contains('/')?name:null;
        facts["query_hresult"]=queryHResult;
        return new HeldException(facts);
    }
    internal static void RequireAbsent((int Pid,long Creation)[] identities,string[] protectedRoots)
    {
        Require(identities.Length is >0 and <=MaximumHistorical&&identities.All(static x=>x.Pid>0&&x.Creation>0)
            &&identities.Select(static x=>x.Pid).Distinct().Count()==identities.Length&&protectedRoots.Length is >0 and <=128);
        var expected=identities.ToDictionary(static x=>x.Pid,static x=>x.Creation);
        var held=new Dictionary<int,Observation>();var initial=new Dictionary<int,Row>();
        try
        {
            foreach(var row in Snapshot())
            {
                if(expected.TryGetValue(row.Parent,out var parentCreation))
                    throw Hold(row,row.Parent,parentCreation,protectedRoots);
                if(!expected.TryGetValue(row.Pid,out var creation))continue;
                Observation observed;
                try{observed=new Observation(row.Pid);}
                catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException)
                {throw Hold(row,row.Pid,creation,protectedRoots,queryHResult:error.HResult);}
                held.Add(row.Pid,observed);initial.Add(row.Pid,row);
                try
                {
                    var identity=observed.Facts();var facts=ClassifyHistoricalRow(row.Pid,creation,row.Pid,row.Parent,identity,protectedRoots,false);
                    if(!Bool(facts,"allowed"))throw Hold(row,row.Pid,creation,protectedRoots,identity);
                }
                catch(HeldException){throw;}
                catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException)
                {throw Hold(row,row.Pid,creation,protectedRoots,queryHResult:error.HResult);}
            }
            var seen=new HashSet<int>();
            foreach(var row in Snapshot())
            {
                if(expected.TryGetValue(row.Parent,out var parentCreation))
                    throw Hold(row,row.Parent,parentCreation,protectedRoots);
                if(!expected.TryGetValue(row.Pid,out var creation))continue;
                if(!initial.TryGetValue(row.Pid,out var prior)||prior!=row||!held.TryGetValue(row.Pid,out var observed))
                    throw Hold(row,row.Pid,creation,protectedRoots);
                try
                {
                    var identity=observed.Facts();var facts=ClassifyHistoricalRow(row.Pid,creation,row.Pid,row.Parent,identity,protectedRoots,false);
                    if(!Bool(facts,"allowed"))throw Hold(row,row.Pid,creation,protectedRoots,identity);
                    seen.Add(row.Pid);
                }
                catch(HeldException){throw;}
                catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException)
                {throw Hold(row,row.Pid,creation,protectedRoots,queryHResult:error.HResult);}
            }
            foreach(var prior in initial.Values)
            {
                try{Require(seen.Contains(prior.Pid));held[prior.Pid].Recheck();}
                catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException)
                {throw Hold(prior,prior.Pid,expected[prior.Pid],protectedRoots,queryHResult:error.HResult);}
            }
        }
        catch(HeldException error)
        {
            // Closed diagnostic facts only; never log the unrelated raw image path or argv.
            var raw=CanonicalJson.Serialize(error.Facts);
            if(raw.Length<=4096)Console.Error.WriteLine("PREPARED_DIRECTOR_HISTORICAL_PROCESS_HELD="+Encoding.UTF8.GetString(raw));
            throw;
        }
        finally{foreach(var item in held.Values)item.Dispose();}
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size,Usage,Pid;public UIntPtr Heap;public uint Module,Threads,Parent;public int Priority;public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)]public string Name;
    }
#pragma warning disable SYSLIB1054
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    private static extern SafeProcessHandle OpenProcess(uint access,[MarshalAs(UnmanagedType.Bool)]bool inherit,uint pid);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    private static extern uint GetProcessId(SafeProcessHandle process);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle,uint timeout);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process,out long created,out long exited,out long kernel,out long user);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process,uint flags,[Out]char[] value,ref uint length);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags,uint pid);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot,ref ProcessEntry entry);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(SafeFileHandle snapshot,ref ProcessEntry entry);
#pragma warning restore SYSLIB1054
}
