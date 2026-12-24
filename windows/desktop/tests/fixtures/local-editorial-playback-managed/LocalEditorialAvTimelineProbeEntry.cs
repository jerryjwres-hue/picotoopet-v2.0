// Test-only entry for real admitted local snapshot; never a product route.
// No private paths, media, user identifiers, credentials or production surface.
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

internal static class LocalEditorialAvTimelineProbeEntry
{
    private const uint AbiVersion=1;
    private const uint System32Search=0x00000800;
    private const string NativeDllName="fixed_av_timeline_probe.dll";

    [StructLayout(LayoutKind.Sequential,Pack=8)]
    private struct Facts
    {
        internal uint Size,Version;
        internal ulong Bytes;
        internal long Duration;
        internal uint Width,Height,Rate,Channels;
    }
    [StructLayout(LayoutKind.Sequential,Pack=8,CharSet=CharSet.Ansi)]
    private struct Result
    {
        internal uint Size,Version,Status,AudioPackets,VideoFrames,Rate,Channels,Reserved;
        internal long PcmFrames,AudioFirst,AudioEnd,VideoFirst,VideoLast,PairPts,PairAudioIndex,PairError;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=96)]
        internal string Stage;
    }
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ProbeDelegate(IntPtr readOnlyIStream, in Facts facts,ref Result result);

