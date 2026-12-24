using System.Reflection;
using System.Runtime.InteropServices;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Test the actual callable COM ABI, not direct managed method calls. Input is the already
// admitted dummy structural fixture from the existing receipt tests; never decoded or played.
internal static class SnapshotComStreamTests
{
    private const int Ok = 0, False = 1;
    private const int InvalidFunction = unchecked((int)0x80030001);
    private const int AccessDenied = unchecked((int)0x80030005);
    private const int Reverted = unchecked((int)0x80030102);
    private const int InvalidArg = unchecked((int)0x80070057);
    private const int Pointer = unchecked((int)0x80004003);
    private static readonly Guid SequentialIid = new("0c733a30-2a1c-11ce-ade5-00aa0044773d");
    private static readonly Guid StreamIid = new("0000000c-0000-0000-c000-000000000046");
    private static readonly Guid UnknownIid = new("00000000-0000-0000-c000-000000000046");
    private const int CountSentinel = 0x5a39c7dd;
    private const long CountWithSentinel = 0x5a39c7ddffffffffL;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryFn(IntPtr self, in Guid iid, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Transfer(IntPtr self, IntPtr buffer, uint requested, IntPtr actual);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SeekFn(IntPtr self, long movement, uint origin, IntPtr position);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ResizeFn(IntPtr self, ulong size);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CopyFn(IntPtr self, IntPtr target, ulong size, IntPtr read, IntPtr written);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CommitFn(IntPtr self, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RevertFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RegionFn(IntPtr self, ulong offset, ulong size, uint kind);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StatFn(IntPtr self, IntPtr stat, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CloneFn(IntPtr self, IntPtr clone);

    private static T Slot<T>(IntPtr iface, int index) where T : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(iface);
        return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(vtable, index * IntPtr.Size));
    }

    private static void Hr(int expected, int actual, string reason) => SmokeAssert.Equal(expected, actual, reason);

    internal static void Run() => LocalEditorialPlaybackAdmissionSmokeTests.Run(checkComBoundary: true);

    internal static void Run(LocalEditorialPlaybackSnapshot snapshot, byte[] expected)
    {
        var adapterType = typeof(SnapshotComStreamTests).Assembly.GetType(
            "PicotooPet.Desktop.Core.SmokeTests.SnapshotComStreamBridge")
            ?? throw new InvalidOperationException("LOCAL_EDITORIAL_COM_STREAM_RED: adapter absent");
        var ctor = adapterType.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(LocalEditorialPlaybackSnapshot)], null)
            ?? throw new InvalidOperationException("COM snapshot adapter constructor absent");
        using var adapter = (IDisposable)(ctor.Invoke([snapshot]) ?? throw new InvalidOperationException("COM snapshot adapter absent"));
        var get = adapterType.GetMethod("GetIStreamInterface", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("COM adapter ABI absent");
        IntPtr stream = (IntPtr)(get.Invoke(adapter, null) ?? throw new InvalidOperationException("COM stream pointer absent"));
        SmokeAssert.True(stream != IntPtr.Zero && IntPtr.Size == 8 && expected.Length > 32, "Windows x64 actual ABI boundary");
        IntPtr sequential = IntPtr.Zero, alias = IntPtr.Zero, clone = IntPtr.Zero;
        IntPtr unknownA = IntPtr.Zero, unknownB = IntPtr.Zero, unknownC = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero, count = IntPtr.Zero, other = IntPtr.Zero, stat = IntPtr.Zero;
        try
        {
            buffer = Marshal.AllocHGlobal(64);
            count = Marshal.AllocHGlobal(8);
            other = Marshal.AllocHGlobal(8);
            stat = Marshal.AllocHGlobal(80);
            var iid = SequentialIid;
            Hr(Ok, Slot<QueryFn>(stream, 0)(stream, in iid, out sequential), "QI ISequentialStream");
            iid = StreamIid;
            Hr(Ok, Slot<QueryFn>(sequential, 0)(sequential, in iid, out alias), "QI IStream from sequential");
            SmokeAssert.True(sequential != IntPtr.Zero && alias != IntPtr.Zero, "Real queried COM interfaces");
            iid = UnknownIid;
            Hr(Ok, Slot<QueryFn>(stream, 0)(stream, in iid, out unknownA), "QI IUnknown from IStream");
            Hr(Ok, Slot<QueryFn>(sequential, 0)(sequential, in iid, out unknownB), "QI IUnknown from sequential");
            Hr(Ok, Slot<QueryFn>(alias, 0)(alias, in iid, out unknownC), "QI IUnknown from alias");
            SmokeAssert.True(unknownA != IntPtr.Zero && unknownA == unknownB && unknownA == unknownC,
                "Canonical COM identity shared by every interface");
            var read = Slot<Transfer>(stream, 3);
            var seek = Slot<SeekFn>(stream, 5);
            var cloneFn = Slot<CloneFn>(stream, 13);
            byte[] copy = new byte[64];
            void ExpectRead(IntPtr iface, Transfer fn, int offset, int requested, int actual, int hr)
            {
                for (int i = 0; i < copy.Length; i++) Marshal.WriteByte(buffer, i, 0xa5);
                Marshal.WriteInt64(count, CountWithSentinel);
                Hr(hr, fn(iface, buffer, (uint)requested, count), "Actual Read HRESULT");
                SmokeAssert.Equal(actual, Marshal.ReadInt32(count), "Actual native byte count");
                SmokeAssert.Equal(CountSentinel, Marshal.ReadInt32(count, 4), "ULONG* Read count writes only 32 bits");
                Marshal.Copy(buffer, copy, 0, copy.Length);
                SmokeAssert.True(copy.AsSpan(0, actual).SequenceEqual(expected.AsSpan(offset, actual)), "Exact snapshot bytes");
                for (int i = actual; i < copy.Length; i++)
                    SmokeAssert.Equal((byte)0xa5, copy[i], "Read leaves all bytes beyond actual count unchanged");
            }
            void ExpectSeek(long move, uint origin, long position)
            {
                Marshal.WriteInt64(other, -1);
                Hr(Ok, seek(stream, move, origin, other), "Actual Seek HRESULT");
                SmokeAssert.Equal(position, Marshal.ReadInt64(other), "Exact native cursor");
            }

            ExpectRead(stream, read, 0, 5, 5, Ok);
            ExpectRead(sequential, Slot<Transfer>(sequential, 3), 5, 4, 4, Ok);
            ExpectRead(alias, Slot<Transfer>(alias, 3), 9, 2, 2, Ok);
            ExpectSeek(10, 0, 10);
            Marshal.WriteIntPtr(other, IntPtr.Zero);
            Hr(Ok, cloneFn(stream, other), "Actual Clone HRESULT");
            clone = Marshal.ReadIntPtr(other);
            SmokeAssert.True(clone != IntPtr.Zero && clone != stream, "Independent COM clone");
            var cloneRead = Slot<Transfer>(clone, 3);
            ExpectRead(clone, cloneRead, 10, 6, 6, Ok);
            ExpectRead(stream, read, 10, 2, 2, Ok);
            ExpectRead(clone, cloneRead, 16, 4, 4, Ok);
            ExpectRead(stream, read, 12, 4, 4, Ok);
            Hr(Pointer, cloneFn(stream, IntPtr.Zero), "Clone refuses null out pointer");

            ExpectSeek(-2, 2, expected.Length - 2L);
            ExpectRead(stream, read, expected.Length - 2, 5, 2, False);
            ExpectRead(stream, read, expected.Length, 4, 0, False);
            ExpectRead(stream, read, expected.Length, 0, 0, Ok);
            ExpectSeek(0, 1, expected.Length);
            Hr(InvalidFunction, seek(stream, 1, 2, other), "Reject beyond EOF");
            Hr(InvalidFunction, seek(stream, -1, 0, other), "Reject negative seek");
            Hr(InvalidFunction, seek(stream, long.MaxValue, 1, other), "Reject overflowing seek");
            Hr(InvalidFunction, seek(stream, 0, 99, other), "Reject unknown seek origin");
            ExpectSeek(0, 1, expected.Length);
            Marshal.WriteInt64(count, CountWithSentinel);
            Hr(Pointer, read(stream, IntPtr.Zero, 1, count), "Reject null data destination");
            SmokeAssert.Equal(0, Marshal.ReadInt32(count), "Null read reports zero");
            Hr(InvalidArg, read(stream, buffer, uint.MaxValue, count), "Reject over-limit request before access");
            SmokeAssert.Equal(0, Marshal.ReadInt32(count), "Over-limit read reports zero");
            SmokeAssert.Equal(CountSentinel, Marshal.ReadInt32(count, 4), "Failed ULONG* Read leaves upper sentinel");

            var statFn = Slot<StatFn>(stream, 12);
            for (uint flags = 0; flags <= 1; flags++)
            {
                for (int i = 0; i < 80; i++) Marshal.WriteByte(stat, i, 0xa5);
                Hr(Ok, statFn(stream, stat, flags), "Actual STATSTG ABI");
                SmokeAssert.Equal(IntPtr.Zero, Marshal.ReadIntPtr(stat), "No name/path even default STAT");
                SmokeAssert.Equal(2, Marshal.ReadInt32(stat, 8), "STGTY_STREAM");
                SmokeAssert.Equal((long)expected.Length, Marshal.ReadInt64(stat, 16), "Exact 64-bit length");
                for (int i = 24; i < 80; i++) SmokeAssert.Equal((byte)0, Marshal.ReadByte(stat, i), "No timestamps, write mode, locks, IDs or opaque state");
            }
            Hr(Pointer, statFn(stream, IntPtr.Zero, 1), "Reject null STAT");
            Hr(InvalidArg, statFn(stream, stat, 99), "Reject unknown STAT flags");

            Marshal.WriteInt64(count, CountWithSentinel);
            Hr(AccessDenied, Slot<Transfer>(stream, 4)(stream, buffer, 3, count), "Read-only Write");
            SmokeAssert.Equal(0, Marshal.ReadInt32(count), "Write reports zero bytes");
            SmokeAssert.Equal(CountSentinel, Marshal.ReadInt32(count, 4), "ULONG* Write count writes only 32 bits");
            Hr(AccessDenied, Slot<ResizeFn>(stream, 6)(stream, 1), "Read-only SetSize");
            Marshal.WriteInt64(count, -1);
            Marshal.WriteInt64(other, -1);
            Hr(InvalidFunction, Slot<CopyFn>(stream, 7)(stream, alias, 9, count, other), "No arbitrary CopyTo destination");
            SmokeAssert.Equal(0L, Marshal.ReadInt64(count), "CopyTo read zero");
            SmokeAssert.Equal(0L, Marshal.ReadInt64(other), "CopyTo writes zero");
            Hr(AccessDenied, Slot<CommitFn>(stream, 8)(stream, 0), "No Commit");
            Hr(AccessDenied, Slot<RevertFn>(stream, 9)(stream), "No Revert");
            Hr(InvalidFunction, Slot<RegionFn>(stream, 10)(stream, 0, 1, 0), "No LockRegion");
            Hr(InvalidFunction, Slot<RegionFn>(stream, 11)(stream, 0, 1, 0), "No UnlockRegion");
            ExpectSeek(0, 0, 0);
            ExpectRead(stream, read, 0, 8, 8, Ok);
            // A retained COM interface after explicit local disposal is inert, not a new path open.
            adapter.Dispose();
            Hr(Reverted, read(stream, buffer, 1, count), "Released original managed cursor is inert");
            var cloneSeek = Slot<SeekFn>(clone, 5);
            Hr(Ok, cloneSeek(clone, 0, 0, other), "Clone lifetime independent of original");
            ExpectRead(clone, cloneRead, 0, 8, 8, Ok);
        }
        finally
        {
            if (unknownC != IntPtr.Zero) _ = Marshal.Release(unknownC);
            if (unknownB != IntPtr.Zero) _ = Marshal.Release(unknownB);
            if (unknownA != IntPtr.Zero) _ = Marshal.Release(unknownA);
            if (clone != IntPtr.Zero) _ = Marshal.Release(clone);
            if (alias != IntPtr.Zero) _ = Marshal.Release(alias);
            if (sequential != IntPtr.Zero) _ = Marshal.Release(sequential);
            _ = Marshal.Release(stream);
            if (stat != IntPtr.Zero) Marshal.FreeHGlobal(stat);
            if (other != IntPtr.Zero) Marshal.FreeHGlobal(other);
            if (count != IntPtr.Zero) Marshal.FreeHGlobal(count);
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }
}
