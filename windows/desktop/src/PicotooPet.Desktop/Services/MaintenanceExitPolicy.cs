using System.IO;
using System.Text.Json;

namespace PicotooPet.Desktop.Services;

internal static class MaintenanceExitPolicy
{
    // A connected Home selects its first template automatically; that is not a user draft.
    internal static bool IsPristineHome(string? modelText, string? editText, string? template,
        string? initialTemplate, string? depth) => modelText == string.Empty && editText == string.Empty
        && string.Equals(template, initialTemplate, StringComparison.Ordinal) && depth == "standard";

    internal static bool EnabledFor(string? executable)
    {
        if (string.IsNullOrEmpty(executable)) return false;
        try
        {
            var version = new FileInfo(executable).Directory;
            if (version?.Parent is not { Name: "versions", Parent: not null } versions) return false;
            var rootPath = versions.Parent;
            if (version.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                versions.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                rootPath.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            var policy = new FileInfo(Path.Combine(rootPath.FullName, "maintenance-exit-policy.v1"));
            ReadOnlySpan<byte> expected = "PICOTOOPET_MAINTENANCE_EXIT_V1=ENABLED"u8;
            if (!policy.Exists || policy.Length != expected.Length || policy.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return false;
            using (var source = policy.OpenRead())
            {
                Span<byte> bytes = stackalloc byte[expected.Length];
                source.ReadExactly(bytes);
                if (!bytes.SequenceEqual(expected) || source.ReadByte() != -1) return false;
            }
            var pointer = Path.Combine(rootPath.FullName, "current_version.json");
            var info = new FileInfo(pointer);
            if (!info.Exists || info.Length is < 1 or > 65536 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return false;
            using var input = info.OpenRead();
            using var doc = JsonDocument.Parse(input);
            var root = doc.RootElement;
            return root.TryGetProperty("executable", out var exe) && exe.ValueKind == JsonValueKind.String
                && string.Equals(exe.GetString(), executable, StringComparison.OrdinalIgnoreCase)
                && root.TryGetProperty("version", out var id) && id.ValueKind == JsonValueKind.String
                && string.Equals(id.GetString(), version.Name, StringComparison.Ordinal)
                && root.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
                && string.Equals(path.GetString(), version.FullName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or ArgumentException or System.Security.SecurityException)
        { return false; }
    }

}
