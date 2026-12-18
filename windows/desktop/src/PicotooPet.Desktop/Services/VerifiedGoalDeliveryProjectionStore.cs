using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PicotooPet.Desktop.Services;

/// <summary>
/// Read-only GUI index for the existing C010A immutable QA receipt.
/// This file grants NO independent approval: C011, C010A and managed media are rechecked
/// against live Core authority on every restore and every Open.
/// </summary>
public sealed record VerifiedGoalDeliveryProjection(
    string GoalId,
    string ProductionJobId,
    GoalDeliveryCandidateV1 Candidate,
    FinalVideoQaInputV1 Input,
    FinalVideoQaResult Receipt,
    string AuthorityFingerprint);

public sealed class VerifiedGoalDeliveryProjectionStore
{
    private const int MaximumBytes = 2 * 1024 * 1024;
    private const int MaximumReuseFlags = 4;
    private readonly string _root;

    public VerifiedGoalDeliveryProjectionStore(string root)
    {
        if (!Path.IsPathFullyQualified(root))
        {
            throw new InvalidDataException("GOAL_DELIVERY_STORE_ROOT_INVALID");
        }
        _root = Path.GetFullPath(root);
    }

    public static VerifiedGoalDeliveryProjectionStore CreateDefault() =>
        new(Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "PicotooPet",
            "PostProduction", "VerifiedGoals", "v1"));

    private string PathFor(string goalId, string jobId)
    {
        // ── Goal/Job identity controls the filename; no caller-selected paths. ──
        if (string.IsNullOrWhiteSpace(goalId) || string.IsNullOrWhiteSpace(jobId))
        {
            throw new InvalidDataException("GOAL_DELIVERY_STORE_ID_INVALID");
        }
        var digest = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(goalId + "\u001f" + jobId))).ToLowerInvariant();
        return Path.Combine(_root, digest + ".json");
    }

    public async Task WriteAsync(VerifiedGoalDeliveryProjection projection, CancellationToken ct)
    {
        // ── The producer passes its actual C010A receipt; this store cannot mint one. ──
        if (projection.Candidate.ProductionJobId != projection.ProductionJobId
            || projection.Input.GoalContinuation.GoalId != projection.GoalId
            || projection.Input.ProductionJob.ProductionJobId != projection.ProductionJobId
            || projection.Receipt.Receipt.Outcome != "PASS"
            || !FinalQaIdentity.Sha(projection.AuthorityFingerprint)
            || projection.Candidate.ApprovalReceiptDigest != projection.Receipt.Receipt.ReceiptDigest)
        {
            throw new InvalidDataException("GOAL_DELIVERY_STORE_PROVENANCE_INVALID");
        }
        var payload = JsonSerializer.SerializeToUtf8Bytes(projection, FinalQaIdentity.Json);
        if (payload.Length is <= 0 or > MaximumBytes)
        {
            throw new InvalidDataException("GOAL_DELIVERY_STORE_SIZE_INVALID");
        }
        var path = PathFor(projection.GoalId, projection.ProductionJobId);
        ProductionLocalEnvironment.AssertNoLinkEscape(_root, _root);
        Directory.CreateDirectory(_root);
        ProductionLocalEnvironment.AssertNoLinkEscape(_root, path);
        if (File.Exists(path))
        {
            await AssertIdenticalAsync(path, payload, ct).ConfigureAwait(false);
            return;
        }
        var temp = Path.Combine(_root, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var output = new FileStream(
                temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                16 * 1024, FileOptions.Asynchronous))
            {
                await output.WriteAsync(payload, ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            try
            {
                File.Move(temp, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                await AssertIdenticalAsync(path, payload, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public async Task<VerifiedGoalDeliveryProjection?> ReadAsync(
        string goalId, string jobId, CancellationToken ct)
    {
        if (!Directory.Exists(_root))
        {
            return null;
        }
        var path = PathFor(goalId, jobId);
        ProductionLocalEnvironment.AssertNoLinkEscape(_root, _root);
        ProductionLocalEnvironment.AssertNoLinkEscape(_root, path);
        if (!File.Exists(path))
        {
            return null;
        }
        if (!ProductionLocalEnvironment.IsOrdinaryFile(path)
            || new FileInfo(path).Length is <= 0 or > MaximumBytes)
        {
            throw new InvalidDataException("GOAL_DELIVERY_STORE_TAMPERED");
        }
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        if (bytes.Length is <= 0 or > MaximumBytes)
        {
            throw new InvalidDataException("GOAL_DELIVERY_STORE_TAMPERED");
        }
        var record = JsonSerializer.Deserialize<VerifiedGoalDeliveryProjection>(bytes, FinalQaIdentity.Json)
            ?? throw new InvalidDataException("GOAL_DELIVERY_STORE_TAMPERED");
        if (record.GoalId != goalId || record.ProductionJobId != jobId
            || record.Candidate.ProductionJobId != jobId
            || record.Input.GoalContinuation.GoalId != goalId
            || record.Input.ProductionJob.ProductionJobId != jobId
            || record.Receipt.Receipt.Outcome != "PASS"
            || !FinalQaIdentity.Sha(record.AuthorityFingerprint)
            || record.Candidate.ApprovalReceiptDigest != record.Receipt.Receipt.ReceiptDigest)
        {
            throw new InvalidDataException("GOAL_DELIVERY_STORE_TAMPERED");
        }
        return record;
    }

    private static async Task AssertIdenticalAsync(string path, byte[] expected, CancellationToken ct)
    {
        const string conflict = "GOAL_DELIVERY_STORE_IMMUTABLE_CONFLICT";
        if (!ProductionLocalEnvironment.IsOrdinaryFile(path))
        {
            throw new InvalidDataException(conflict);
        }
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            16 * 1024, FileOptions.Asynchronous);
        var length = file.Length;
        // Compact JSON true/false tokens differ by one byte per allowed flag at most.
        if (length is <= 0 or > MaximumBytes || Math.Abs(length - expected.Length) > MaximumReuseFlags)
        {
            throw new InvalidDataException(conflict);
        }
        var current = new byte[(int)length];
        try
        {
            await file.ReadExactlyAsync(current, ct).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException(conflict);
        }
        if (file.Length != length || (!current.AsSpan().SequenceEqual(expected) && !IsReuseOnlyReplay(current, expected)))
        {
            throw new InvalidDataException(conflict);
        }
    }

    private static bool IsReuseOnlyReplay(ReadOnlySpan<byte> current, ReadOnlySpan<byte> expected)
    {
        // Compare the raw JSON apart from the four operational booleans, not parsed DTOs or digests.
        // Whitespace, property order, unknown/duplicate properties and all authority still compare byte-for-byte.
        Span<(int Start, int End)> currentFlags = stackalloc (int, int)[MaximumReuseFlags];
        Span<(int Start, int End)> expectedFlags = stackalloc (int, int)[MaximumReuseFlags];
        try
        {
            var count = ReadReuseFlags(current, currentFlags);
            if (count != ReadReuseFlags(expected, expectedFlags)) return false;
            int currentAt = 0, expectedAt = 0;
            for (var i = 0; i < count; i++)
            {
                var a = currentFlags[i];
                var b = expectedFlags[i];
                if (!current[currentAt..a.Start].SequenceEqual(expected[expectedAt..b.Start])) return false;
                currentAt = a.End;
                expectedAt = b.End;
            }
            return current[currentAt..].SequenceEqual(expected[expectedAt..]);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private enum ReplayObject { Projection, QaInput, MasterInput, ReuseCarrier }

    private static int ReadReuseFlags(ReadOnlySpan<byte> bytes, Span<(int Start, int End)> flags)
    {
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = FinalQaIdentity.Json.MaxDepth });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
        var count = 0;
        ReadReuseFlags(ref reader, ReplayObject.Projection, flags, ref count);
        if (reader.Read()) throw new JsonException();
        return count;
    }

    private static void ReadReuseFlags(ref Utf8JsonReader reader, ReplayObject at,
        Span<(int Start, int End)> flags, ref int count)
    {
        var sawReuse = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            // All matched property names remain part of the raw comparison.
            ReplayObject? child = at switch
            {
                ReplayObject.Projection when reader.ValueTextEquals("receipt"u8) => ReplayObject.ReuseCarrier,
                ReplayObject.Projection when reader.ValueTextEquals("input"u8) => ReplayObject.QaInput,
                ReplayObject.QaInput when reader.ValueTextEquals("master_input"u8) => ReplayObject.MasterInput,
                ReplayObject.QaInput when reader.ValueTextEquals("master_artifact"u8) => ReplayObject.ReuseCarrier,
                ReplayObject.MasterInput when reader.ValueTextEquals("c004"u8) || reader.ValueTextEquals("overlay_artifact"u8)
                    => ReplayObject.ReuseCarrier,
                _ => null
            };
            var reuse = at == ReplayObject.ReuseCarrier && reader.ValueTextEquals("reused"u8);
            if (!reader.Read()) throw new JsonException();
            if (reuse)
            {
                if (sawReuse || count == flags.Length || reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                    throw new JsonException();
                sawReuse = true;
                flags[count++] = ((int)reader.TokenStartIndex, (int)reader.BytesConsumed);
            }
            else if (child is { } location && reader.TokenType == JsonTokenType.StartObject)
            {
                ReadReuseFlags(ref reader, location, flags, ref count);
            }
            else
            {
                reader.Skip();
            }
        }
        if (reader.TokenType != JsonTokenType.EndObject) throw new JsonException();
    }
}
