using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>A read-only image view of our own hosted smoke PE copied to synthetic
/// snapshot storage. SEC_IMAGE_NO_EXECUTE maps bytes without running the PE,
/// imports, DllMain or a real interpreter. No runtime, provider or child launch.</summary>
internal static class PreparedDirectorInstalledMappedModuleSmokeTests
{
    internal static void RequireHosted()
    {
        SmokeAssert.True(OperatingSystem.IsWindows()&&IntPtr.Size==8
            &&Environment.GetEnvironmentVariable("CI")=="true"
            &&Environment.GetEnvironmentVariable("GITHUB_ACTIONS")=="true"
            &&Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")=="github-hosted"
            &&Environment.GetEnvironmentVariable("GITHUB_REPOSITORY")=="jerryjwres-hue/picotoopet-v2.0"
            &&Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME")=="workflow_dispatch","disposable hosted mapped-image fixture only");
    }

    internal static void Check(IDisposable mirror,string canonical,string other,string expectedSha)
    {
        RequireHosted();
        const BindingFlags instance=BindingFlags.NonPublic|BindingFlags.Instance,stat=BindingFlags.NonPublic|BindingFlags.Static;
        var strict=mirror.GetType().GetMethod("TryRequirePrivateModule",instance)!;
        var mapped=mirror.GetType().GetMethod("TryRequireInstalledMappedPrivateModule",instance);
        var security=typeof(P0MediaWorkerHost).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorReviewedHostSecurityLease")!;
        var measure=security.GetMethod("MeasureMappedImage",stat)!;
        var heldName=security.GetMethod("ReadHeldNtName",stat)!;
        var alias=Path.Combine(Path.GetDirectoryName(canonical)!,"VCRUNTIME140.dll");
        SmokeAssert.True(alias!=canonical&&StringComparer.OrdinalIgnoreCase.Equals(alias,canonical),
            "case-only full path alias of admitted leaf");
        var lowerArgs=new object?[]{canonical,null};var upperArgs=new object?[]{alias,null};
        SmokeAssert.True((bool)strict.Invoke(mirror,lowerArgs)!&&Equals(expectedSha,lowerArgs[1]),"original exact private import origin and SHA");
        SmokeAssert.True(!(bool)strict.Invoke(mirror,upperArgs)!,"original import origin retains case-exact membership");

        using var process=Process.GetCurrentProcess();
        using var lower=new FileStream(canonical,FileMode.Open,FileAccess.Read,FileShare.Read);
        using var upper=new FileStream(alias,FileMode.Open,FileAccess.Read,FileShare.Read);
        var nt=(string)heldName.Invoke(null,[lower.SafeFileHandle])!;
        SmokeAssert.Equal(nt,(string)heldName.Invoke(null,[upper.SafeFileHandle])!,"independent held alias canonical NT name");
        using var image=new ImageView(upper,image:true);
        var actual=(JsonObject)measure.Invoke(null,[process,image.Base])!;
        SmokeAssert.True(actual["query_complete"]!.GetValue<bool>()&&actual["mapped_name_complete"]!.GetValue<bool>()
            &&actual["memory_type"]!.GetValue<uint>()==0x1000000u&&actual["allocation_base"]!.GetValue<ulong>()==image.Base,
            "real committed MEM_IMAGE allocation at exact base");
        SmokeAssert.Equal(nt,actual["mapped_nt_path"]!.GetValue<string>(),"actual mapped NT identity equals held canonical name");
        Console.WriteLine("PREPARED_DIRECTOR_MAPPED_MODULE_FIXTURE=MEM_IMAGE; CANONICAL_NT_PATH; NO_EXECUTE");

        (bool Accepted,string? Canonical) Resolve(string path,ulong address)
        {
            // Before the fix, reproduce the exact old case-exact snapshot lookup
            // used by the owned process's native module observation.
            if(mapped is null)
            {
                object?[] oldArgs=[path,null];
                return ((bool)strict.Invoke(mirror,oldArgs)!,path);
            }
            object?[] args=[path,process,address,null];
            return ((bool)mapped.Invoke(mirror,args)!,(string?)args[3]);
        }
        var positive=Resolve(alias,image.Base);
        SmokeAssert.True(positive.Accepted,"PREPARED_DIRECTOR_INSTALLED_MAPPED_MODULE_RED: real case alias denied");
        SmokeAssert.True(mapped is not null,"dedicated observed image resolver required");
        SmokeAssert.Equal(canonical,positive.Canonical,"image alias must record original canonical selected path");
        var exact=Resolve(canonical,image.Base);
        SmokeAssert.True(exact.Accepted&&exact.Canonical==canonical,"exact path and alias bind the same image");

        void Deny(string path,ulong address,string reason)
        {
            try
            {
                if(!Resolve(path,address).Accepted)return;
            }
            catch(TargetInvocationException e)when(e.InnerException is IOException or InvalidDataException or UnauthorizedAccessException){return;}
            throw new InvalidOperationException("PREPARED_DIRECTOR_MAPPED_MODULE_ACCEPTED_INVALID: "+reason);
        }
        Deny(alias,0,"zero allocation");
        Deny(alias,checked(image.Base+4096),"non-base address in actual IMAGE mapping");
        using var data=new ImageView(upper,image:false);
        var dataFacts=(JsonObject)measure.Invoke(null,[process,data.Base])!;
        SmokeAssert.True(dataFacts["memory_type"]!.GetValue<uint>()==0x40000u,"real ordinary MEM_MAPPED negative control");
        Deny(alias,data.Base,"ordinary non-image mapping");
        using var distinct=new FileStream(other,FileMode.Open,FileAccess.Read,FileShare.Read);
        SmokeAssert.Equal(lower.Length,distinct.Length,"same byte length separate actual source file");
        SmokeAssert.Equal(expectedSha,Convert.ToHexStringLower(SHA256.HashData(distinct)),"same bytes in distinct actual source file");
        using var alien=new ImageView(distinct,image:true);
        var otherFacts=(JsonObject)measure.Invoke(null,[process,alien.Base])!;
        SmokeAssert.True(otherFacts["query_complete"]!.GetValue<bool>()&&otherFacts["mapped_name_complete"]!.GetValue<bool>()
            &&otherFacts["memory_type"]!.GetValue<uint>()==0x1000000u&&otherFacts["mapped_nt_path"]!.GetValue<string>()!=nt,
            "real distinct same-byte image has different canonical NT path");
        Deny(alias,alien.Base,"same bytes in distinct mapped file cannot bind admitted path");
        Deny(other,alien.Base,"unadmitted original source path cannot become private");
        Deny(Path.Combine(Path.GetDirectoryName(canonical)!,"unlisted.dll"),image.Base,"unknown full path");
        Deny(Path.Combine(Path.GetDirectoryName(canonical)!,"VCRUNT~1.DLL"),image.Base,"non-case short-name alias");
        var unlisted=Path.Combine(Path.GetDirectoryName(canonical)!,"unlisted.dll");
        File.Copy(other,unlisted);
        try
        {
            using var unlistedFile=new FileStream(unlisted,FileMode.Open,FileAccess.Read,FileShare.Read);
            using var unlistedImage=new ImageView(unlistedFile,image:true);
            Deny(unlisted,unlistedImage.Base,"actual unadmitted same-byte mapped leaf inside mirror");
        }
        finally{File.Delete(unlisted);}
        Deny(Path.Combine(Path.GetDirectoryName(canonical)!,".","VCRUNTIME140.dll"),image.Base,"unnormalized path");
        Deny(canonical+":stream",image.Base,"alternate data stream");
        var reparse=Path.Combine(Path.GetDirectoryName(canonical)!,"linked.dll");
        File.CreateSymbolicLink(reparse,canonical);
        try
        {
            Deny(reparse,image.Base,"unadmitted symlink to exact held file");
            var recheck=mirror.GetType().GetMethod("Recheck",instance)!;
            try{recheck.Invoke(mirror,[CancellationToken.None]);}
            catch(TargetInvocationException e)when(e.InnerException is IOException or InvalidDataException or UnauthorizedAccessException){return;}
            throw new InvalidOperationException("extra reparse leaf accepted by exact membership");
        }
        finally{File.Delete(reparse);}
    }

    private sealed class ImageView : IDisposable
    {
        private readonly SafeFileHandle _mapping;
        private readonly IntPtr _view;
        internal ulong Base=>unchecked((ulong)_view.ToInt64());
        internal ImageView(FileStream file,bool image)
        {
            // PAGE_READONLY | SEC_IMAGE_NO_EXECUTE, FILE_MAP_READ. There is no
            // executable view, code invocation, LoadLibrary, or remote access.
            _mapping=CreateFileMapping(file.SafeFileHandle,IntPtr.Zero,image?0x11000002u:0x02u,0,0,null);
            if(_mapping.IsInvalid){_mapping.Dispose();throw new IOException("hosted fixture mapping failed");}
            _view=MapViewOfFile(_mapping,0x4u,0,0,UIntPtr.Zero);
            if(_view==IntPtr.Zero){_mapping.Dispose();throw new IOException("hosted fixture view failed");}
        }
        public void Dispose()
        {
            try{if(!UnmapViewOfFile(_view))throw new IOException("hosted fixture view cleanup failed");}
            finally{_mapping.Dispose();}
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",EntryPoint="CreateFileMappingW",ExactSpelling=true,CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern SafeFileHandle CreateFileMapping(SafeFileHandle file,IntPtr attributes,uint protection,uint high,uint low,string? name);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",EntryPoint="MapViewOfFile",ExactSpelling=true,SetLastError=true)]
    private static extern IntPtr MapViewOfFile(SafeFileHandle mapping,uint access,uint high,uint low,UIntPtr bytes);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",EntryPoint="UnmapViewOfFile",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnmapViewOfFile(IntPtr view);
}
