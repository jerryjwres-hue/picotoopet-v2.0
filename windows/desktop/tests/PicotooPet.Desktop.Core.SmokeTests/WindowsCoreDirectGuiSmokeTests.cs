using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using PicotooPet.Desktop.Core.OwnerReview;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Hosted CPU acceptance only. No shipping supervisor, credential reader,
// renderer permit, owner grant, startup registration, or deployment.
internal static partial class WindowsCoreDirectGuiSmokeTests
{
    private const int Port=8765;
    private const string Ref="refs/heads/validation/windows-core-direct-gui-eval-20261226";
    private const string ArtifactSha="84c88bd61d521f999baf45a1f651a25d9b95ed7a054abbd131103baacd3e5766";
    private const string CoreSha="7bb913d836fec0e244dbbcb7a7930917b6499641a4d87a3bf86887018478e4b2";
    private const int Cap=65536;
    private const BindingFlags Hidden=BindingFlags.NonPublic|BindingFlags.Static;
    private static void Require(bool value,string code){if(!value)throw new InvalidDataException(code);}
    private static string Text(JsonElement value,string name)=>value.GetProperty(name).GetString()
        ??throw new InvalidDataException("DIRECT_GUI_PROFILE_FIELD");
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool Under(string path,string root)=>Path.IsPathFullyQualified(path)
        &&Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(root)+Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    // The entire reviewed standalone+target tree is held for this one hosted
    // child, not just hash-sampled at launch. No writes/deletes to held files;
    // exact ordinary directory membership checked before G and after stop.
    // Directory handles are custody, not an OS namespace sandbox.
    private sealed class HeldSlot : IDisposable
    {
        private readonly string _slot;
        private readonly Dictionary<string,JsonElement> _rows=new(StringComparer.Ordinal);
        private readonly Dictionary<string,RuntimeFilePin> _files=new(StringComparer.Ordinal);
        private readonly RuntimeFileScope _scope=new();

        private HeldSlot(JsonElement profile,string slot)
        {
            _slot=slot;
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var row in profile.GetProperty("files").EnumerateArray())
            {
                var relative=Text(row,"path");
                Require(_rows.Count<50000&&names.Add(relative)&&_rows.TryAdd(relative,row)
                    &&relative.Split('/').All(p=>p.Length>0&&p is not "." and not ".."&&p.IndexOfAny([':',(char)92])<0),
                    "DIRECT_GUI_SLOT_PROFILE_MEMBERSHIP");
            }
            Require(_rows.Count>0,"DIRECT_GUI_SLOT_PROFILE_EMPTY");
        }

        internal static async Task<HeldSlot> OpenAsync(JsonElement profile,string slot,CancellationToken ct)
        {
            var held=new HeldSlot(profile,slot);
            try
            {
                held.VerifyMembership(ct);
                var root=held._scope.DirectoryFor(slot);
                Require(root.Last.FinalPath==slot,"DIRECT_GUI_SLOT_CANONICAL_ROOT");
                foreach(var pair in held._rows)
                {
                    ct.ThrowIfCancellationRequested();
                    var path=Path.Combine(slot,pair.Key.Replace('/',Path.DirectorySeparatorChar));
                    Require(Under(path,slot),"DIRECT_GUI_SLOT_MEMBER_ESCAPE");
                    if(Text(pair.Value,"kind")=="directory")
                    {
                        var chain=held._scope.DirectoryFor(path);
                        Require(chain.Last.FinalPath==path&&chain.HasAncestor(root.Last),
                            "DIRECT_GUI_SLOT_CANONICAL_DIRECTORY");
                    }
                    else
                    {
                        var size=pair.Value.GetProperty("bytes").GetInt64();
                        var pin=held._scope.Pin(path,root,size,size);
                        Require(pin.Identity.FinalPath==path,"DIRECT_GUI_SLOT_CANONICAL_FILE");
                        await pin.RequireHashAsync(Text(pair.Value,"sha256"),ct).ConfigureAwait(false);
                        held._files.Add(pair.Key,pin);
                    }
                }
                held._scope.Recheck(ct);
                held.VerifyMembership(ct);
                return held;
            }
            catch{held.Dispose();throw;}
        }

