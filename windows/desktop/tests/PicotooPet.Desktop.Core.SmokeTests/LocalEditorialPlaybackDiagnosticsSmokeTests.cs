using System.Runtime.InteropServices;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.ViewModels;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Exact structural diagnostic gate only. No native library load, device, media or private selection.
internal static class LocalEditorialPlaybackDiagnosticsSmokeTests
{
    internal static void Run()
    {
        var snapshot = typeof(LocalEditorialReviewViewModel).Assembly.GetType(
            "PicotooPet.Desktop.Services.LocalEditorialNativeFailureSnapshot")
            ?? throw new InvalidOperationException("LOCAL_EDITORIAL_PLAYBACK_DIAGNOSTICS_RED: failure snapshot absent");
        SmokeAssert.Equal(224, Marshal.SizeOf(snapshot), "Exact native failure snapshot ABI size");
        SmokeAssert.Equal(8, Marshal.OffsetOf(snapshot, "Stage").ToInt32(), "Exact stage offset");
        SmokeAssert.Equal(12, Marshal.OffsetOf(snapshot, "Status").ToInt32(), "Exact HRESULT offset");
        SmokeAssert.Equal(80, Marshal.OffsetOf(snapshot, "PaddingFrames").ToInt32(), "Exact padding offset");
        SmokeAssert.Equal(96, Marshal.OffsetOf(snapshot, "PcmFirstPts").ToInt32(), "Exact timing offset");
        SmokeAssert.Equal(152, Marshal.OffsetOf(snapshot, "ClockPts").ToInt32(), "Exact clock offset");
        SmokeAssert.Equal(176, Marshal.OffsetOf(snapshot, "DecodedPcm").ToInt32(), "Exact count offset");
        SmokeAssert.Equal(216, Marshal.OffsetOf(snapshot, "DeviceFrequency").ToInt32(), "Exact frequency offset");
        CheckFailureAndProgressFormatting();
    }

    internal static LocalEditorialPlaybackFailure ExampleFailure()
    {
        const int primary = unchecked((int)0x80040702);
        const int cleanup = unchecked((int)0x80004005);
        var progress = new LocalEditorialPlaybackProgress(1_250_000, 1_250_000, 10_000_000, 833_333,
            6000, 6000, 48000, false, true, false);
        var native = new LocalEditorialNativeFailureSnapshot
        {
            Size = 224, Version = 1, Stage = 26, Status = unchecked((uint)primary), Flags = 512 | 256,
            ExpectedVideoFrames = 24, DecodedVideoFrames = 23, ReturnedVideoFrames = 22,
            DecodedPcm = 48128, SkippedPcm = 1024, MaxPcm = 48000, SubmittedPcm = 47000,
            PaddingFrames = 384, DeviceCapacity = 2048, ClockPts = 9_500_000, LastVideoPts = 9_166_667,
            LastCompressedVideoPts = 10_000_000, LastPcmPts = 9_460_000, LastPcmDuration = 80_000,
            RawClockTicks = 9_500_000, DevicePosition = 45600, DeviceFrequency = 48000, Duration = 10_000_000
        };
        SmokeAssert.True(LocalEditorialPlaybackNative.IsFailureSnapshotValid(native, primary), "Exact cached owner failure identity");
        SmokeAssert.True(!LocalEditorialPlaybackNative.IsFailureSnapshotValid(native, cleanup), "Reject contradictory cached HRESULT");
        var malformed = native; malformed.Version = 2;
        SmokeAssert.True(!LocalEditorialPlaybackNative.IsFailureSnapshotValid(malformed, primary), "Reject wrong snapshot version");
        malformed = native; malformed.Stage = 99;
        SmokeAssert.True(!LocalEditorialPlaybackNative.IsFailureSnapshotValid(malformed, primary), "Reject unknown diagnostic stage");
        var first = new LocalEditorialPlaybackFailure(LocalEditorialPlaybackFailureStage.NativeTick, primary, progress);
        var closed = first with { Native = native, NativeQueryHResult = 0, CloseHResult = cleanup, CloseReturned = true };
        SmokeAssert.Equal(primary, closed.HResult, "A failed Close must not replace primary operation HRESULT");
        SmokeAssert.Equal(LocalEditorialPlaybackFailureStage.NativeTick, closed.Stage, "Primary stage survives Close");
        return closed;
    }

    private static void CheckFailureAndProgressFormatting()
    {
        var failure = ExampleFailure();
        string text = failure.Describe();
        SmokeAssert.True(text.Contains("NativeTick", StringComparison.Ordinal) &&
            text.Contains("0x80040702", StringComparison.Ordinal) &&
            text.Contains("stage 26", StringComparison.Ordinal) &&
            text.Contains("decoded/returned/expected 23/22/24", StringComparison.Ordinal) &&
            text.Contains("padding 384/2048", StringComparison.Ordinal) &&
            text.Contains("Close returned 0x80004005", StringComparison.Ordinal),
            "Actual primary, failure counts/padding and independent close result visible");
        var missing = failure with { Native = null, NativeQueryHResult = unchecked((int)0x80070057), CloseHResult = 0 };
        string incomplete = missing.Describe();
        SmokeAssert.True(incomplete.Contains("0x80040702", StringComparison.Ordinal) &&
            incomplete.Contains("snapshot unavailable", StringComparison.Ordinal) &&
            incomplete.Contains("0x80070057", StringComparison.Ordinal) &&
            incomplete.Contains("Close returned 0x00000000", StringComparison.Ordinal),
            "Unavailable diagnostic snapshot never masks original fault");
        string inconsistent = (missing with { NativeQueryHResult = 0 }).Describe();
        SmokeAssert.True(inconsistent.Contains("0x80040702", StringComparison.Ordinal) &&
            inconsistent.Contains("snapshot rejected", StringComparison.Ordinal),
            "Successful getter with rejected cache is not accepted or a replacement primary");
        var rejected = new LocalEditorialPlaybackFailure(LocalEditorialPlaybackFailureStage.ClockContract,
            unchecked((int)0x80131501), failure.LastProgress,
            new LocalEditorialNativeTickResult { Size = 80, Version = 1, ClockPts100ns = 470000001,
                FramePts100ns = -1, Duration100ns = 450000000, AudioSubmittedFrames = 2160000 },
            CloseHResult: 0, CloseReturned: true).Describe();
        SmokeAssert.True(rejected.Contains("ClockContract", StringComparison.Ordinal) &&
            rejected.Contains("470000001/-1/450000000", StringComparison.Ordinal) &&
            rejected.Contains("Native failure snapshot not applicable", StringComparison.Ordinal) &&
            rejected.Contains("Close returned 0x00000000", StringComparison.Ordinal),
            "Managed validation fault retains the raw returned tick separately from previous accepted progress");
        var pending = new LocalEditorialPlaybackProgress(-1, 1_250_000, 10_000_000, 833_333,
            6000, 6000, 48000, true, true, false);
        string paused = pending.Describe();
        SmokeAssert.True(paused.Contains("Paused (acknowledged)", StringComparison.Ordinal) &&
            paused.Contains("clock unverified", StringComparison.Ordinal) &&
            paused.Contains("last 0.125s", StringComparison.Ordinal),
            "No invented clock when last valid acknowledged position is retained");
    }
}
