using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PicotooPet.Desktop.Services.ProductionReference;
using PicotooPet.Desktop.Services.QualityObservation;

namespace PicotooPet.Desktop.Services;

// Local-only additional identity check. Existing shared production path/lease gates remain unchanged.
// The selected root and all real directory ancestors are held; case-sensitive directories fail closed.
internal sealed class LocalEditorialDirectoryChain : IDisposable
{
    private readonly WorkerKeyNamespace _namespace;
    private readonly List<(SafeFileHandle Handle, LocalEditorialIdentity Value)> _directories = [];

    internal LocalEditorialDirectoryChain(string directory)
    {
        _namespace = new WorkerKeyNamespace(directory);
        try
        {
            var stack = new Stack<string>();
            for (DirectoryInfo? d = new(directory); d is not null; d = d.Parent) stack.Push(d.FullName);
            while (stack.Count != 0)
            {
                var h = LocalEditorialIdentity.OpenDirectory(stack.Pop());
                try
                {
                    var value = LocalEditorialIdentity.Read(h, directory: true);
                    if (_directories.Count > 0 &&
                        !string.Equals(Path.GetDirectoryName(value.FinalPath), _directories[^1].Value.FinalPath,
                            StringComparison.Ordinal))
                        throw new InvalidDataException("LOCAL_EDITORIAL_DIRECTORY_ANCESTRY_MISMATCH");
                    _directories.Add((h, value));
                }
                catch { h.Dispose(); throw; }
            }
        }
        catch { Dispose(); throw; }
    }

    internal LocalEditorialIdentity Last => _directories[^1].Value;

    internal bool HasAncestor(LocalEditorialIdentity root) =>
        _directories.Any(x => x.Value.SameDirectory(root));

    internal void Recheck()
    {
        foreach (var x in _directories)
            if (!x.Value.SameDirectory(LocalEditorialIdentity.Read(x.Handle, directory: true)))
                throw new InvalidDataException("LOCAL_EDITORIAL_DIRECTORY_CHANGED");
    }

    public void Dispose()
    {
        for (var i = _directories.Count - 1; i >= 0; i--) _directories[i].Handle.Dispose();
        _directories.Clear();
        _namespace.Dispose();
    }
}

internal sealed record LocalEditorialIdentity(string FinalPath, uint Volume, uint High, uint Low,
    long Length, long Created, long Written)
{
    // Ordinal on kernel-normalized paths, not on receipt-controlled names.
    internal bool SameDirectory(LocalEditorialIdentity other) =>
        Volume == other.Volume && High == other.High && Low == other.Low &&
        string.Equals(FinalPath, other.FinalPath, StringComparison.Ordinal);

    internal static void RequireCaseInsensitive(uint flags)
    {
        if (flags != 0) throw new InvalidDataException("LOCAL_EDITORIAL_CASE_SENSITIVE_DIRECTORY_UNVERIFIED");
    }

    internal static SafeFileHandle OpenDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        // A metadata-only directory open did not block the hosted synthetic rename.
        // Request genuine read access to participate in sharing checks, without enumerating entries.
        // FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES; FILE_SHARE_READ | FILE_SHARE_WRITE, never DELETE.
        const uint directoryRead = 0x1u | 0x80u;
        var h = CreateFileW(@"\\?\" + full, directoryRead, 3u, IntPtr.Zero, 3,
            0x00200000u | 0x02000000u, IntPtr.Zero);
        if (h.IsInvalid)
        {
            h.Dispose();
            throw new IOException("LOCAL_EDITORIAL_DIRECTORY_PIN_FAILED");
        }
        return h;
    }

    internal static LocalEditorialIdentity Read(SafeFileHandle h, bool directory)
    {
        if (!GetFileInformationByHandle(h, out var info) ||
            (info.Attributes & 0x400) != 0 || ((info.Attributes & 0x10) != 0) != directory ||
            (!directory && info.Links != 1) || (info.High == 0 && info.Low == 0))
            throw new InvalidDataException("LOCAL_EDITORIAL_FILE_ID_UNVERIFIED");

        if (directory)
        {
            // FileCaseSensitiveInfo is 23. Failure is not permission to infer case-insensitivity.
            if (!GetFileInformationByHandleEx(h, 23, out var flags, sizeof(uint)))
                throw new InvalidDataException("LOCAL_EDITORIAL_CASE_MODE_UNVERIFIED");
            RequireCaseInsensitive(flags);
        }

        var buf = new char[32768];
        var len = GetFinalPathNameByHandleW(h, buf, buf.Length, 0);
        if (len <= 4 || len >= buf.Length)
            throw new InvalidDataException("LOCAL_EDITORIAL_FINAL_PATH_UNVERIFIED");
        var raw = new string(buf, 0, len);
        if (!raw.StartsWith(@"\\?\", StringComparison.Ordinal))
            throw new InvalidDataException("LOCAL_EDITORIAL_FINAL_PATH_UNVERIFIED");
        var final = directory ? Path.TrimEndingDirectorySeparator(raw[4..]) : raw[4..];
        if (!MasterVideoPathPolicy.IsSafeLocalFullyQualified(final))
            throw new InvalidDataException("LOCAL_EDITORIAL_FINAL_PATH_UNVERIFIED");
        return new LocalEditorialIdentity(final, info.Volume, info.High, info.Low,
            ((long)info.SizeHigh << 32) | info.SizeLow, info.Created, info.Written);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct NativeInfo
    {
        public uint Attributes;
        public long Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, High, Low;
    }

#pragma warning disable SYSLIB1054
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out NativeInfo info);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out uint info, uint size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, int size, int flags);
#pragma warning restore SYSLIB1054
}