        internal RuntimeFilePin File(string relative)
            =>_files.TryGetValue(relative,out var pin)?pin:throw new InvalidDataException("DIRECT_GUI_SLOT_PIN_MISSING");

        internal async Task RequireCurrentAsync(CancellationToken ct)
        {
            _scope.Recheck(ct);VerifyMembership(ct);
            foreach(var (relative,pin) in _files)
            {
                ct.ThrowIfCancellationRequested();
                await pin.RequireHashAsync(Text(_rows[relative],"sha256"),ct).ConfigureAwait(false);
            }
            _scope.Recheck(ct);VerifyMembership(ct);
        }

        private void VerifyMembership(CancellationToken ct)
        {
            Require((System.IO.File.GetAttributes(_slot)&(FileAttributes.Directory|FileAttributes.ReparsePoint))==FileAttributes.Directory,
                "DIRECT_GUI_SLOT_ROOT");
            var remaining=new HashSet<string>(_rows.Keys,StringComparer.Ordinal);
            var stack=new Stack<string>();stack.Push(_slot);long total=0;var count=0;
            while(stack.TryPop(out var directory))
            {
                ct.ThrowIfCancellationRequested();
                foreach(var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    ct.ThrowIfCancellationRequested();
                    Require(++count<=50000&&Under(path,_slot),"DIRECT_GUI_SLOT_LIMIT");
                    var relative=Path.GetRelativePath(_slot,path).Replace((char)92,'/');
                    Require(remaining.Remove(relative),"DIRECT_GUI_SLOT_UNKNOWN_MEMBER");
                    var row=_rows[relative];
                    var attributes=System.IO.File.GetAttributes(path);
                    Require((attributes&FileAttributes.ReparsePoint)==0,"DIRECT_GUI_SLOT_REPARSE");
                    if((attributes&FileAttributes.Directory)!=0)
                    {
                        Require(Text(row,"kind")=="directory","DIRECT_GUI_SLOT_MEMBER_KIND");
                        stack.Push(path);
                    }
                    else
                    {
                        Require(Text(row,"kind")=="file","DIRECT_GUI_SLOT_MEMBER_KIND");
                        var size=new FileInfo(path).Length;
                        total=checked(total+size);
                        Require(size==row.GetProperty("bytes").GetInt64()&&size<=268435456
                            &&total<=1073741824,"DIRECT_GUI_SLOT_MEMBER_SIZE");
                    }
                }
            }
            Require(remaining.Count==0&&count>0,"DIRECT_GUI_SLOT_MEMBER_MISSING");
        }

