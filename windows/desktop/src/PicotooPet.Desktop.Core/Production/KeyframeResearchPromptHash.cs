using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PicotooPet.Desktop.Core.Production;

// Only research prompt text has a newline compatibility rule. All other
// inputs, and the cache's binding to its original ZIP, retain byte hashes.
public sealed record KeyframeResearchPromptHash(string RawSha256, string TextSha256,
    [property: JsonIgnore] string Text)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public static KeyframeResearchPromptHash Measure(byte[] bytes)
    {
        var text = Utf8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);
        return new(Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(text))), text);
    }
    public static KeyframeResearchPromptHash Measure(string text) => Measure(Utf8.GetBytes(text));

    public void RequireGraph(JsonElement graph, string expectedSha256)
    {
        if (TextSha256 != expectedSha256 || !graph.EnumerateObject().Any(p =>
            p.Value.GetProperty("class_type").GetString() == "TextEncodeQwenImageEditPlus"
            && string.Equals(Measure(p.Value.GetProperty("inputs").GetProperty("prompt").GetString()!).Text,
                Text, StringComparison.Ordinal)))
            throw new InvalidDataException("KEYFRAME_PROMPT_BINDING_MISMATCH");
    }
}
