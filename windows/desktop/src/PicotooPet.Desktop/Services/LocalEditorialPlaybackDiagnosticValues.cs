using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace PicotooPet.Desktop.Services;

// Numeric, bounded, transient local playback diagnostics only. These are not persisted,
// do not include a path/media/credential, and never grant permission or bypass a gate.
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct LocalEditorialNativeFailureSnapshot
{
    internal uint Size, Version, Stage, Status, Flags, AudioStage, VideoStage, LastAudioReaderFlags,
        LastVideoReaderFlags, AudioReads, AudioInputs, AudioOutputs, VideoReads, VideoInputs, VideoOutputs,
        ExpectedVideoFrames, DecodedVideoFrames, ReturnedVideoFrames, PendingPcmFrames, QueuedVideoFrames,
        PaddingFrames, DeviceCapacity, LastPcmCount, NoClockTicks;
    internal long PcmFirstPts, LastPcmPts, LastPcmDuration, MediaAudioOrigin, RawVideoOrigin, LastVideoPts,
        LastCompressedVideoPts, ClockPts, RawClockTicks, Duration;
    internal ulong DecodedPcm, SkippedPcm, MaxPcm, SubmittedPcm, DevicePosition, DeviceFrequency;
}

internal readonly record struct LocalEditorialPlaybackProgress(long ClockPts100ns, long LastValidClock100ns,
    long Duration100ns, long LastFramePts100ns, ulong PcmSubmittedFrames, ulong DevicePosition, ulong DeviceFrequency,
    bool Paused, bool Muted, bool Ended)
{
    internal bool ClockValid => ClockPts100ns >= 0;

    private static string Seconds(long ticks) => ticks < 0 ? "unavailable" :
        ((decimal)ticks / TimeSpan.TicksPerSecond).ToString("0.000", CultureInfo.InvariantCulture) + "s";

    internal string Describe()
    {
        string state = Ended ? "Ended (acknowledged)" : Paused ? "Paused (acknowledged)" :
            LastFramePts100ns >= 0 ? "Playing (acknowledged)" : "Opening verified local cut";
        string clock = ClockValid ? Seconds(ClockPts100ns) : "clock unverified (last " + Seconds(LastValidClock100ns) + ")";
        return FormattableString.Invariant(
            $"{state}; {clock} / {Seconds(Duration100ns)}; native frame PTS {Seconds(LastFramePts100ns)}; PCM submitted {PcmSubmittedFrames}; {(Muted ? "muted" : "sound on")}.");
    }
}

internal enum LocalEditorialPlaybackFailureStage
{
    SnapshotVerification,
    NativeAbi,
    FrameBounds,
    NativeLoad,
    ReadOnlyAdapter,
    NativeOpen,
    NativeSetPaused,
    NativeSetMuted,
    NativeTick,
    TickContract,
    ClockContract,
    AudioContract,
    ClockRegression,
    FrameContract,
    UnexpectedFrame,
    EndContract,
    ManagedPresentation,
    ManagedProgress,
    NoProgress,
    NativeClose,
    Cleanup,
    Worker,
    MissingEndAcknowledgement
}

