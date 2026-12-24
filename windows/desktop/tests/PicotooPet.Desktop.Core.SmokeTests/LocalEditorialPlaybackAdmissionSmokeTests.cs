using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PicotooPet.Desktop.Services;
using PicotooPet.Desktop.ViewModels;

namespace PicotooPet.Desktop.Core.SmokeTests;

// Structural test bytes only. Dummy sample payloads are not a playable film or audio.
internal static class LocalEditorialPlaybackAdmissionSmokeTests
{
    private static readonly int[] SyntheticTimeline = [0, 2];

    private static byte[] N(uint n)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, n);
        return b;
    }

    private static byte[] Cat(params byte[][] values) => values.SelectMany(static b => b).ToArray();
    private static byte[] Four(string s) => Encoding.Latin1.GetBytes(s);
    private static byte[] Box(string kind, params byte[][] pieces)
    {
        var body = Cat(pieces);
        return Cat(N((uint)body.Length + 8), Four(kind), body);
    }
    private static byte[] Full(string kind, uint versionFlags, params byte[][] pieces) =>
        Box(kind, Cat(N(versionFlags), Cat(pieces)));
    private static byte[] Fixed(int size, params (int Offset, uint Value)[] fields)
    {
        var bytes = new byte[size];
        foreach (var (offset, value) in fields)
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset, 4), value);
        return bytes;
    }
    private static byte[] Descriptor(byte tag, byte[] bytes) =>
        Cat([tag, 0x80, 0x80, 0x80, checked((byte)bytes.Length)], bytes);
    private static byte[] AvcEntry()
    {
        var header = Fixed(78, (4, 1), (24, 320u << 16 | 640u), (28, 0x00480000),
            (32, 0x00480000), (40, 0x00010000), (74, 0x0018ffff));
        // Shape-valid test-only SPS/PPS bytes; no encoded visual content.
        var config = Convert.FromHexString("01640028FFE10004676400280100026801FDF8F800");
        return Box("avc1", header, Box("avcC", config), Box("pasp", N(1), N(1)),
            Box("colr", Four("nclx"), [0, 1, 0, 13, 0, 1, 0]), Box("btrt", new byte[12]));
    }

    private static byte[] AacEntry()
    {
        var header = Fixed(28, (4, 1), (16, 0x00010010), (24, 48000u << 16));
        // Decoder config and AudioSpecificConfig: AAC-LC 48kHz mono, NOT audio samples.
        var decoder = Descriptor(4, Cat([0x40, 0x15, 0, 0, 0], N(128000), N(128000),
            Descriptor(5, [0x11, 0x88, 0x56, 0xe5, 0x00])));
        var es = Descriptor(3, Cat([0, 2, 0], decoder, Descriptor(6, [2])));
        return Box("mp4a", header, Full("esds", 0, es), Box("btrt", new byte[12]));
    }

    private static byte[] Track(bool audio, uint offset)
    {
        uint samples = audio ? 47u : 2u;
        uint timescale = audio ? 48000u : 24u;
        uint delta = audio ? 1024u : 12u;
        var tkhd = Box("tkhd", Fixed(84, (0, 3), (12, audio ? 2u : 1u), (20, 1000),
            (36, audio ? 0x01000000u : 0u), (40, 0x00010000), (56, 0x00010000), (72, 0x40000000),
            (76, audio ? 0u : 320u << 16), (80, audio ? 0u : 640u << 16)));
        var elst = Box("edts", Full("elst", 0, N(1), N(1000), N(0), N(0x00010000)));
        var mdhd = Box("mdhd", Fixed(24, (12, timescale), (16, audio ? 48000u : samples * delta)));
        var hdlr = Full("hdlr", 0, N(0), Four(audio ? "soun" : "vide"), new byte[12], [0]);
        var stsd = Full("stsd", 0, N(1), audio ? AacEntry() : AvcEntry());
        var stts = audio
            ? Full("stts", 0, N(2), N(samples - 1), N(delta), N(1), N(896))
            : Full("stts", 0, N(1), N(samples), N(delta));
        var stsc = Full("stsc", 0, N(1), N(1), N(samples), N(1));
        var stsz = Full("stsz", 0, N(4), N(samples));
        var stco = Full("stco", 0, N(1), N(offset));
        var extra = audio
            ? Cat(Full("sgpd", 0x01000000, Four("roll"), N(2), N(1), [0xff, 0xff]),
                Full("sbgp", 0, Four("roll"), N(1), N(samples), N(1)))
            : Cat(Full("ctts", 0, N(2), N(1), N(0), N(1), N(0)),
                Full("stss", 0, N(1), N(1)));
        var stbl = Box("stbl", stsd, stts, stsc, stsz, stco, extra);
        var dinf = Box("dinf", Full("dref", 0, N(1), Full("url ", 1)));
        var minf = Box("minf", audio ? Full("smhd", 0, N(0)) : Full("vmhd", 1, new byte[8]), dinf, stbl);
        return Box("trak", tkhd, elst, Box("mdia", mdhd, hdlr, minf));
    }

    private static byte[] Fixture()
    {
        var ftyp = Box("ftyp", Four("isom"), N(0x200), Four("isom"), Four("iso2"), Four("avc1"), Four("mp41"));
        var mvhd = Box("mvhd", Fixed(100, (12, 1000), (16, 1000), (20, 0x00010000), (24, 0x01000000),
            (36, 0x00010000), (52, 0x00010000), (68, 0x40000000), (96, 3)));
        var meta = Box("udta", Full("meta", 0,
            Full("hdlr", 0, N(0), Four("mdir"), Four("appl"), new byte[8], [0]),
            Box("ilst", Box("©too", Box("data", N(1), N(0), Four("Lavf"))))));
        byte[] Movie(uint first) => Box("moov", mvhd, Track(false, first), Track(true, first + 8), meta);
        uint start = checked((uint)(ftyp.Length + Movie(0).Length + 8));
        return Cat(ftyp, Movie(start), Box("mdat", new byte[196]));
    }

    private static int Find(byte[] bytes, string tag, int from = 0)
    {
        // Locate a real box header, not e.g. the avc1 compatible brand in ftyp.
        var type = Four(tag);
        for (int i = Math.Max(4, from); i <= bytes.Length - 4; i++)
        {
            if (!bytes.AsSpan(i, 4).SequenceEqual(type)) continue;
            uint size = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(i - 4, 4));
            if (size >= 8 && size <= bytes.Length - (i - 4)) return i;
        }
        throw new InvalidOperationException("Synthetic test box absent");
    }
    private static byte[] Mutation(byte[] data, string tag, int relative, uint value)
    {
        var modified = (byte[])data.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(modified.AsSpan(Find(modified, tag) + relative, 4), value);
        return modified;
    }
    private static object Get(object obj, string name) => obj.GetType().GetProperty(name,
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(obj)
        ?? throw new InvalidOperationException("Missing result property " + name);

    private static void Reject(Action act, string reason)
    {
        try { act(); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException or IOException or UnauthorizedAccessException) { return; }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("UNEXPECTED_PLAYBACK_ADMISSION:" + reason);
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    public static void Run(bool checkComBoundary = false)
    {
        var type = typeof(FilmStudioPageViewModel).Assembly.GetType("PicotooPet.Desktop.Services.LocalEditorialPlaybackAdmission")
            ?? throw new InvalidOperationException("LOCAL_EDITORIAL_PLAYBACK_ADMISSION_RED: parser absent");
        var inspect = type.GetMethod("Inspect", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Playback inspection method absent");
        var capture = typeof(LocalEditorialReviewReader).GetMethod("ReadPlaybackSnapshotAsync", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Playback snapshot method absent");

        object Inspect(byte[] bytes) => inspect.Invoke(null, [bytes]) ?? throw new InvalidOperationException("Missing admission");
        var data = Fixture();
        var facts = Inspect(data);
        SmokeAssert.Equal(320, (int)Get(facts, "Width"), "AVC entry width");
        SmokeAssert.Equal(640, (int)Get(facts, "Height"), "AVC entry height");
        SmokeAssert.Equal(2, (int)Get(facts, "VideoFrames"), "Sample count");
        SmokeAssert.Equal(48000, (int)Get(facts, "AudioSampleRate"), "AAC-LC rate");
        SmokeAssert.Equal(1, (int)Get(facts, "AudioChannels"), "AAC-LC channels");

        var shifted = Mutation(Mutation(Mutation(data, "ctts", 16, 12), "ctts", 24, 12), "elst", 16, 12);
        SmokeAssert.Equal(2, (int)Get(Inspect(shifted), "VideoFrames"), "Nonzero composition offsets trimmed by explicit edit");
        var overlap = (byte[])data.Clone();
        int firstOffset = Find(data, "stco");
        int audioOffset = Find(data, "stco", firstOffset + 4);
        BinaryPrimitives.WriteUInt32BigEndian(overlap.AsSpan(audioOffset + 12, 4),
            BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(firstOffset + 12, 4)));
        foreach (var (name, bytes) in new (string, byte[])[] {
            ("overlapping chunk ranges", overlap),
            ("unsupported track transform", Mutation(data, "tkhd", 44, 0)),
            ("AAC header disagrees with ASC", Mutation(data, "mp4a", 28, 44100u << 16)),
            ("unknown codec metadata", Mutation(data, "colr", 0, 0x73696e66)),
            ("unexpected nested data", Mutation(data, "data", 0, 0x70737368)),
            ("external data reference", Mutation(data, "url ", 4, 0)),
            ("unrecognized data entry", Mutation(data, "url ", 0, 0x75726e20)),
            ("foreign ref index", Mutation(data, "avc1", 8, 2)),
            ("encrypted visual entry", Mutation(data, "avc1", 0, 0x656e6376)),
            ("encrypted audio entry", Mutation(data, "mp4a", 0, 0x656e6361)),
            ("unknown track kind", Mutation(data, "hdlr", 12, 0x74657874)),
            ("fragmented container", Cat(data, Box("moof"))),
            ("protection box", Cat(data, Box("pssh"))),
            ("unexpected box", Cat(data, Box("uuid"))),
            ("zero-sized box", Mutation(data, "moov", -4, 0)),
            ("extended size not admitted", Mutation(data, "moov", -4, 1)),
            ("oversized child", Mutation(data, "stbl", -4, uint.MaxValue)),
            ("truncated sample payload", data[..^1]),
            ("huge sample count", Mutation(data, "stsz", 12, uint.MaxValue)),
            ("chunk outside mdat", Mutation(data, "stco", 12, 8)),
            ("bad sample duration", Mutation(data, "stts", 16, 0)),
            ("bad chunk description", Mutation(data, "stsc", 20, 2)),
            ("malformed AVC config", Mutation(data, "avcC", 4, 0)),
            ("unknown AAC descriptor", Mutation(data, "esds", 8, 0)),
            ("bad roll grouping", Mutation(data, "sgpd", 8, 0x78787878)),
            ("invalid edit duration", Mutation(data, "elst", 12, uint.MaxValue)),
            ("invalid composition offsets", Mutation(data, "ctts", 16, uint.MaxValue)),
        }) Reject(() => Inspect(bytes), name);

        CheckSnapshot(capture, data, checkComBoundary);
    }

    private static void CheckSnapshot(MethodInfo capture, byte[] data, bool checkComBoundary)
    {
        var root = Directory.CreateTempSubdirectory("picotoo-playback-admission-").FullName;
        var project = Path.Combine(root, "project");
        Directory.CreateDirectory(project);
        var clip = Path.Combine(project, "preview.mp4");
        var native = Path.Combine(project, "native.mkv");
        var piece = Path.Combine(project, "piece.mp4");
        var edl = Path.Combine(project, "assembly-receipt.json");
        var preview = Path.Combine(project, "preview-receipt.json");
        var diagnostic = Path.Combine(project, "diagnostic.json");
        object Capture(LocalEditorialEvidence evidence, CancellationToken ct = default)
        {
            var task = (Task)(capture.Invoke(null, [evidence, ct]) ?? throw new InvalidOperationException("Missing playback task"));
            task.GetAwaiter().GetResult();
            return Get(task, "Result");
        }
        try
        {
            File.WriteAllBytes(clip, data);
            File.WriteAllBytes(native, [1, 2, 3, 4]);
            File.WriteAllBytes(piece, [4, 3, 2, 1]);
            File.WriteAllText(edl, JsonSerializer.Serialize(new
            {
                mode = "full", file = native, sha256 = Hash(native), bytes = 4, frames = 2, fps = 2,
                picture_native = "160x320", actual_frames_match_selected_sources = true,
                actual_audio_pcm_matches_original_segments = true, decoded_frame_sequence_sha256 = Hash(native),
                original_audio_sha256 = Hash(piece), decoded_pcm_sha256 = Hash(piece),
                shot_ledgers = new[] { new { id = "X1", path = piece, sha256 = Hash(piece), timeline = SyntheticTimeline, frames = 2 } }
            }));
            void WritePreview() => File.WriteAllText(preview, JsonSerializer.Serialize(new
            {
                file = clip, sha256 = Hash(clip), bytes = new FileInfo(clip).Length, actual_frames = 2, fps = 2,
                preview_size = "320x640", true_native_source = "160x320", English_caption_cues = 0,
                source_native_master_sha256 = Hash(native), release = "private review only, not published"
            }));
            WritePreview();
            LocalEditorialEvidence Evidence() => LocalEditorialReviewReader.ReadCutAsync(project, edl, CancellationToken.None)
                .GetAwaiter().GetResult();
            var prior = Evidence();
            File.WriteAllText(diagnostic, JsonSerializer.Serialize(new
            {
                diagnostic_version = 1, status = "sample_consistent", sha256 = Hash(clip),
                size = data.Length, frame_count = 2,
                stream = new { width = 320, height = 640, avg_frame_rate = "2/1" },
                format_transitions = Array.Empty<object>(), reasons = Array.Empty<object>(),
                publish_approved = false
            }));
            var diagnosticOnly = LocalEditorialReviewReader.ReadCompatibilityAsync(clip, diagnostic, CancellationToken.None)
                .GetAwaiter().GetResult();
            Reject(() => Capture(diagnosticOnly), "actual diagnostic-only evidence lacks selected project witness");
            var genericReceipt = new LocalEditorialEvidence(prior.MediaSha256, prior.MediaBytes, prior.FrameCount,
                prior.FpsNumerator, prior.FpsDenominator, prior.DeliveryGeometry, prior.NativeGeometry, prior.Shots,
                prior.ReceiptSha256, prior.RelatedReceiptSha256, null, prior.Detail);
            Reject(() => Capture(genericReceipt), "generic receipt without selected handle identity");
            var captured = Capture(prior);
            var open = captured.GetType().GetMethod("OpenReadStream", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Read-only snapshot stream absent");
            using var first = (Stream)(open.Invoke(captured, null) ?? throw new InvalidOperationException("Snapshot stream absent"));
            using var second = (Stream)(open.Invoke(captured, null) ?? throw new InvalidOperationException("Second snapshot stream absent"));
            SmokeAssert.True(!first.CanWrite && first.CanRead && first.CanSeek, "Playback stream readonly");
            SmokeAssert.True(first is not MemoryStream memory || !memory.TryGetBuffer(out _), "Private snapshot array");
            byte[] copy = new byte[data.Length];
            first.ReadExactly(copy);
            SmokeAssert.True(copy.AsSpan().SequenceEqual(data) && second.Position == 0, "Exact independent snapshot reader");
#if R6_MANAGED_AV_HARNESS
            if (checkComBoundary) SnapshotComStreamTests.Run((LocalEditorialPlaybackSnapshot)captured, data);
#else
            if (checkComBoundary) throw new InvalidOperationException("R6_COM_BOUNDARY_REQUIRES_EXACT_TEST_HARNESS");
#endif
            Reject(() => Capture(prior with { MediaBytes = 128L * 1024L * 1024L + 1 }), "forged declared size");
            // Actual, receipt-matching oversized file, distinct from a declared-length mismatch.
            // SetLength is confined to the temporary synthetic fixture; the file is never decoded.
            using (var oversized = new FileStream(clip, FileMode.Open, FileAccess.Write, FileShare.None))
                oversized.SetLength(128L * 1024L * 1024L + 1);
            WritePreview();
            var oversizedEvidence = Evidence();
            SmokeAssert.Equal(128L * 1024L * 1024L + 1, oversizedEvidence.MediaBytes, "Actually verified oversized file");
            bool bounded = false;
            try { _ = Capture(oversizedEvidence); }
            catch (InvalidDataException ex) when (ex.Message == "LOCAL_EDITORIAL_PLAYBACK_SIZE_LIMIT") { bounded = true; }
            SmokeAssert.True(bounded, "Refused matching oversized media before snapshot allocation");
            File.WriteAllBytes(clip, data);
            WritePreview();
            prior = Evidence();
            Reject(() => Capture(prior with { FrameCount = 3 }), "receipt actual frame count mismatch");
            Reject(() => Capture(prior with { MediaSha256 = Hash(piece) }), "receipt hash mismatch");
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                bool refused = false;
                try { _ = Capture(prior, cancelled.Token); }
                catch (OperationCanceledException) { refused = true; }
                SmokeAssert.True(refused, "Cancelled read never returns snapshot");
            }
            // Replace with *identical bytes* at the same path. Identity, not just hash, must be checked.
            var archived = Path.Combine(project, "archived.mp4");
            File.Move(clip, archived);
            File.WriteAllBytes(clip, data);
            Reject(() => Capture(prior), "stale leaf, same bytes");
            File.Delete(clip);
            File.CreateSymbolicLink(clip, archived);
            Reject(() => Capture(prior), "reparse replacement");
            File.Delete(clip);
            File.Move(archived, clip);
            var rootBefore = Evidence();
            var movedRoot = Path.Combine(root, "old-project");
            Directory.Move(project, movedRoot);
            Directory.CreateDirectory(project);
            foreach (string name in new[] { "preview.mp4", "native.mkv", "piece.mp4", "assembly-receipt.json", "preview-receipt.json" })
                File.Move(Path.Combine(movedRoot, name), Path.Combine(project, name));
            var rootAfter = Evidence();
            SmokeAssert.Equal(rootBefore.MediaSha256, rootAfter.MediaSha256, "Same byte identity across root replacement");
            var selection = typeof(LocalEditorialEvidence).GetProperty("Selection", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Missing selected witness");
            var oldSelection = selection.GetValue(rootBefore) ?? throw new InvalidOperationException("Old witness absent");
            var newSelection = selection.GetValue(rootAfter) ?? throw new InvalidOperationException("New witness absent");
            SmokeAssert.True(Get(oldSelection, "FileIdentity").Equals(Get(newSelection, "FileIdentity")),
                "Leaf native identity unchanged at original path");
            Reject(() => Capture(rootBefore), "stale project root alone; actual leaf unchanged");
            File.WriteAllBytes(clip, [7, 8, 9]);
            Reject(() => Capture(rootAfter), "changed backing bytes");
            File.Delete(clip);
            // Previously captured snapshot cannot be influenced by any subsequent path replacement.
            second.Position = 0;
            second.ReadExactly(copy);
            SmokeAssert.True(copy.AsSpan().SequenceEqual(data), "Previously captured immutable playback bytes");
        }
        finally { Directory.Delete(root, true); }
    }
}
