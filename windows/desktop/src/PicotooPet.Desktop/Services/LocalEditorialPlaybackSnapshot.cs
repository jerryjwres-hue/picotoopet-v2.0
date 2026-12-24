using System.IO;

namespace PicotooPet.Desktop.Services;

// Bounded, already pinned and hashed bytes, not a filename, URI, mutable array or production authority.
// This result is structural admission; it does not claim native decode, listening or review success.
internal sealed class LocalEditorialPlaybackSnapshot
{
    private readonly byte[] _bytes;

    // Only ReadPlaybackSnapshotAsync supplies its privately owned buffer; no public raw-byte input.
    internal LocalEditorialPlaybackSnapshot(byte[] ownedBytes, LocalEditorialPlaybackFacts facts)
    {
        _bytes = ownedBytes;
        Facts = facts;
    }

    internal LocalEditorialPlaybackFacts Facts { get; }
    internal int ByteCount => _bytes.Length;

    // Independent cursor every time; neither writes nor GetBuffer/TryGetBuffer can expose backing storage.
    // No subsequent file open, resolver or path exists in this object.
    internal Stream OpenReadStream() => new MemoryStream(_bytes, 0, _bytes.Length,
        writable: false, publiclyVisible: false);
}
