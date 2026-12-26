using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace PicotooPet.Desktop.Core.OwnerReview;

// Separate synthetic evidence contracts, NOT constructible authority. A future
// independently reviewed Windows Core supervisor must establish this expected
// pin from its exact protected launch/profile/package, not HTTP health, caller
// fields, a matching Python image by itself, or an observed PID.
internal sealed record LocalCoreLaunchPin(
    int ServerPid,
    long CreationFileTime,
    int Port,
    string OwnerSid,
    string InstanceSha256,
    string ProfileSha256,
    string CorePackageSha256,
    string ExecutableSha256,
    string LaunchCommandSha256,
    string ExecutableIdentitySha256);

// A future collector must retain the actual process handle and independently
// prove exact launch identity, token SID, creation time and held ordinary image.
internal sealed record LocalCoreHeldProcessEvidence(
    ulong ProcessHandle,
    bool HandleLive,
    bool OrdinaryImagePinned,
    LocalCoreLaunchPin ObservedLaunch);

// Both observations must refer to the same held, connected Socket object. The
// handle value and endpoints are evidence checks, not a way to look up/reopen it.
internal sealed record LocalCoreSocketEvidence(
    ulong SocketHandle,
    int ClientPid,
    string OwnerSid,
    bool Connected,
    AddressFamily AddressFamily,
    SocketType SocketType,
    ProtocolType ProtocolType,
    IPAddress LocalAddress,
    int LocalPort,
    IPAddress RemoteAddress,
    int RemotePort);

internal sealed record LocalCoreTcpRow(
    IPAddress Local,
    int LocalPort,
    IPAddress Remote,
    int RemotePort,
    uint State,
    int OwnerPid);

internal sealed record LocalCorePeerEvidence(
    LocalCoreSocketEvidence SocketBefore,
    LocalCoreHeldProcessEvidence ServerBefore,
    bool Ipv4Complete,
    bool Ipv6Complete,
    IReadOnlyList<LocalCoreTcpRow> Rows,
    LocalCoreSocketEvidence SocketAfter,
    LocalCoreHeldProcessEvidence ServerAfter);

/// <summary>
/// Inactive pure structural evidence policy. A true/successful synthetic check
/// cannot open a connection, read a credential or grant owner authority. No
/// trusted launch supervisor/native adapter exists in this component. The
/// existing renderer TCP table reader/guard is deliberately unchanged.
/// </summary>
internal static class WindowsLocalCorePeerProof
{
    private const uint Listen = 2;
    private const uint Established = 5;
    private const int MaximumRows = 500_000; // bounded IPv4+IPv6 combined existing table contract
    private const string Unverified = "OWNER_REVIEW_LOCAL_CORE_PEER_UNVERIFIED";

    // Explicit unavailable boundary: no PID/health-only fallback, no production
    // transport constructor and no change to LoopbackOnly or SSH activation.
    internal static void RequireTrustedLaunchAdapter() =>
        throw new InvalidDataException("OWNER_REVIEW_LOCAL_CORE_TRUSTED_LAUNCH_UNAVAILABLE");

    internal static void RequireEvidence(LocalCoreLaunchPin expected, LocalCorePeerEvidence evidence)
    {
        if (!ValidLaunchPin(expected) || evidence is null ||
            !ValidHeldServer(expected, evidence.ServerBefore) ||
            !ValidHeldServer(expected, evidence.ServerAfter) ||
            evidence.ServerBefore != evidence.ServerAfter ||
            !ValidSocket(expected, evidence.SocketBefore) ||
            !ValidSocket(expected, evidence.SocketAfter) ||
            evidence.SocketBefore != evidence.SocketAfter ||
            !evidence.Ipv4Complete || !evidence.Ipv6Complete ||
            evidence.Rows is null)
        {
            throw Invalid();
        }

        var socket = evidence.SocketBefore;
        var rows = evidence.Rows;
        var count = rows.Count;
        if (count is < 3 or > MaximumRows)
            throw Invalid();

        var listenerCount = 0;
        var clientCount = 0;
        var serverCount = 0;
        for (var i = 0; i < count; i++)
        {
            var row = rows[i];
            // A complete table containing malformed rows or an IPv4-mapped
            // IPv6 spelling of either exact tuple is ambiguous, never ignored.
            if (!ValidRow(row) || MappedAlias(row, socket))
                throw Invalid();

            // A second listener (even IPv6/wildcard) on the fixed port is not
            // an alternate acceptable endpoint. Unrelated ports are not logged.
            if (row.State == Listen && row.LocalPort == expected.Port)
            {
                listenerCount++;
                if (row.OwnerPid != expected.ServerPid ||
                    !ExactLoopback(row.Local) ||
                    !IPAddress.Any.Equals(row.Remote) ||
                    row.RemotePort != 0)
                    throw Invalid();
            }

            if (ExactTuple(row, socket.LocalAddress, socket.LocalPort,
                           socket.RemoteAddress, socket.RemotePort))
            {
                clientCount++;
                if (row.State != Established || row.OwnerPid != socket.ClientPid)
                    throw Invalid();
            }

            if (ExactTuple(row, socket.RemoteAddress, socket.RemotePort,
                           socket.LocalAddress, socket.LocalPort))
            {
                serverCount++;
                if (row.State != Established || row.OwnerPid != expected.ServerPid)
                    throw Invalid();
            }
        }

        if (rows.Count != count || listenerCount != 1 || clientCount != 1 || serverCount != 1)
            throw Invalid();

        // A future typed transport must pre-connect and run the real proof
        // BEFORE any bearer store read/request creation, then consume that exact
        // socket once (HTTP/1.1 exact, no pooling, DNS, proxy, redirect, fallback
        // or alternate connection). This evaluator neither performs nor enables it.
    }