        public void Dispose()=>_scope.Dispose();
    }
    // Reuse the incumbent complete Windows v4/v6 table reader; do not broaden
    // the renderer's different fixed-port guards or admit a partial table.
    private static IEnumerable<object> RawRows(string name)
    {
        var method=typeof(PreparedDirectorRuntimeNetworkOwnership).GetMethod(name,Hidden)
            ??throw new InvalidDataException("DIRECT_GUI_TABLE_READER_ABSENT");
        if(method.Invoke(null,null) is not IEnumerable rows)
            throw new InvalidDataException("DIRECT_GUI_TABLE_READER_INVALID");
        foreach(var row in rows)yield return row??throw new InvalidDataException("DIRECT_GUI_TABLE_ROW_INVALID");
    }
    private static T Field<T>(object row,string name)=>row.GetType().GetProperty(name)?.GetValue(row) is T value
        ?value:throw new InvalidDataException("DIRECT_GUI_TABLE_ROW_FIELD");
    private static LocalCoreTcpRow[] TcpRows()=>RawRows("TcpRows").Select(row=>new LocalCoreTcpRow(
        Field<IPAddress>(row,"Local"),Field<int>(row,"Port"),Field<IPAddress>(row,"Remote"),
        Field<int>(row,"RemotePort"),Field<uint>(row,"State"),checked((int)Field<uint>(row,"Owner")))).ToArray();
    private static void RequireIdle(int? child=null,TerminalLoopPairPin? loopPair=null)
    {
        var rows=TcpRows();
        if(loopPair is not null)TerminalLoopPairPin.RequireClosed(rows,loopPair);
        foreach(var row in rows)
        {
            if(row.LocalPort==Port||row.RemotePort==Port||row.OwnerPid==child)
                Require(row.State is 1 or 11 or 12,"DIRECT_GUI_PREPERMIT_OR_STOP_TCP");
        }
        foreach(var row in RawRows("UdpRows"))
            Require(Field<int>(row,"Port")!=Port && checked((int)Field<uint>(row,"Owner"))!=child,
                "DIRECT_GUI_PREPERMIT_OR_STOP_UDP");
    }
    private static string Sid(Process process)
    {
        if(!OpenProcessToken(process.SafeHandle,8,out var token))
        {
            token?.Dispose();throw new InvalidDataException("DIRECT_GUI_PROCESS_TOKEN_UNVERIFIED");
        }
        using(token)
        using(var identity=new WindowsIdentity(token.DangerousGetHandle()))
            return identity.User?.Value??throw new InvalidDataException("DIRECT_GUI_PROCESS_SID_UNVERIFIED");
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);

    private sealed record StderrResult(byte[] Bytes,bool Truncated,bool Completed,bool Faulted);
    private sealed class StderrCapture
    {
        private readonly object _gate=new();
        private readonly byte[] _bytes=new byte[Cap];
        private int _length;
        private bool _truncated,_completed,_faulted;

        internal async Task DrainAsync(Stream stream)
        {
            var data=new byte[4096];
            try
            {
                for(int read;(read=await stream.ReadAsync(data).ConfigureAwait(false))>0;)
                {
                    lock(_gate)
                    {
                        var count=Math.Min(read,Cap-_length);
                        data.AsSpan(0,count).CopyTo(_bytes.AsSpan(_length));
                        _length+=count;_truncated|=count!=read;
                    }
                }
                lock(_gate)_completed=true;
            }
            catch(Exception error) when(error is IOException or InvalidOperationException)
            {lock(_gate)_faulted=true;}
            finally{CryptographicOperations.ZeroMemory(data);}
        }

        internal StderrResult Snapshot()
        {
            lock(_gate)return new(_bytes.AsSpan(0,_length).ToArray(),_truncated,_completed,_faulted);
        }
    }
    private static string ChildErrorStage(byte[] bytes)
    {
        const string prefix="WINDOWS_CORE_DIRECT_GUI_CHILD_ERROR=";
        var lines=Encoding.ASCII.GetString(bytes).Split('\n');
        var matches=new List<string>();
        // A truncated final line is not a stage marker, but one earlier
        // complete line may still be useful even before stderr EOF.
        for(var i=0;i<lines.Length-1;i++)
        {
            var line=lines[i];
            if(line.EndsWith((char)13))line=line[..^1];
            if(line.StartsWith(prefix,StringComparison.Ordinal))matches.Add(line[prefix.Length..]);
        }
        if(matches.Count==0)return "UNOBSERVED";
        if(lines[^1].StartsWith(prefix,StringComparison.Ordinal))return "UNVERIFIED";
        return matches.Count==1&&matches[0] is "PREPERMIT" or "PATH_BOOTSTRAP" or "CORE_IMPORTS"
            or "CREATE_APP" or "LISTENER" or "STOP_DB"?matches[0]:"UNVERIFIED";
    }

    internal static async Task RunAsync(string profilePath,string profileSha)
    {
        Require(ChildErrorStage(Encoding.ASCII.GetBytes("WINDOWS_CORE_DIRECT_GUI_CHILD_ERROR=CORE_IMPORTS"+(char)10))=="CORE_IMPORTS"
            &&ChildErrorStage(Encoding.ASCII.GetBytes("WINDOWS_CORE_DIRECT_GUI_CHILD_ERROR=CORE_IMPORTS"))=="UNOBSERVED"
            &&ChildErrorStage(Encoding.ASCII.GetBytes("WINDOWS_CORE_DIRECT_GUI_CHILD_ERROR=UNEXPECTED"+(char)10))=="UNVERIFIED"
            &&ChildErrorStage(Encoding.ASCII.GetBytes("WINDOWS_CORE_DIRECT_GUI_CHILD_ERROR=PREPERMIT"+(char)10+
                "WINDOWS_CORE_DIRECT_GUI_CHILD_ERROR=STOP_DB"+(char)10))=="UNVERIFIED",
            "DIRECT_GUI_STAGE_PARSER_SELFTEST");
        var stage="PROFILE";
        try{await RunCoreAsync(profilePath,profileSha,value=>stage=value).ConfigureAwait(false);}
        catch
        {
            Console.WriteLine("WINDOWS_CORE_DIRECT_GUI_PARENT_ERROR="+stage);
            throw;
        }
    }

    private static async Task RunCoreAsync(string profilePath,string profileSha,Action<string> stage)
    {        Require(PreparedDirectorOwnedRuntimeSmokeTests.IsHostedGuiFixture()
            &&Environment.GetEnvironmentVariable("GITHUB_REF")==Ref,
            "DIRECT_GUI_HOSTED_FIXTURE_ONLY");
        var runner=Path.GetFullPath(Environment.GetEnvironmentVariable("RUNNER_TEMP")
            ??throw new InvalidDataException("DIRECT_GUI_RUNNER_TEMP"));
        var repo=Path.GetFullPath(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE")
            ??throw new InvalidDataException("DIRECT_GUI_REPO"));
        Require(Under(profilePath,runner),"DIRECT_GUI_PROFILE_ROOT");
        using var scope=new RuntimeFileScope();
        var profileFile=scope.Pin(profilePath,null,1,20L*1024*1024);
        await profileFile.RequireHashAsync(profileSha,CancellationToken.None).ConfigureAwait(false);
        using var doc=JsonDocument.Parse(await profileFile.ReadBytesAsync(20*1024*1024,CancellationToken.None)
            .ConfigureAwait(false));
        var p=doc.RootElement;
        Require(Text(p,"schema")=="windows_core_direct_gui_fixture.v1"
            &&Text(p,"source_ref")==Ref&&Text(p,"source_head")==Environment.GetEnvironmentVariable("GITHUB_SHA")
            &&Text(p,"artifact_sha256")==ArtifactSha&&Text(p,"artifact_run")=="51998149480"
            &&Text(p,"core_wheel_sha256")==CoreSha
            &&p.GetProperty("port").GetInt32()==Port,"DIRECT_GUI_PROFILE_BINDING");
        var slot=Text(p,"slot");var root=Text(p,"runtime_root");var script=Text(p,"child");var baseFixture=Text(p,"base_fixture");
        Require(Under(slot,runner)&&Under(root,runner)&&Under(script,repo)&&Under(baseFixture,repo)
            &&!Directory.Exists(root)&&!File.Exists(root),"DIRECT_GUI_PRIVATE_ROOT");
        Require(Text(p,"site_target")==Path.Combine(slot,"core-site")
            &&p.GetProperty("runtime_versions").EnumerateObject().Count()==62
            &&Text(p,"github_run_id")==Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),"DIRECT_GUI_TARGET_PROFILE");
        stage("SLOT_PIN");
        using var packageBudget=new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var package=await HeldSlot.OpenAsync(p,slot,packageBudget.Token).ConfigureAwait(false);
        stage("LAUNCH_PROFILE");
        var executable=Path.Combine(slot,"pythonw.exe");
        var image=package.File("pythonw.exe");
        image.RequireGuiExecutable();
        await image.RequireHashAsync(Text(p,"pythonw_sha256"),CancellationToken.None).ConfigureAwait(false);
        var childScript=scope.Pin(script,null,1,65536);
        await childScript.RequireHashAsync(Text(p,"child_sha256"),CancellationToken.None).ConfigureAwait(false);
        var helperScript=scope.Pin(baseFixture,null,1,65536);
        await helperScript.RequireHashAsync(Text(p,"base_fixture_sha256"),CancellationToken.None).ConfigureAwait(false);
        Require(Under(Environment.ProcessPath!,runner),"DIRECT_GUI_PARENT_ROOT");
        using var parent=Process.GetCurrentProcess();
        var parentImage=scope.Pin(Environment.ProcessPath!,null,1,64L*1024*1024);
        parentImage.RequireGuiExecutable();
        var owner=Sid(parent);
        var instance=Hash(RandomNumberGenerator.GetBytes(32));
        var token=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=')
            .Replace('+','-').Replace('/','_');
        Require(token.Length==43,"DIRECT_GUI_SYNTHETIC_TOKEN");
        var start=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            WorkingDirectory=Path.GetDirectoryName(root)!};
        start.Environment.Clear();
        var system=Environment.GetEnvironmentVariable("SystemRoot")??throw new InvalidDataException("DIRECT_GUI_SYSTEMROOT");
        start.Environment["SystemRoot"]=system;
        start.Environment["WINDIR"]=system;
        start.Environment["PATH"]=Path.Combine(system,"System32");
        foreach(var name in new[]{"GITHUB_ACTIONS","RUNNER_ENVIRONMENT","RUNNER_OS","GITHUB_EVENT_NAME","GITHUB_REF","RUNNER_TEMP"})
            start.Environment[name]=Environment.GetEnvironmentVariable(name)
                ??throw new InvalidDataException("DIRECT_GUI_HOSTED_ENV");
        foreach(var name in new[]{"USERPROFILE","APPDATA","LOCALAPPDATA","TEMP","TMP"})
            start.Environment[name]=start.WorkingDirectory;
        foreach(var arg in new[]{"-I","-S","-B",script,slot,root,baseFixture,instance})start.ArgumentList.Add(arg);
        var commandSha=Hash(JsonSerializer.SerializeToUtf8Bytes(new{start.FileName,start.WorkingDirectory,
            Arguments=start.ArgumentList.ToArray(),Environment=start.Environment.OrderBy(x=>x.Key).ToArray()}));
        using var job=WindowsProcessJob.TryCreateSingleProcess()??throw new InvalidDataException("DIRECT_GUI_JOB_ABSENT");
        stage("START");
        RequireIdle();scope.Recheck(CancellationToken.None);
        using var child=Process.Start(start)??throw new InvalidDataException("DIRECT_GUI_START");
        var capture=new StderrCapture();
        var stderr=Task.Run(()=>capture.DrainAsync(child.StandardError.BaseStream));
        using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(120));var ct=budget.Token;
        var accessorCalls=0;
        var captureComplete=false;
        try
        {
            stage("ADOPT");
            _=child.SafeHandle;
            var creation=child.StartTime.ToUniversalTime().ToFileTimeUtc();
            Require(job.Adopt(child),"DIRECT_GUI_STRICT_ADOPT");
            var mappedNt=PreparedDirectorReviewedHostSecurityLease.ReadHeldNtName(image.Handle);
            LocalCoreLaunchPin Observe()
            {
                scope.Recheck(ct);image.Recheck();
                Require(!child.HasExited&&child.StartTime.ToUniversalTime().ToFileTimeUtc()==creation
                    &&Sid(child)==owner,"DIRECT_GUI_RETAINED_PROCESS_CHANGED");
                var main=child.MainModule??throw new InvalidDataException("DIRECT_GUI_MAIN_IMAGE_ABSENT");
                Require(string.Equals(main.FileName,image.Identity.FinalPath,StringComparison.OrdinalIgnoreCase),
                    "DIRECT_GUI_MAIN_IMAGE_PATH");
                var address=(ulong)(nuint)main.BaseAddress;
                var mapped=PreparedDirectorReviewedHostSecurityLease.MeasureMappedImage(child,address);
                Require(address>0&&mapped["query_complete"]!.GetValue<bool>()
                    &&mapped["mapped_name_complete"]!.GetValue<bool>()
                    &&mapped["allocation_base"]!.GetValue<ulong>()==address
                    &&mapped["memory_type"]!.GetValue<uint>()==0x1000000u
                    &&mapped["mapped_nt_path"]!.GetValue<string>()==mappedNt,"DIRECT_GUI_MAIN_IMAGE_MAPPING");
                WindowsProcessJob.RequireNoObservedChild(child.Id);
                Require(job.RequireSingleProcessAccounting()==(1u,1u,0u)&&job.RequireSingleProcessLimits()==(0x2008u,1u),
                    "DIRECT_GUI_STRICT_JOB");
                return new LocalCoreLaunchPin(child.Id,creation,Port,owner,instance,profileSha,CoreSha,
                    Text(p,"pythonw_sha256"),commandSha,Hash(JsonSerializer.SerializeToUtf8Bytes(image.Identity)));
            }
            var expected=Observe();
            stage("WAIT");
            Require(await PreparedDirectorRuntimePipe.ReadMarkerAsync(child.StandardOutput,96,ct).ConfigureAwait(false)
                =="WINDOWS_CORE_DIRECT_GUI_WAIT","DIRECT_GUI_WAIT");
            stage("PRE_G");
            RequireIdle(child.Id);
            Require(!Directory.Exists(root),"DIRECT_GUI_PREPERMIT_ROOT");
            await package.RequireCurrentAsync(ct).ConfigureAwait(false);
            Require(Observe()==expected,"DIRECT_GUI_PREPERMIT_IDENTITY");
            Console.WriteLine("WINDOWS_CORE_DIRECT_GUI_PREPERMIT=PASS; ACTUAL_GUI_PE; RETAINED_SID_IMAGE_JOB; NO_LISTENER");
            stage("READY");
            var permit=Encoding.ASCII.GetBytes("G"+token);
            try
            {
                await child.StandardInput.BaseStream.WriteAsync(permit,ct).ConfigureAwait(false);
                await child.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally{CryptographicOperations.ZeroMemory(permit);}
            Require(await PreparedDirectorRuntimePipe.ReadMarkerAsync(child.StandardOutput,128,ct).ConfigureAwait(false)
                =="WINDOWS_CORE_DIRECT_GUI_READY "+instance,"DIRECT_GUI_READY");
            stage("PEER_CPU");
            LocalCoreHeldProcessEvidence Held()=>new((ulong)(nuint)child.SafeHandle.DangerousGetHandle(),
                true,true,Observe());
            LocalCoreSocketEvidence SocketRow(Socket socket)
            {
                var local=(IPEndPoint)socket.LocalEndPoint!;var remote=(IPEndPoint)socket.RemoteEndPoint!;
                return new((ulong)(nuint)socket.Handle,parent.Id,owner,socket.Connected,socket.AddressFamily,
                    socket.SocketType,socket.ProtocolType,local.Address,local.Port,remote.Address,remote.Port);
            }
            LocalCorePeerEvidence Evidence(Socket socket)
            {
                var before=SocketRow(socket);var held=Held();var rows=TcpRows();var afterHeld=Held();var after=SocketRow(socket);
                return new(before,held,true,true,rows,after,afterHeld);
            }
            string AccessToken(){accessorCalls++;return token;}
            void Deny(LocalCoreLaunchPin pin,LocalCorePeerEvidence evidence)
            {
                var count=accessorCalls;
                try
                {
                    WindowsLocalCorePeerProof.RequireEvidence(pin,evidence);
                    _=AccessToken();
                }
                catch(InvalidDataException){Require(accessorCalls==count,"DIRECT_GUI_DENIAL_BEFORE_ACCESS");return;}
                throw new InvalidDataException("DIRECT_GUI_WRONG_PEER_ACCEPTED");
            }
            async Task<(int Status,byte[] Body)> Get(string path,bool authenticated,bool negatives=false)
            {
                using var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback,Port),ct).ConfigureAwait(false);
                var evidence=Evidence(socket);
                if(negatives)
                {
                    Deny(expected with{ServerPid=parent.Id},evidence);
                    Deny(expected with{Port=Port+1},evidence);
                    Deny(expected with{ExecutableSha256=new string('a',64)},evidence);
                }
                WindowsLocalCorePeerProof.RequireEvidence(expected,Evidence(socket));
                var authorization=authenticated?"Authorization: Bearer "+AccessToken()+"\r\n":"";
                using var stream=new NetworkStream(socket,ownsSocket:false);
                var request=Encoding.ASCII.GetBytes("GET "+path+" HTTP/1.1\r\nHost: 127.0.0.1:8765\r\nConnection: close\r\n"
                    +authorization+"\r\n");
                try{await stream.WriteAsync(request,ct).ConfigureAwait(false);}
                finally{CryptographicOperations.ZeroMemory(request);}
                using var reply=new MemoryStream();var data=new byte[4096];
                for(int read;(read=await stream.ReadAsync(data,ct).ConfigureAwait(false))>0;)
                {
                    Require(reply.Length+read<=Cap,"DIRECT_GUI_HTTP_RESPONSE_LIMIT");reply.Write(data,0,read);
                }
                var raw=reply.ToArray();var index=raw.AsSpan().IndexOf("\r\n\r\n"u8);
                Require(index>=0,"DIRECT_GUI_HTTP_HEADERS");
                var lines=Encoding.ASCII.GetString(raw,0,index).Split("\r\n",StringSplitOptions.None);
                var status=lines[0].Split(' ');
                Require(status.Length>=2&&status[0]=="HTTP/1.1"&&int.TryParse(status[1],System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out _),"DIRECT_GUI_HTTP_STATUS");
                var lengths=lines.Skip(1).Where(line=>line.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase)).ToArray();
                Require(lengths.Length==1&&int.TryParse(lengths[0].Split(':',2)[1].Trim(),System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var length)
                    &&length==raw.Length-index-4,"DIRECT_GUI_HTTP_BODY_LENGTH");
                return(int.Parse(status[1],System.Globalization.CultureInfo.InvariantCulture),raw[(index+4)..]);
            }
            var health=await Get("/api/v1/health",false,negatives:true).ConfigureAwait(false);
            using(var healthJson=JsonDocument.Parse(health.Body))
                Require(health.Status==200&&Text(healthJson.RootElement,"status")=="ok"
                    &&Text(healthJson.RootElement,"database")=="ok"&&Text(healthJson.RootElement,"version")=="2.3.27.1",
                    "DIRECT_GUI_FULL_CORE_HEALTH");
            Require((await Get("/api/v1/workers/status",false).ConfigureAwait(false)).Status==401
                &&(await Get("/api/v1/workers/status",true).ConfigureAwait(false)).Status==200,
                "DIRECT_GUI_DEVICE_AUTH");
            const string ownerPath="/api/v1/owner-structured-reviews/goals/disposable/proposal";
            Require((await Get(ownerPath,true).ConfigureAwait(false)).Status==403
                &&(await Get(ownerPath,false).ConfigureAwait(false)).Status==401&&accessorCalls==2,
                "DIRECT_GUI_NO_OWNER_AUTHORITY");
            Console.WriteLine("WINDOWS_CORE_DIRECT_GUI_PEER_NEGATIVES=PASS; WRONG_PID_IMAGE_PORT_DENIED_BEFORE_ACCESS");
            stage("STOP");
            await child.StandardInput.BaseStream.WriteAsync("S"u8.ToArray(),ct).ConfigureAwait(false);
            await child.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
            Require(await PreparedDirectorRuntimePipe.ReadMarkerAsync(child.StandardOutput,128,ct).ConfigureAwait(false)
                =="WINDOWS_CORE_DIRECT_GUI_CHILD_CLEAN; FULL_CREATE_APP; NO_OWNER_OR_PRODUCTION","DIRECT_GUI_CHILD_CLEAN");
            child.StandardInput.Close();await child.WaitForExitAsync(ct).ConfigureAwait(false);
            Require(child.ExitCode==0&&await job.WaitUntilEmptyAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false)
                &&job.RequireSingleProcessAccounting()==(0u,1u,0u),"DIRECT_GUI_CLEAN_JOB_EXIT");
            var staleDenied=false;
            try{_=Observe();}catch(InvalidDataException){staleDenied=true;}
            Require(staleDenied&&accessorCalls==2,"DIRECT_GUI_STALE_PROCESS_DENIED");
            stage("FINAL_HELD_SLOT");
            RequireIdle();await package.RequireCurrentAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if(!child.HasExited)
            {
                job.Terminate();
                if(!child.WaitForExit(5000)){child.Kill(entireProcessTree:false);child.WaitForExit(5000);}
            }
            // Drain independently throughout the launch. Never emit token/raw
            // stderr into CI stdout; keep a bounded private runner-temp record.
            try{await stderr.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);}
            catch(TimeoutException){/* Preserve only the bounded partial snapshot. */}
            var captured=capture.Snapshot();
            captureComplete=captured.Completed&&!captured.Faulted&&!captured.Truncated;
            var secret=Encoding.ASCII.GetBytes(token);
            var secretObserved=false;
            for(var i=0;i<=secret.Length-8;i++)
                secretObserved|=captured.Bytes.AsSpan().IndexOf(secret.AsSpan(i,8))>=0;
            var suppressed=!captureComplete||secretObserved;
            captureComplete&=!secretObserved;
            CryptographicOperations.ZeroMemory(secret);
            try
            {
                using var output=new FileStream(Path.Combine(Path.GetDirectoryName(root)!,"direct-gui-stderr.bin"),
                    FileMode.CreateNew,FileAccess.Write,FileShare.None);
                if(!suppressed)output.Write(captured.Bytes);
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine("WINDOWS_CORE_DIRECT_GUI_STDERR_RETENTION_UNVERIFIED");
                captureComplete=false;
            }
            Console.WriteLine("WINDOWS_CORE_DIRECT_GUI_CHILD_ERROR_STAGE="+ChildErrorStage(captured.Bytes));
            Console.WriteLine($"WINDOWS_CORE_DIRECT_GUI_STDERR_BYTES={captured.Bytes.Length}; COMPLETED={captured.Completed}; TRUNCATED={captured.Truncated}; FAULTED={captured.Faulted}; SUPPRESSED={suppressed}; SHA256={Hash(captured.Bytes)}");
            CryptographicOperations.ZeroMemory(captured.Bytes);
        }
        stage("STDERR_CLOSURE");
        Require(captureComplete,"DIRECT_GUI_STDERR_INCOMPLETE");
        Console.WriteLine("WINDOWS_CORE_DIRECT_GUI=PASS; ACTUAL_PYTHONW; STRICT_JOB; SAME_SOCKET_PEER; FULL_CREATE_APP; NO_AUTHORITY");
    }
}