#pragma warning disable SYSLIB1054
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern IntPtr LoadLibraryExW(string fullPath,IntPtr file,uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    private static extern IntPtr GetProcAddress(IntPtr module,[In,MarshalAs(UnmanagedType.LPArray,ArraySubType=UnmanagedType.U1)] byte[] name);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern uint GetModuleFileNameW(IntPtr module,[Out] char[] path,uint size);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",ExactSpelling=true)]
    private static extern IntPtr GetStdHandle(int channel);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(IntPtr handle,byte[] buffer,uint bytes,out uint written,IntPtr overlapped);
#pragma warning restore SYSLIB1054

    private static void Require(bool value,string stage)
    {
        if(!value)throw new InvalidDataException(stage);
    }
    private static bool IsSha(string s)=>s.Length==64&&s.All(x=>x is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static void Emit(string text,bool error=false)
    {
        byte[] bytes=Encoding.UTF8.GetBytes(text+"\n");
        var handle=GetStdHandle(error?-12:-11);
        if(bytes.Length>4096||handle==IntPtr.Zero||handle==new IntPtr(-1)||
           !WriteFile(handle,bytes,(uint)bytes.Length,out var written,IntPtr.Zero)||written!=bytes.Length)
            throw new IOException("R6_AV_HARNESS_OUTPUT_UNAVAILABLE");
    }
    private static string StageOnly(string? value)
    {
        // Never echo exception message, file path, stream content, or command-line input.
        return value is {Length:>0 and <=95}&&value.All(c=>c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')?
            value:"UNCLASSIFIED_NATIVE_FAILURE";
    }
    private static void SelfCheckAbi()
    {
        Require(Marshal.SizeOf<Facts>()==40&&Marshal.SizeOf<Result>()==192&&
                Marshal.OffsetOf<Facts>(nameof(Facts.Duration)).ToInt32()==16&&
                Marshal.OffsetOf<Result>(nameof(Result.PcmFrames)).ToInt32()==32&&
                Marshal.OffsetOf<Result>(nameof(Result.Stage)).ToInt32()==96,
                "R6_AV_HARNESS_ABI_LAYOUT_MISMATCH");
    }

    // Test-only same-process diagnostic, generated and deployed by hosted CI.
    // --probe-private-av <verified project folder> <assembly receipt> <media SHA> <media bytes> <DLL SHA>
    // Arguments come only from the explicitly authorized local test runner. The
    // DLL receives only actual OpenReadStream(), never a filename/URL/receipt path.
    [MTAThread]
    public static int Main(string[] args)
    {
        try
        {
            SelfCheckAbi();
            if(args.Length==1&&args[0]=="--abi-only"){
                // Real admitted synthetic receipt bytes, not media decoding or sound.
                SnapshotComStreamTests.Run();
                Emit("R6_MANAGED_AV_ABI_LAYOUT_AND_STREAM_BRIDGE=PASS; NO_MEDIA; NO_DEVICE");
                return 0;
            }
            Require(args.Length==6&&args[0]=="--probe-private-av","R6_AV_HARNESS_EXACT_ARGUMENTS_REQUIRED");
            bool validBytes=long.TryParse(args[4],NumberStyles.None,CultureInfo.InvariantCulture,out long bytes);
            Require(IsSha(args[3])&&IsSha(args[5])&&validBytes&&
                    bytes>0&&bytes<=128L*1024*1024,"R6_AV_HARNESS_EXACT_DIGEST_BYTES_REQUIRED");
            using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var evidence=LocalEditorialReviewReader.ReadCutAsync(args[1],args[2],ct.Token).GetAwaiter().GetResult();
            Require(evidence.Authority=="NONE"&&!evidence.CanQueue&&!evidence.CanPublish&&
                    evidence.MediaSha256==args[3]&&evidence.MediaBytes==bytes,"R6_AV_HARNESS_EXPECTED_ADMITTED_PROJECT_MISMATCH");
            var snapshot=LocalEditorialReviewReader.ReadPlaybackSnapshotAsync(evidence,ct.Token).GetAwaiter().GetResult();
            var actual=snapshot.Facts;
            Require(snapshot.ByteCount==bytes&&actual.AudioChannels is 1 or 2&&actual.AudioSampleRate>0,
                    "R6_AV_HARNESS_ADMITTED_AUDIO_REQUIRED");
            var facts=new Facts{
                Size=40,Version=AbiVersion,Bytes=(ulong)snapshot.ByteCount,Duration=actual.Duration.Ticks,
                Width=(uint)actual.Width,Height=(uint)actual.Height,Rate=(uint)actual.AudioSampleRate,
                Channels=(uint)actual.AudioChannels
            };
            // Only fixed sibling DLL, pinned directory+no-follow leaf, measured hash
            // and loaded module path; no search of cwd/PATH/plugin directory.
            var directory=Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
            using var chain=new LocalEditorialDirectoryChain(directory);
            using var pinned=new LocalEditorialPinnedFile(Path.Combine(directory,NativeDllName),chain);
            Require(pinned.Identity.Length is >0 and <=2*1024*1024&&pinned.Stream.Length==pinned.Identity.Length,
                    "R6_AV_HARNESS_DLL_SIZE_INVALID");
            var dllSha=Convert.ToHexString(SHA256.HashData(pinned.Stream)).ToLowerInvariant();
            Require(dllSha==args[5],"R6_AV_HARNESS_DLL_DIGEST_MISMATCH");
            pinned.Recheck();chain.Recheck();ct.Token.ThrowIfCancellationRequested();
            IntPtr module=LoadLibraryExW(pinned.Identity.FinalPath,IntPtr.Zero,System32Search);
            Require(module!=IntPtr.Zero,"R6_AV_HARNESS_PINNED_DLL_LOAD_FAILED");
            var loaded=new char[32768];
            uint n=GetModuleFileNameW(module,loaded,(uint)loaded.Length);
            Require(n>0&&n<loaded.Length&&new string(loaded,0,(int)n)==pinned.Identity.FinalPath,
                    "R6_AV_HARNESS_DLL_IDENTITY_CHANGED");
            var fn=GetProcAddress(module,Encoding.ASCII.GetBytes("R6ProbeFixedAvTimeline\0"));
            Require(fn!=IntPtr.Zero,"R6_AV_HARNESS_FIXED_ABI_NOT_FOUND");
            var probe=Marshal.GetDelegateForFunctionPointer<ProbeDelegate>(fn);
            pinned.Recheck();chain.Recheck();
            // Actual immutable snapshot COM adapter from independently reviewed lane.
            // No raw array or path is passed to the native probe.
            using var input=new SnapshotComStreamBridge(snapshot);
            var nativeStream=input.GetIStreamInterface();
            Require(nativeStream!=IntPtr.Zero,"R6_AV_HARNESS_IMMUTABLE_STREAM_CCW_FAILED");
            var result=new Result{Size=192,Version=AbiVersion,Stage=string.Empty};
            int status;
            try { status=probe(nativeStream,in facts,ref result); }
            finally { Marshal.Release(nativeStream);GC.KeepAlive(input); }
            // Keep loaded native module mapped until test process exits, including
            // error/timeout paths; never unload beneath asynchronous MF callbacks.
            pinned.Recheck();chain.Recheck();
            Require(result.Size==192&&result.Version==AbiVersion,"R6_AV_HARNESS_RESULT_ABI_MISMATCH");
            if(status!=0||result.Status!=0){
                Emit($"R6_REAL_ADMITTED_AV_TIMELINE_FAILED; HRESULT=0x{unchecked((uint)status):X8}; STAGE={StageOnly(result.Stage)}",true);
                return 3;
            }
            Require(result.Stage=="ACTUAL_PCM16_AND_H264_PTS_PAIR_PROVEN_NO_DEVICE_OUTPUT"&&
                    result.AudioPackets>=3&&result.PcmFrames>=actual.AudioSampleRate/5&&result.VideoFrames>=2&&
                    result.Rate==facts.Rate&&result.Channels==facts.Channels&&result.AudioEnd>result.AudioFirst&&
                    result.VideoLast>result.VideoFirst&&result.PairAudioIndex>=0&&result.PairAudioIndex<result.PcmFrames&&
                    result.PairPts>=result.VideoFirst&&result.PairPts<=result.VideoLast&&
                    result.PairError>=0&&result.PairError<=(10_000_000L+actual.AudioSampleRate-1)/actual.AudioSampleRate,
                    "R6_AV_HARNESS_NATIVE_RESULT_INCOMPLETE");
            // Independently verify a NONZERO real decoded video PTS maps inside
            // the actual decoded contiguous audio interval. The initial native
            // pair can be t=0; zero alone is too weak a timing demonstration.
            long laterDelta=checked(result.VideoLast-result.AudioFirst);
            Require(laterDelta>0&&result.VideoLast<result.AudioEnd,"R6_AV_HARNESS_LATER_PTS_OUTSIDE_ACTUAL_PCM");
            long laterIndex=checked((laterDelta*actual.AudioSampleRate+5_000_000L)/10_000_000L);
            Require(laterIndex>0&&laterIndex<result.PcmFrames,"R6_AV_HARNESS_LATER_PCM_INDEX_INVALID");
            long laterTicks=checked((laterIndex*10_000_000L+actual.AudioSampleRate/2)/actual.AudioSampleRate);
            long laterError=Math.Abs(laterDelta-laterTicks);
            Require(laterError<=(10_000_000L+actual.AudioSampleRate-1)/actual.AudioSampleRate,
                    "R6_AV_HARNESS_LATER_PCM_PAIR_ROUNDING_INVALID");
            Emit($"R6_REAL_ADMITTED_AV_TIMELINE=PASS; AUDIO_PCM16_PACKETS={result.AudioPackets}; PCM_FRAMES={result.PcmFrames}; RATE={result.Rate}; CHANNELS={result.Channels}; VIDEO_DECODED_FRAMES={result.VideoFrames}; AUDIO_PTS_100NS={result.AudioFirst},{result.AudioEnd}; VIDEO_PTS_100NS={result.VideoFirst},{result.VideoLast}; PAIRED_VIDEO_PTS={result.PairPts}; PAIRED_PCM_INDEX={result.PairAudioIndex}; ROUNDING_ERROR_100NS={result.PairError}; LATER_VIDEO_PTS={result.VideoLast}; LATER_PCM_INDEX={laterIndex}; LATER_ROUNDING_ERROR_100NS={laterError}; NO_AUDIO_OUTPUT; NO_DEVICE_CLOCK; NO_MEDIA_EXPORT; NOT_PRODUCT");
            return 0;
        }
        catch(InvalidDataException error)
        {
            try { Emit("R6_AV_HARNESS_FAILED; STAGE="+StageOnly(error.Message),true); } catch { }
            return 2;
        }
        catch(Exception error)
        {
            try { Emit("R6_AV_HARNESS_FAILED; ERROR_TYPE="+error.GetType().Name,true); } catch { }
            return 2;
        }
    }
}
