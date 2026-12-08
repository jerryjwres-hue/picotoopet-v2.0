using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PicotooPet.Desktop.Services;

/// <summary>本地风格素材索引；仅保存登记 ID，不缓存审批、素材字节或生产状态。</summary>
public sealed class StudioStyleAssetStore
{
    private readonly string _root;

    public StudioStyleAssetStore(string root) => _root = root;

    public static StudioStyleAssetStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PicotooPetV2", "Desktop", "studio-style-assets-v1"));

    // 01. 同一项目、宠物、风格和角色才能命中；用户文本不作为文件路径。
    private string? Resolve(string projectId, string subject, int style, string role)
    {
        if (string.IsNullOrWhiteSpace(projectId) || projectId.Length > 200
            || projectId.Any(char.IsControl)
            || !ViewModels.CreativeIntelligencePanelViewModel.IsValidStoryOwnerSubject(subject)
            || style is < 0 or > 1 || role is not ("character" or "scene" or "style"))
            return null;
        var scope = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(projectId + "\n" + subject.Trim())));
        return Path.Combine(_root, scope, style == 0 ? "legacy-cgi.v1" : "shortform.soft_cgi.v1",
            role + ".ref");
    }

    private static bool IsAssetId(string? id) =>
        id is { Length: 70 } && id.StartsWith("asset-", StringComparison.Ordinal)
        && id.Skip(6).All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    // 02. 限定 70 字节；损坏、缺失或不可访问的索引不视为有效素材。
    public string? Read(string projectId, string subject, int style, string role)
    {
        var path = Resolve(projectId, subject, style, role);
        if (path is null) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != 70) return null;
            var bytes = new byte[70];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) return null;
            var id = Encoding.ASCII.GetString(bytes);
            return IsAssetId(id) ? id : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // 03. 仅在登记回执已通过原 Core 客户端验证后调用；原子替换保留旧索引至写入成功。
    public bool TrySave(string projectId, string subject, int style, string role, string assetId)
    {
        var path = Resolve(projectId, subject, style, role);
        if (path is null || !IsAssetId(assetId)) return false;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.ASCII.GetBytes(assetId));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
