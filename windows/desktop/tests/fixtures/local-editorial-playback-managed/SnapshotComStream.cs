using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Test harness only. Flatten explicit COM vtables: IUnknown + ISequentialStream + IStream.
// PreserveSig is essential for real HRESULT S_FALSE on a short/EOF Read (not S_OK).
[ComVisible(true)]
[Guid("0c733a30-2a1c-11ce-ade5-00aa0044773d")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ISnapshotReadOnlySequentialAbi
{
    [PreserveSig] int Read(IntPtr buffer, uint requested, IntPtr actual);
    [PreserveSig] int Write(IntPtr buffer, uint requested, IntPtr actual);
}

[ComVisible(true)]
[Guid("0000000c-0000-0000-c000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ISnapshotReadOnlyStreamAbi
{
    [PreserveSig] int Read(IntPtr buffer, uint requested, IntPtr actual);
    [PreserveSig] int Write(IntPtr buffer, uint requested, IntPtr actual);
    [PreserveSig] int Seek(long movement, uint origin, IntPtr position);
    [PreserveSig] int SetSize(ulong size);
    [PreserveSig] int CopyTo(IntPtr target, ulong size, IntPtr read, IntPtr written);
    [PreserveSig] int Commit(uint flags);
    [PreserveSig] int Revert();
    [PreserveSig] int LockRegion(ulong offset, ulong size, uint kind);
    [PreserveSig] int UnlockRegion(ulong offset, ulong size, uint kind);
    [PreserveSig] int Stat(IntPtr stat, uint flags);
    [PreserveSig] int Clone(IntPtr clone);
}

// Public only for a callable COM interface; no public constructor, registration, class
// activation, writable buffer, filename, URI, resolver, file I/O, or production authority.
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
[ComDefaultInterface(typeof(ISnapshotReadOnlyStreamAbi))]
public sealed class SnapshotComStreamBridge : ISnapshotReadOnlyStreamAbi, ISnapshotReadOnlySequentialAbi, IDisposable
{
    private const int Ok = 0, False = 1;
    private const int InvalidFunction = unchecked((int)0x80030001);
    private const int AccessDenied = unchecked((int)0x80030005);
    private const int Reverted = unchecked((int)0x80030102);
    private const int InvalidArg = unchecked((int)0x80070057);
    private const int Pointer = unchecked((int)0x80004003);
    private const int Failed = unchecked((int)0x80004005);
    private const int CopyBlock = 64 * 1024;

    private readonly LocalEditorialPlaybackSnapshot _snapshot;
    private readonly object _gate = new();
    private Stream? _cursor;

    internal SnapshotComStreamBridge(LocalEditorialPlaybackSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (IntPtr.Size != 8 || snapshot.ByteCount is <= 0 or > LocalEditorialPlaybackAdmission.MaxBytes)
            throw new InvalidDataException("LOCAL_EDITORIAL_COM_STREAM_BOUNDS");
        _snapshot = snapshot;
        // Each clone receives its own cursor over the same verified private immutable snapshot.
        // No ordinary path open or copy of the complete backing array.
        _cursor = snapshot.OpenReadStream();
    }

    // Caller owns exactly one CCW reference, released only after synchronous native work is
    // complete (and native component releases all of its own references). No raw array pointer.
    internal IntPtr GetIStreamInterface()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_cursor is null, this);
            return Marshal.GetComInterfaceForObject(this, typeof(ISnapshotReadOnlyStreamAbi));
        }
    }

    public int Read(IntPtr buffer, uint requested, IntPtr actual)
    {
        // ULONG* is a four-byte output on x64 too. Null count is permitted by COM.
        if (actual != IntPtr.Zero) Marshal.WriteInt32(actual, 0);
        if (requested > LocalEditorialPlaybackAdmission.MaxBytes) return InvalidArg;
        if (requested != 0 && buffer == IntPtr.Zero) return Pointer;
        lock (_gate)
        {
            var cursor = _cursor;
            if (cursor is null) return Reverted;
            if (requested == 0) return Ok;
            long remaining = _snapshot.ByteCount - cursor.Position;
            if (remaining < 0) return Failed;
            int available = (int)Math.Min(requested, remaining);
            if (available == 0) return False;
            var temporary = new byte[Math.Min(CopyBlock, available)];
            int done = 0;
            try
            {
                while (done < available)
                {
                    int want = Math.Min(temporary.Length, available - done);
                    int count = cursor.Read(temporary, 0, want);
                    if (count < 0 || count > want) return Failed;
                    if (count == 0) break;
                    // Native fixed-system components provide the output pointer. Only bytes actually
                    // read are copied; the private snapshot array is never disclosed or pinned for native.
                    Marshal.Copy(temporary, 0, IntPtr.Add(buffer, done), count);
                    done += count;
                }
                return done == requested ? Ok : False;
            }
            catch (IOException) { return Failed; }
            catch (ArgumentException) { return InvalidArg; }
            catch (ObjectDisposedException) { return Reverted; }
            finally
            {
                CryptographicOperations.ZeroMemory(temporary);
                if (actual != IntPtr.Zero) Marshal.WriteInt32(actual, done);
            }
        }
    }

    public int Write(IntPtr buffer, uint requested, IntPtr actual)
    {
        if (actual != IntPtr.Zero) Marshal.WriteInt32(actual, 0);
        return AccessDenied;
    }

    public int Seek(long movement, uint origin, IntPtr position)
    {
        lock (_gate)
        {
            var cursor = _cursor;
            if (cursor is null) return Reverted;
            long anchor;
            switch (origin)
            {
                case 0: anchor = 0; break;
                case 1: anchor = cursor.Position; break;
                case 2: anchor = _snapshot.ByteCount; break;
                default: return InvalidFunction;
            }
            long next;
            try { next = checked(anchor + movement); }
            catch (OverflowException) { return InvalidFunction; }
            // The admitted snapshot is a bounded read-only byte stream; no sparse or extended positions.
            if (next < 0 || next > _snapshot.ByteCount) return InvalidFunction;
            cursor.Position = next;
            if (position != IntPtr.Zero) Marshal.WriteInt64(position, next);
            return Ok;
        }
    }

    public int SetSize(ulong size) => AccessDenied;

    // No arbitrary IStream destination; the fixed decoder may read but cannot request export.
    public int CopyTo(IntPtr target, ulong size, IntPtr read, IntPtr written)
    {
        if (read != IntPtr.Zero) Marshal.WriteInt64(read, 0);
        if (written != IntPtr.Zero) Marshal.WriteInt64(written, 0);
        return InvalidFunction;
    }

    public int Commit(uint flags) => AccessDenied;
    public int Revert() => AccessDenied;
    public int LockRegion(ulong offset, ulong size, uint kind) => InvalidFunction;
    public int UnlockRegion(ulong offset, ulong size, uint kind) => InvalidFunction;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeStat
    {
        internal IntPtr Name;
        internal uint Type;
        internal ulong Size;
        internal long Modified, Created, Accessed;
        internal uint Mode, Locks;
        internal Guid ClassId;
        internal uint State, Reserved;
    }

    public int Stat(IntPtr stat, uint flags)
    {
        if (stat == IntPtr.Zero) return Pointer;
        if (flags > 1) return InvalidArg;
        lock (_gate)
        {
            if (_cursor is null) return Reverted;
            // x64 STATSTG is 80 bytes. Never provide a path/name even for STATFLAG_DEFAULT.
            // STGTY_STREAM=2; STGM_READ=0. All timestamps, class ID, state and locks are absent.
            if (Marshal.SizeOf<NativeStat>() != 80) return Failed;
            var value = new NativeStat
            {
                Name = IntPtr.Zero, Type = 2, Size = (ulong)_snapshot.ByteCount,
                Modified = 0, Created = 0, Accessed = 0, Mode = 0, Locks = 0,
                ClassId = Guid.Empty, State = 0, Reserved = 0
            };
            Marshal.StructureToPtr(value, stat, fDeleteOld: false);
            return Ok;
        }
    }

    public int Clone(IntPtr clone)
    {
        if (clone == IntPtr.Zero) return Pointer;
        Marshal.WriteIntPtr(clone, IntPtr.Zero);
        lock (_gate)
        {
            var cursor = _cursor;
            if (cursor is null) return Reverted;
            SnapshotComStreamBridge? copy = null;
            IntPtr reference = IntPtr.Zero;
            bool transferred = false;
            try
            {
                copy = new SnapshotComStreamBridge(_snapshot);
                if (copy.Seek(cursor.Position, 0, IntPtr.Zero) != Ok) return Failed;
                reference = copy.GetIStreamInterface();
                Marshal.WriteIntPtr(clone, reference);
                transferred = true;
                return Ok;
            }
            catch (COMException) { return Failed; }
            catch (ArgumentException) { return InvalidArg; }
            catch (InvalidOperationException) { return Failed; }
            finally
            {
                // A successfully returned pointer owns a CCW reference and its independent managed
                // cursor lifetime. A failed transfer cannot leak a reference to hidden data.
                if (!transferred)
                {
                    if (reference != IntPtr.Zero) _ = Marshal.Release(reference);
                    copy?.Dispose();
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _cursor?.Dispose();
            _cursor = null;
        }
        GC.SuppressFinalize(this);
    }
}
