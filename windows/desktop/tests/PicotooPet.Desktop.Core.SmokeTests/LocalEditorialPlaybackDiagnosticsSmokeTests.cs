using System.Runtime.InteropServices;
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
    }
}
