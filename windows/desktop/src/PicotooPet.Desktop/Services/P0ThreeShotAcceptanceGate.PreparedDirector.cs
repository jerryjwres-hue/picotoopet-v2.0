using PicotooPet.Desktop.Services.ProductionReference;

namespace PicotooPet.Desktop.Services;

internal static partial class P0ThreeShotAcceptanceGate
{
    // Even an expired or recognizable-invalid prepared policy must not send old GPU work.
    internal static bool HasPreparedDirectorReservation(string? path = null) =>
        ReadAt(path ?? DefaultPath).Mode is Mode.ScopedPreparedDirector or Mode.PreparedDirectorHeld;

    // Retains the actual existing permit, armed marker, immutable activation receipt and exact
    // selected bytes. No implicit arm/write or use of the old Wan/LTX or research permit.
    internal static Task<PreparedDirectorPinnedLocalSelection> OpenPreparedDirectorSelectionAtPathAsync(
        string path,string manifestPath,byte[] exactExpectedGrant,Func<long> utcNowUnixMs,CancellationToken ct)
        =>PreparedDirectorPinnedLocalSelection.OpenAsync(path,manifestPath,exactExpectedGrant,utcNowUnixMs,ct);
}