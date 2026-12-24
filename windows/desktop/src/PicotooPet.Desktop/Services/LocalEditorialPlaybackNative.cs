using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PicotooPet.Desktop.Services.QualityObservation;

namespace PicotooPet.Desktop.Services;

internal sealed record LocalEditorialPlaybackFrame(int Width, int Height, int Stride, long Pts100ns, byte[] Pixels);

internal sealed class LocalEditorialPlaybackControl
{
    private int _paused;
    private int _muted = 1;
    internal bool Paused { get => Volatile.Read(ref _paused) != 0; set => Volatile.Write(ref _paused, value ? 1 : 0); }
    internal bool Muted { get => Volatile.Read(ref _muted) != 0; set => Volatile.Write(ref _muted, value ? 1 : 0); }
}

internal interface ILocalEditorialPlaybackEngine
{
    // The implementation owns a synchronous native session on the caller's dedicated MTA.
    // Only one frame buffer is borrowed by present until it returns. No native callback or file path.
    void Run(LocalEditorialPlaybackSnapshot snapshot, LocalEditorialPlaybackControl control,
        Action<LocalEditorialPlaybackFrame> present, CancellationToken ct);
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct LocalEditorialNativeFacts
{
    internal uint Size, Version;
    internal ulong Bytes;
    internal long Duration100ns;
    internal uint Width, Height, Rate, Channels;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct LocalEditorialNativeTickResult
{
    internal uint Size, Version, Flags, Status;
    internal uint Width, Height, Stride, BytesWritten;
    internal long FramePts100ns, ClockPts100ns, Duration100ns;
    internal ulong AudioSubmittedFrames, DeviceClockPosition, DeviceClockFrequency;
}

internal readonly record struct LocalEditorialNativeIdentity(string Sha256, long ByteCount);

// Only the actual formal same-app entry can load the exact first-party native DLL whose digest
// and size were bound into that managed assembly by the official build. No sidecar EXE, source
// resolver, system setting, credential, arbitrary library name or path is accepted.
internal sealed class LocalEditorialPlaybackNative : ILocalEditorialPlaybackEngine
{
    internal const int MaxFrameBytes = 32 * 1024 * 1024;
    private const int MaxDllBytes = 8 * 1024 * 1024;
    private const string NativeFile = "PicotooPet.LocalEditorialMedia.v1.dll";
    private const string NativeFolder = "media-native";
    private const uint FrameReady = 1, Ended = 2, Paused = 4, Muted = 8, AudioClockValid = 16;
    private const uint KnownFlags = FrameReady | Ended | Paused | Muted | AudioClockValid;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int OpenFn(IntPtr stream, ref LocalEditorialNativeFacts facts, out IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int TickFn(IntPtr session, IntPtr bgra, uint capacity, ref LocalEditorialNativeTickResult result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetFn(IntPtr session, int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CloseFn(IntPtr session);

    // A resolver cancellation may leave an extraordinary pre-device native callback lease
    // until process exit. Keep exactly one verified module mapped and one pinned path for this
    // process. Never unload or re-load code still reachable by a callback. No production startup uses it.
    private static readonly Lazy<PinnedModule> Module = new(LoadExactModule,
        LazyThreadSafetyMode.ExecutionAndPublication);

    private sealed class PinnedModule : IDisposable
    {
        private readonly LocalEditorialDirectoryChain _root;
        private readonly LocalEditorialDirectoryChain _child;
        private readonly LocalEditorialPinnedFile _file;
        private readonly IntPtr _module;
        private int _entered;
        private int _disposed;

        internal PinnedModule(LocalEditorialDirectoryChain root, LocalEditorialDirectoryChain child,
            LocalEditorialPinnedFile file, IntPtr module)
        {
            _root = root; _child = child; _file = file; _module = module;
            Open = Marshal.GetDelegateForFunctionPointer<OpenFn>(NativeLibrary.GetExport(module, "R7Open"));
            Tick = Marshal.GetDelegateForFunctionPointer<TickFn>(NativeLibrary.GetExport(module, "R7Tick"));
            SetPaused = Marshal.GetDelegateForFunctionPointer<SetFn>(NativeLibrary.GetExport(module, "R7SetPaused"));
            SetMuted = Marshal.GetDelegateForFunctionPointer<SetFn>(NativeLibrary.GetExport(module, "R7SetMuted"));
            Close = Marshal.GetDelegateForFunctionPointer<CloseFn>(NativeLibrary.GetExport(module, "R7Close"));
        }

        internal OpenFn Open { get; }
        internal TickFn Tick { get; }
        internal SetFn SetPaused { get; }
        internal SetFn SetMuted { get; }
        internal CloseFn Close { get; }

        internal void Recheck()
        {
            _root.Recheck(); _child.Recheck(); _file.Recheck();
            RequireOnlyLeaf(_child.Last.FinalPath, _file.Identity.FinalPath);
        }

        internal void MarkEntered() => Interlocked.Exchange(ref _entered, 1);

        // This object is held by the process-wide Lazy. Only an unopened module may be disposed;
        // after entering native code the operating system retires its single module on process exit.
        public void Dispose()
        {
            if (Volatile.Read(ref _entered) != 0)
                throw new InvalidOperationException("LOCAL_EDITORIAL_NATIVE_PROCESS_LEASE");
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            NativeLibrary.Free(_module);
            _file.Dispose(); _child.Dispose(); _root.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    internal static LocalEditorialNativeIdentity ReadIdentity(IEnumerable<AssemblyMetadataAttribute> metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var fields = metadata.ToArray();
        const string hashKey = "LocalEditorialNativeSha256", sizeKey = "LocalEditorialNativeByteCount";
        var hashes = fields.Where(m => string.Equals(m.Key, hashKey, StringComparison.OrdinalIgnoreCase)).ToArray();
        var sizes = fields.Where(m => string.Equals(m.Key, sizeKey, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (hashes.Length != 1 || sizes.Length != 1 || hashes[0].Key != hashKey || sizes[0].Key != sizeKey ||
            !VisualReviewObservation.IsSha(hashes[0].Value) ||
            !long.TryParse(sizes[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long size) ||
            size is <= 0 or > MaxDllBytes || sizes[0].Value != size.ToString(CultureInfo.InvariantCulture))
            throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_IDENTITY_REQUIRED");
        return new LocalEditorialNativeIdentity(hashes[0].Value!, size);
    }

    private static PinnedModule LoadExactModule()
    {
        var assembly = typeof(LocalEditorialPlaybackNative).Assembly;
        var exe = Environment.ProcessPath;
        if (IntPtr.Size != 8 || Assembly.GetEntryAssembly() != assembly || exe is null ||
            Path.GetFileName(exe) != "Picotoo Pet AI.exe")
            throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_FORMAL_ENTRY_REQUIRED");
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(exe)), directory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_APP_DIRECTORY_MISMATCH");
        var identity = ReadIdentity(assembly.GetCustomAttributes<AssemblyMetadataAttribute>());
        var root = new LocalEditorialDirectoryChain(directory);
        LocalEditorialDirectoryChain? child = null;
        LocalEditorialPinnedFile? pin = null;
        IntPtr module = IntPtr.Zero;
        try
        {
            child = new LocalEditorialDirectoryChain(Path.Combine(directory, NativeFolder));
            string expectedChild = Path.Combine(root.Last.FinalPath, NativeFolder);
            if (!child.HasAncestor(root.Last) || child.Last.FinalPath != expectedChild)
                throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_DIRECTORY_MISMATCH");
            string leaf = Path.Combine(expectedChild, NativeFile);
            pin = new LocalEditorialPinnedFile(leaf, child);
            if (pin.Identity.FinalPath != leaf || pin.Identity.Length != identity.ByteCount ||
                pin.Stream.Length != identity.ByteCount)
                throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_FILE_MISMATCH");
            RequireOnlyLeaf(expectedChild, leaf);
            var actual = Convert.ToHexStringLower(SHA256.HashData(pin.Stream));
            pin.Recheck(); child.Recheck(); root.Recheck();
            if (actual != identity.Sha256)
                throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_HASH_MISMATCH");
            // The exact kernel-normalized absolute leaf is already pinned read-only/no-follow.
            // Dependencies may be loaded ONLY from System32; neither current directory nor PATH.
            module = LoadLibraryExW(leaf, IntPtr.Zero, 0x00000800);
            if (module == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "LOCAL_EDITORIAL_NATIVE_LOAD_FAILED");
            var path = new char[32768];
            uint count = GetModuleFileNameW(module, path, (uint)path.Length);
            if (count == 0 || count >= path.Length)
                throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_MODULE_UNVERIFIED");
            string loadedPath = new(path, 0, (int)count);
            if (loadedPath.StartsWith(@"\\?\", StringComparison.Ordinal)) loadedPath = loadedPath[4..];
            if (loadedPath != leaf)
                throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_MODULE_MISMATCH");
            root.Recheck(); child.Recheck(); pin.Recheck(); RequireOnlyLeaf(expectedChild, leaf);
            return new PinnedModule(root, child, pin, module);
        }
        catch
        {
            // No native operation has been entered before successfully returning this object.
            if (module != IntPtr.Zero) NativeLibrary.Free(module);
            pin?.Dispose(); child?.Dispose(); root.Dispose();
            throw;
        }
    }

    private static void RequireOnlyLeaf(string directory, string expected)
    {
        using var entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
        if (!entries.MoveNext() || entries.Current != expected || entries.MoveNext())
            throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_UNEXPECTED_PAYLOAD");
    }

    private static void Check(int hr)
    {
        if (hr != 0) throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_OPERATION_FAILED");
    }

    public void Run(LocalEditorialPlaybackSnapshot snapshot, LocalEditorialPlaybackControl control,
        Action<LocalEditorialPlaybackFrame> present, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(present);
        ct.ThrowIfCancellationRequested();
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.MTA ||
            Marshal.SizeOf<LocalEditorialNativeFacts>() != 40 || Marshal.SizeOf<LocalEditorialNativeTickResult>() != 80)
            throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_ABI_UNVERIFIED");
        var facts = snapshot.Facts;
        int stride = checked(facts.Width * 4);
        int capacity = checked(stride * facts.Height);
        if (capacity is <= 0 or > MaxFrameBytes || facts.AudioSampleRate is not (44100 or 48000) ||
            facts.AudioChannels is not (1 or 2))
            throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_FRAME_BOUNDS");
        var nativeFacts = new LocalEditorialNativeFacts
        {
            Size = 40, Version = 1, Bytes = (ulong)snapshot.ByteCount, Duration100ns = facts.Duration.Ticks,
            Width = (uint)facts.Width, Height = (uint)facts.Height,
            Rate = (uint)facts.AudioSampleRate, Channels = (uint)facts.AudioChannels
        };
        var module = Module.Value;
        module.Recheck();
        ct.ThrowIfCancellationRequested();
        using var adapter = new LocalEditorialSnapshotComBridge(snapshot);
        IntPtr input = IntPtr.Zero, session = IntPtr.Zero;
        GCHandle output = default;
        int closeHr = 0;
        // One bounded BGRA output buffer only. Native writes during synchronous Tick; WPF
        // consumes before present returns, then the same buffer is reused. Input remains private.
        var pixels = new byte[capacity];
        try
        {
            input = adapter.GetIStreamInterface();
            output = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            ct.ThrowIfCancellationRequested();
            module.MarkEntered();
            Check(module.Open(input, ref nativeFacts, out session));
            if (session == IntPtr.Zero) throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_SESSION_ABSENT");

            bool paused = false, muted = true;
            long lastFrame = -1, lastClock = -1;
            ulong lastAudio = 0, lastDevice = 0, deviceFrequency = 0;
            bool hadClock = false;
            var progress = Stopwatch.StartNew();
            while (!ct.IsCancellationRequested)
            {
                bool wantPaused = control.Paused, wantMuted = control.Muted;
                if (wantPaused != paused) { Check(module.SetPaused(session, wantPaused ? 1 : 0)); paused = wantPaused; progress.Restart(); }
                if (wantMuted != muted) { Check(module.SetMuted(session, wantMuted ? 1 : 0)); muted = wantMuted; }
                ct.ThrowIfCancellationRequested();
                var tick = new LocalEditorialNativeTickResult { Size = 80, Version = 1 };
                Check(module.Tick(session, output.AddrOfPinnedObject(), (uint)capacity, ref tick));
                if (tick.Size != 80 || tick.Version != 1 || tick.Status != 0 || (tick.Flags & ~KnownFlags) != 0 ||
                    tick.Duration100ns != facts.Duration.Ticks || ((tick.Flags & Paused) != 0) != paused ||
                    ((tick.Flags & Muted) != 0) != muted)
                    throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_TICK_MISMATCH");
                bool clockValid = (tick.Flags & AudioClockValid) != 0;
                if (clockValid ? tick.ClockPts100ns < 0 || tick.DeviceClockFrequency == 0 ||
                    tick.ClockPts100ns > facts.Duration.Ticks + 2 * TimeSpan.TicksPerSecond : tick.ClockPts100ns != -1)
                    throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_CLOCK_MISMATCH");
                if (tick.AudioSubmittedFrames < lastAudio ||
                    tick.AudioSubmittedFrames > (decimal)facts.Duration.Ticks * facts.AudioSampleRate / TimeSpan.TicksPerSecond +
                        2L * facts.AudioSampleRate || (paused && tick.AudioSubmittedFrames != lastAudio))
                    throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_AUDIO_REGRESSION");
                if (clockValid && hadClock && (tick.ClockPts100ns < lastClock ||
                    tick.DeviceClockPosition < lastDevice || tick.DeviceClockFrequency != deviceFrequency))
                    throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_CLOCK_REGRESSION");
                if (tick.ClockPts100ns > lastClock || tick.AudioSubmittedFrames > lastAudio) progress.Restart();
                lastAudio = tick.AudioSubmittedFrames;
                if (clockValid)
                {
                    hadClock = true;
                    lastClock = tick.ClockPts100ns;
                    lastDevice = tick.DeviceClockPosition;
                    deviceFrequency = tick.DeviceClockFrequency;
                }
                if ((tick.Flags & FrameReady) != 0)
                {
                    if (paused || !clockValid || tick.FramePts100ns > tick.ClockPts100ns || tick.Width != facts.Width || tick.Height != facts.Height || tick.Stride != stride ||
                        tick.BytesWritten != capacity || tick.FramePts100ns <= lastFrame ||
                        tick.FramePts100ns < 0 || tick.FramePts100ns > facts.Duration.Ticks)
                        throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_FRAME_MISMATCH");
                    lastFrame = tick.FramePts100ns;
                    progress.Restart();
                    if (!ct.IsCancellationRequested)
                        present(new LocalEditorialPlaybackFrame(facts.Width, facts.Height, stride, lastFrame, pixels));
                }
                else if (tick.BytesWritten != 0 || tick.FramePts100ns != -1)
                    throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_UNEXPECTED_FRAME");
                if ((tick.Flags & Ended) != 0) break;
                if (!paused && progress.Elapsed > TimeSpan.FromSeconds(15))
                    throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_NO_PROGRESS");
                if (ct.WaitHandle.WaitOne(8)) break;
            }
            ct.ThrowIfCancellationRequested();
        }
        finally
        {
            // Same owner MTA. Valid-session Close retires normal media/device/COM references even
            // if teardown reports failure; module itself remains process-pinned for any exceptional
            // pre-device resolver lease. Caller releases its one CCW ref only after native return.
            if (session != IntPtr.Zero) closeHr = module.Close(session);
            if (output.IsAllocated) output.Free();
            CryptographicOperations.ZeroMemory(pixels);
            if (input != IntPtr.Zero) _ = Marshal.Release(input);
            Check(closeHr);
        }
    }

#pragma warning disable SYSLIB1054
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string name, IntPtr reserved, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetModuleFileNameW(IntPtr module, [Out] char[] name, uint size);
#pragma warning restore SYSLIB1054
}