    private static bool ValidRow(LocalCoreTcpRow row) =>
        row is not null && row.State is >= 1 and <= 12 &&
        row.OwnerPid >= 0 && row.LocalPort is >= 0 and <= 65535 &&
        row.RemotePort is >= 0 and <= 65535 &&
        row.Local is not null && row.Remote is not null &&
        row.Local.AddressFamily == row.Remote.AddressFamily &&
        row.Local.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6;

    private static bool MappedAlias(LocalCoreTcpRow row, LocalCoreSocketEvidence socket)
    {
        if (!row.Local.IsIPv4MappedToIPv6 || !row.Remote.IsIPv4MappedToIPv6)
            return false;
        var local = row.Local.MapToIPv4();
        var remote = row.Remote.MapToIPv4();
        return (local.Equals(socket.LocalAddress) && remote.Equals(socket.RemoteAddress) &&
                row.LocalPort == socket.LocalPort && row.RemotePort == socket.RemotePort) ||
               (local.Equals(socket.RemoteAddress) && remote.Equals(socket.LocalAddress) &&
                row.LocalPort == socket.RemotePort && row.RemotePort == socket.LocalPort);
    }

    private static bool ExactTuple(LocalCoreTcpRow row, IPAddress local, int localPort,
        IPAddress remote, int remotePort) =>
        local.Equals(row.Local) && remote.Equals(row.Remote) &&
        row.LocalPort == localPort && row.RemotePort == remotePort;

    private static bool ExactLoopback(IPAddress? address) =>
        address?.AddressFamily == AddressFamily.InterNetwork && IPAddress.Loopback.Equals(address);

    private static bool ValidHeldServer(LocalCoreLaunchPin expected, LocalCoreHeldProcessEvidence? seen) =>
        seen is not null && ValidHandle(seen.ProcessHandle) && seen.HandleLive &&
        seen.OrdinaryImagePinned && seen.ObservedLaunch == expected;

    private static bool ValidSocket(LocalCoreLaunchPin expected, LocalCoreSocketEvidence? socket) =>
        socket is not null && ValidHandle(socket.SocketHandle) && socket.Connected &&
        socket.ClientPid > 0 && socket.ClientPid != expected.ServerPid &&
        string.Equals(socket.OwnerSid, expected.OwnerSid, StringComparison.Ordinal) &&
        socket.AddressFamily == AddressFamily.InterNetwork &&
        socket.SocketType == SocketType.Stream && socket.ProtocolType == ProtocolType.Tcp &&
        ExactLoopback(socket.LocalAddress) && ExactLoopback(socket.RemoteAddress) &&
        socket.LocalPort is > 0 and <= 65535 && socket.LocalPort != expected.Port &&
        socket.RemotePort == expected.Port;

    private static bool ValidHandle(ulong handle) => handle > 0 && handle < ulong.MaxValue;

    private static bool ValidLaunchPin(LocalCoreLaunchPin? pin) =>
        pin is not null && pin.ServerPid > 0 && pin.CreationFileTime > 0 &&
        pin.Port is > 0 and <= 65535 && ValidUserSid(pin.OwnerSid) &&
        ValidDigest(pin.InstanceSha256) && ValidDigest(pin.ProfileSha256) &&
        ValidDigest(pin.CorePackageSha256) && ValidDigest(pin.ExecutableSha256) &&
        ValidDigest(pin.LaunchCommandSha256) && ValidDigest(pin.ExecutableIdentitySha256);

    private static bool ValidDigest(string? value)
    {
        if (value is null || value.Length != 64)
            return false;
        var nonzero = false;
        foreach (var ch in value)
        {
            if (ch is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                return false;
            nonzero |= ch != '0';
        }
        return nonzero;
    }

    private static bool ValidUserSid(string? value)
    {
        if (value is null || value.Length > 184 ||
            !value.StartsWith("S-1-", StringComparison.Ordinal) ||
            value is "S-1-5-18" or "S-1-5-19" or "S-1-5-20" or "S-1-5-32-544")
            return false;
        var parts = value.Split('-');
        if (parts.Length is < 4 or > 18)
            return false;
        for (var i = 2; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0 || part.Length > 15 || (part.Length > 1 && part[0] == '0') ||
                !part.All(char.IsAsciiDigit) ||
                !ulong.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                (i == 2 ? number >= (1ul << 48) : number > uint.MaxValue))
                return false;
        }
        return true;
    }

    private static InvalidDataException Invalid() => new(Unverified);
}
