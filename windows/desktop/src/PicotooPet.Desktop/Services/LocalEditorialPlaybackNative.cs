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
        Action<LocalEditorialPlaybackFrame> present, Action<LocalEditorialPlaybackProgress> report, CancellationToken ct);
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
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FailureFn(IntPtr session, ref LocalEditorialNativeFailureSnapshot snapshot);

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
            GetFailure = Marshal.GetDelegateForFunctionPointer<FailureFn>(NativeLibrary.GetExport(module, "R7GetFailureSnapshot"));
        }

        internal OpenFn Open { get; }
        internal TickFn Tick { get; }
        internal SetFn SetPaused { get; }
        internal SetFn SetMuted { get; }
        internal CloseFn Close { get; }
        internal FailureFn GetFailure { get; }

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

    private sealed class NativeResultFailure(int status) : Exception("LOCAL_EDITORIAL_NATIVE_OPERATION_FAILED")
    {
        internal int Status { get; } = status;
    }

    private static void Check(int hr)
    {
        if (hr != 0) throw new NativeResultFailure(hr);
    }

    private static bool Recoverable(Exception error) =>
        error is not OutOfMemoryException and not StackOverflowException;

    internal static bool IsFailureSnapshotValid(LocalEditorialNativeFailureSnapshot value, int expectedStatus) =>
        value.Size == 224 && value.Version == 1 && value.Stage is >= 1 and <= 29 &&
        value.Status == unchecked((uint)expectedStatus) && (value.Flags & ~32767u) == 0 &&
        value.AudioStage <= 10 && value.VideoStage <= 10;

    public void Run(LocalEditorialPlaybackSnapshot snapshot, LocalEditorialPlaybackControl control,
        Action<LocalEditorialPlaybackFrame> present, Action<LocalEditorialPlaybackProgress> report, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(present);
        ArgumentNullException.ThrowIfNull(report);
        var stage = LocalEditorialPlaybackFailureStage.NativeAbi;
        LocalEditorialPlaybackFailure? failure = null;
        LocalEditorialPlaybackProgress? lastProgress = null, lastReported = null;
        LocalEditorialNativeTickResult? returnedTick = null;
        LocalEditorialNativeFailureSnapshot? nativeFailure = null;
        int? queryHr = null, closeHr = null, cleanupHr = null;
        bool closeReturned = false, opened = false, nativeFailed = false, cancelled = false;
        PinnedModule? module = null;
        LocalEditorialSnapshotComBridge? adapter = null;
        byte[]? pixels = null;
        IntPtr input = IntPtr.Zero, session = IntPtr.Zero;
        GCHandle output = default;

        void Cleanup(Action action)
        {
            try { action(); }
            catch (Exception error) when (Recoverable(error))
            {
                cleanupHr ??= error.HResult;
                failure ??= new LocalEditorialPlaybackFailure(LocalEditorialPlaybackFailureStage.Cleanup,
                    error.HResult, lastProgress, returnedTick);
            }
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.MTA ||
                Marshal.SizeOf<LocalEditorialNativeFacts>() != 40 || Marshal.SizeOf<LocalEditorialNativeTickResult>() != 80 ||
                Marshal.SizeOf<LocalEditorialNativeFailureSnapshot>() != 224)
                throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_ABI_UNVERIFIED");
            stage = LocalEditorialPlaybackFailureStage.FrameBounds;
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
            stage = LocalEditorialPlaybackFailureStage.NativeLoad;
            module = Module.Value;
            module.Recheck();
            ct.ThrowIfCancellationRequested();
            stage = LocalEditorialPlaybackFailureStage.ReadOnlyAdapter;
            adapter = new LocalEditorialSnapshotComBridge(snapshot);
            pixels = new byte[capacity];
            input = adapter.GetIStreamInterface();
            output = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            ct.ThrowIfCancellationRequested();
            stage = LocalEditorialPlaybackFailureStage.NativeOpen;
            module.MarkEntered();
            Check(module.Open(input, ref nativeFacts, out session));
            if (session == IntPtr.Zero) throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_SESSION_ABSENT");
            opened = true;

            bool paused = false, muted = true;
            long lastFrame = -1, lastClock = -1;
            ulong lastAudio = 0, lastDevice = 0, deviceFrequency = 0;
            bool hadClock = false;
            var progress = Stopwatch.StartNew();
            var displayThrottle = Stopwatch.StartNew();
            while (!ct.IsCancellationRequested)
            {
                returnedTick = null;
                bool wantPaused = control.Paused, wantMuted = control.Muted;
                if (wantPaused != paused)
                {
                    stage = LocalEditorialPlaybackFailureStage.NativeSetPaused;
                    Check(module.SetPaused(session, wantPaused ? 1 : 0)); paused = wantPaused; progress.Restart();
                }
                if (wantMuted != muted)
                {
                    stage = LocalEditorialPlaybackFailureStage.NativeSetMuted;
                    Check(module.SetMuted(session, wantMuted ? 1 : 0)); muted = wantMuted;
                }
                ct.ThrowIfCancellationRequested();
                stage = LocalEditorialPlaybackFailureStage.NativeTick;
                var tick = new LocalEditorialNativeTickResult { Size = 80, Version = 1 };
                int tickHr = module.Tick(session, output.AddrOfPinnedObject(), (uint)capacity, ref tick);
                returnedTick = tick;
                Check(tickHr);
                stage = LocalEditorialPlaybackFailureStage.TickContract;
                if (tick.Size != 80 || tick.Version != 1 || tick.Status != 0 || (tick.Flags & ~KnownFlags) != 0 ||
                    tick.Duration100ns != facts.Duration.Ticks || ((tick.Flags & Paused) != 0) != paused ||
                    ((tick.Flags & Muted) != 0) != muted)
                    throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_TICK_MISMATCH");
                stage = LocalEditorialPlaybackFailureStage.ClockContract;
                bool clockValid = (tick.Flags & AudioClockValid) != 0;
                if (clockValid ? tick.ClockPts100ns < 0 || tick.DeviceClockFrequency == 0 ||
                    tick.ClockPts100ns > facts.Duration.Ticks + 2 * TimeSpan.TicksPerSecond : tick.ClockPts100ns != -1)
                    throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_CLOCK_MISMATCH");
                stage = LocalEditorialPlaybackFailureStage.AudioContract;
                if (tick.AudioSubmittedFrames < lastAudio ||
                    tick.AudioSubmittedFrames > (decimal)facts.Duration.Ticks * facts.AudioSampleRate / TimeSpan.TicksPerSecond +
                        2L * facts.AudioSampleRate || (paused && tick.AudioSubmittedFrames != lastAudio))
                    throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_AUDIO_REGRESSION");
                stage = LocalEditorialPlaybackFailureStage.ClockRegression;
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
                bool frameReady = (tick.Flags & FrameReady) != 0;
                if (frameReady)
                {
                    stage = LocalEditorialPlaybackFailureStage.FrameContract;
                    if (paused || !clockValid || tick.FramePts100ns > tick.ClockPts100ns || tick.Width != facts.Width || tick.Height != facts.Height || tick.Stride != stride ||
                        tick.BytesWritten != capacity || tick.FramePts100ns <= lastFrame ||
                        tick.FramePts100ns < 0 || tick.FramePts100ns > facts.Duration.Ticks)
                        throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_FRAME_MISMATCH");
                    lastFrame = tick.FramePts100ns;
                    progress.Restart();
                }
                else if (tick.BytesWritten != 0 || tick.FramePts100ns != -1)
                {
                    stage = LocalEditorialPlaybackFailureStage.UnexpectedFrame;
                    throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_UNEXPECTED_FRAME");
                }
                stage = LocalEditorialPlaybackFailureStage.EndContract;
                bool ended = (tick.Flags & Ended) != 0;
                if (ended && (!clockValid || lastFrame < 0 || lastAudio == 0))
                    throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_END_UNVERIFIED");
                var accepted = new LocalEditorialPlaybackProgress(tick.ClockPts100ns, lastClock, facts.Duration.Ticks,
                    lastFrame, lastAudio, lastDevice, deviceFrequency, paused, muted, ended);
                lastProgress = accepted;
                if (frameReady && !ct.IsCancellationRequested)
                {
                    stage = LocalEditorialPlaybackFailureStage.ManagedPresentation;
                    present(new LocalEditorialPlaybackFrame(facts.Width, facts.Height, stride, lastFrame, pixels));
                }
                // Actual flags/clock only. Throttle ordinary display updates, not validation,
                // frame presentation or meaningful state acknowledgements.
                if (!ct.IsCancellationRequested && (lastReported is not { } prior ||
                    prior.Paused != accepted.Paused || prior.Muted != accepted.Muted ||
                    prior.ClockValid != accepted.ClockValid || (prior.LastFramePts100ns < 0 && accepted.LastFramePts100ns >= 0) ||
                    accepted.Ended || displayThrottle.ElapsedMilliseconds >= 250))
                {
                    stage = LocalEditorialPlaybackFailureStage.ManagedProgress;
                    report(accepted);
                    lastReported = accepted;
                    displayThrottle.Restart();
                }
                if (accepted.Ended) break;
                stage = LocalEditorialPlaybackFailureStage.NoProgress;
                if (!paused && progress.Elapsed > TimeSpan.FromSeconds(15))
                    throw new InvalidDataException("LOCAL_EDITORIAL_NATIVE_NO_PROGRESS");
                if (ct.WaitHandle.WaitOne(8)) break;
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { cancelled = true; }
        catch (Exception error) when (Recoverable(error))
        {
            nativeFailed = error is NativeResultFailure;
            int hr = error is NativeResultFailure result ? result.Status : error.HResult;
            failure = new LocalEditorialPlaybackFailure(stage, hr, lastProgress, returnedTick);
        }
        finally
        {
            // The failure cache belongs only to the current opened native token on this MTA.
            // It must be read BEFORE Close retires the handle, and only for failed native calls.
            if (module is { } loaded && session != IntPtr.Zero)
            {
                if (opened && nativeFailed && failure is { } primary &&
                    stage is LocalEditorialPlaybackFailureStage.NativeTick or LocalEditorialPlaybackFailureStage.NativeSetPaused
                        or LocalEditorialPlaybackFailureStage.NativeSetMuted)
                {
                    try
                    {
                        var cached = new LocalEditorialNativeFailureSnapshot { Size = 224, Version = 1 };
                        queryHr = loaded.GetFailure(session, ref cached);
                        if (queryHr == 0 && IsFailureSnapshotValid(cached, primary.HResult)) nativeFailure = cached;
                    }
                    catch (Exception error) when (Recoverable(error)) { queryHr = error.HResult; }
                }
                try { closeHr = loaded.Close(session); closeReturned = true; }
                catch (Exception error) when (Recoverable(error)) { closeHr = error.HResult; }
                if (closeHr is { } result && result != 0)
                    failure ??= new LocalEditorialPlaybackFailure(LocalEditorialPlaybackFailureStage.NativeClose,
                        result, lastProgress, returnedTick);
            }
            // Valid owner Close retires the native token even if its cleanup HRESULT fails. Preserve
            // the first exception independently of every later cleanup; never mask it in finally.
            if (output.IsAllocated) Cleanup(() => output.Free());
            if (pixels is { } outputPixels) Cleanup(() => CryptographicOperations.ZeroMemory(outputPixels));
            if (input != IntPtr.Zero) Cleanup(() => _ = Marshal.Release(input));
            if (adapter is not null) Cleanup(adapter.Dispose);
        }
        if (failure is { } first)
            throw new LocalEditorialPlaybackDiagnosticException(first with
            {
                Native = nativeFailure, NativeQueryHResult = queryHr, CloseHResult = closeHr,
                CloseReturned = closeReturned, CleanupHResult = cleanupHr
            });
        if (cancelled) throw new OperationCanceledException(ct);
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