internal sealed record LocalEditorialPlaybackFailure(LocalEditorialPlaybackFailureStage Stage, int HResult,
    LocalEditorialPlaybackProgress? LastProgress = null, LocalEditorialNativeTickResult? ReturnedTick = null,
    LocalEditorialNativeFailureSnapshot? Native = null, int? NativeQueryHResult = null,
    int? CloseHResult = null, bool CloseReturned = false, int? CleanupHResult = null)
{
    private static string Hex(int value) => "0x" + unchecked((uint)value).ToString("X8", CultureInfo.InvariantCulture);
    private static string Hex(uint value) => "0x" + value.ToString("X8", CultureInfo.InvariantCulture);

    private static string NativeStageName(uint stage) => stage switch
    {
        1 => "tick boundary", 2 => "mute verification", 3 => "underrun", 4 => "audio decode",
        5 => "PCM shape/origin", 6 => "PCM continuity", 7 => "PCM bound", 8 => "PCM duration",
        9 => "PCM retained edge", 10 => "PCM submit", 11 => "video decode", 12 => "video output shape",
        13 => "video origin", 14 => "video cadence", 15 => "video drain coverage", 16 => "initial start",
        17 => "clock sample", 18 => "clock monotonic", 19 => "paused clock", 20 => "clock beyond submitted",
        21 => "audio coverage", 22 => "video starvation", 23 => "frame lateness", 24 => "terminal stop",
        25 => "terminal bounds", 26 => "terminal exact coverage", 27 => "pause", 28 => "resume", 29 => "set mute",
        _ => "unrecognized"
    };

    internal string Describe()
    {
        var message = new StringBuilder("Local playback failed: ").Append(Stage).Append(" (").Append(Hex(HResult))
            .AppendLine("). No other file was opened.");
        if (LastProgress is { } progress)
            message.Append("Last accepted tick: ").AppendLine(progress.Describe());
        if (ReturnedTick is { } tick)
            message.AppendLine(FormattableString.Invariant(
                $"Returned tick at fault (not an acceptance claim): size/version {tick.Size}/{tick.Version}, status/flags {Hex(tick.Status)}/{Hex(tick.Flags)}, clock/PTS/duration 100ns {tick.ClockPts100ns}/{tick.FramePts100ns}/{tick.Duration100ns}, PCM {tick.AudioSubmittedFrames}, device {tick.DeviceClockPosition}/{tick.DeviceClockFrequency}."));
        if (Native is { } native)
        {
            message.AppendLine(FormattableString.Invariant(
                $"Native stage {native.Stage} {NativeStageName(native.Stage)} ({Hex(native.Status)}); flags {Hex(native.Flags)}; decoder audio/video stages {native.AudioStage}/{native.VideoStage}; reader flags {Hex(native.LastAudioReaderFlags)}/{Hex(native.LastVideoReaderFlags)}."));
            message.AppendLine(FormattableString.Invariant(
                $"Video decoded/returned/expected {native.DecodedVideoFrames}/{native.ReturnedVideoFrames}/{native.ExpectedVideoFrames}, queued {native.QueuedVideoFrames}; PCM decoded/skipped/max/submitted {native.DecodedPcm}/{native.SkippedPcm}/{native.MaxPcm}/{native.SubmittedPcm}, pending {native.PendingPcmFrames}."));
            string padding = (native.Flags & 512) != 0
                ? native.PaddingFrames.ToString(CultureInfo.InvariantCulture) : "unknown";
            message.AppendLine(FormattableString.Invariant(
                $"Device padding {padding}/{native.DeviceCapacity}, position/frequency {native.DevicePosition}/{native.DeviceFrequency}, no-clock ticks {native.NoClockTicks}; clock/raw/duration 100ns {native.ClockPts}/{native.RawClockTicks}/{native.Duration}."));
            message.AppendLine(FormattableString.Invariant(
                $"PTS 100ns audio first/last/duration/origin {native.PcmFirstPts}/{native.LastPcmPts}/{native.LastPcmDuration}/{native.MediaAudioOrigin}; video origin/last/compressed {native.RawVideoOrigin}/{native.LastVideoPts}/{native.LastCompressedVideoPts}; last PCM count {native.LastPcmCount}."));
            message.AppendLine(FormattableString.Invariant(
                $"Audio reads/inputs/outputs {native.AudioReads}/{native.AudioInputs}/{native.AudioOutputs}; video {native.VideoReads}/{native.VideoInputs}/{native.VideoOutputs}."));
        }
        else if (NativeQueryHResult is { } query)
            message.Append(query == 0 ? "Native failure snapshot rejected (query returned " : "Native failure snapshot unavailable (query returned ")
                .Append(Hex(query)).AppendLine(").");
        else
            message.AppendLine("Native failure snapshot not applicable or session not opened.");
        if (CloseHResult is { } close)
            message.Append(CloseReturned ? "Close returned " : "Close call failed with ").Append(Hex(close)).Append('.');
        else
            message.Append("Close not invoked.");
        if (CleanupHResult is { } cleanup)
            message.Append(" Managed cleanup HRESULT ").Append(Hex(cleanup)).Append('.');
        return message.ToString();
    }
}

internal sealed class LocalEditorialPlaybackDiagnosticException : Exception
{
    internal LocalEditorialPlaybackDiagnosticException(LocalEditorialPlaybackFailure failure)
        : base("LOCAL_EDITORIAL_PLAYBACK_DIAGNOSTIC")
    {
        Failure = failure;
        HResult = failure.HResult;
    }

    internal LocalEditorialPlaybackFailure Failure { get; }
}