internal sealed class LocalEditorialPinnedFile : IDisposable
{
    private readonly VisualEvidenceFileLease _existingLease;
    internal FileStream Stream { get; }
    internal LocalEditorialIdentity Identity { get; }
    internal LocalEditorialPinnedFile(string path, LocalEditorialDirectoryChain parent)
    {
        // The first leaf open must be no-follow. Parent directories are already pinned.
        // OPEN_REPARSE_POINT plus the existing type check and read-only sharing prevents
        // replacement before the additional existing lease opens by name. Never hash a second stream.
        parent.Recheck();
        Stream = WorkerKeyNamespace.ReadSharedPinned(path);
        try
        {
            Identity = LocalEditorialIdentity.Read(Stream.SafeFileHandle, directory: false);
            if (!string.Equals(Path.GetDirectoryName(Identity.FinalPath), parent.Last.FinalPath,
                StringComparison.Ordinal))
                throw new InvalidDataException("LOCAL_EDITORIAL_MEDIA_ANCESTRY_MISMATCH");
            parent.Recheck();
            _existingLease = new VisualEvidenceFileLease(path);
            try { Recheck(); }
            catch { _existingLease.Dispose(); throw; }
        }
        catch { Stream.Dispose(); throw; }
    }

    internal void Recheck()
    {
        _existingLease.Recheck();
        if (Identity != LocalEditorialIdentity.Read(Stream.SafeFileHandle, directory: false))
            throw new InvalidDataException("LOCAL_EDITORIAL_FILE_CHANGED");
    }

    public void Dispose()
    {
        try { _existingLease.Dispose(); }
        finally { Stream.Dispose(); }
    }
}

internal sealed record LocalEditorialSelection(string SelectedPath, string? RootPath,
    LocalEditorialIdentity? RootIdentity, LocalEditorialIdentity FileIdentity, string VerifiedSha256);



internal sealed class LocalEditorialProjectSelection : IDisposable
{
    internal string SelectedDirectory { get; }
    internal LocalEditorialDirectoryChain Chain { get; }
    internal LocalEditorialProjectSelection(string selectedDirectory)
    {
        SelectedDirectory = selectedDirectory;
        Chain = new LocalEditorialDirectoryChain(selectedDirectory);
    }
    public void Dispose() => Chain.Dispose();
}
