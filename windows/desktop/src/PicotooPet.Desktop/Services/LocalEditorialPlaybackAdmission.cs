using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace PicotooPet.Desktop.Services;

// Structural admission ONLY. Encoded media samples remain untrusted; decoder/display success is separate.
internal sealed record LocalEditorialPlaybackFacts(int Width, int Height, int VideoFrames,
    int AudioSampleRate, int AudioChannels, int VideoTimescale, long VideoDuration, TimeSpan Duration);

internal static class LocalEditorialPlaybackAdmission
{
    internal const int MaxBytes = 128 * 1024 * 1024;
    private const int MaxVideoFrames = 12000;
    private const int MaxAudioSamples = 100000;
    private const int MaxSeconds = 600;

    internal static LocalEditorialPlaybackFacts Inspect(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        Need(bytes.Length is > 0 and <= MaxBytes);
        return new Reader(bytes).Read();
    }

    // Fixed messages only, never render embedded strings, file paths or untrusted metadata.
    private static void Need(bool ok)
    {
        if (!ok) throw new InvalidDataException("LOCAL_EDITORIAL_MP4_PROFILE_UNSUPPORTED");
    }

    private readonly record struct Box(string Kind, int Start, int End)
    {
        internal int P => Start + 8;
        internal int Length => End - P;
    }

    private readonly record struct Range(long Start, long End);
    private readonly record struct Track(uint Id, bool Audio, int Width, int Height, int Samples,
        int Timescale, long Duration, int SampleRate, int Channels);

    // Only a fixed ordinary MP4 tree is visited; no recursive generic box walker, URLs, I/O,
    // decoder, source resolver, external track or fragment machinery. All offsets are parent-bound.
    private sealed class Reader(byte[] bytes)
    {
        private readonly List<Range> _ranges = [];

        private uint U32(Box b, int offset)
        {
            Need(offset >= 0 && offset <= b.Length - 4);
            return BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(b.P + offset, 4));
        }

        private ushort U16(Box b, int offset)
        {
            Need(offset >= 0 && offset <= b.Length - 2);
            return BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(b.P + offset, 2));
        }

        private byte U8(Box b, int offset)
        {
            Need(offset >= 0 && offset < b.Length);
            return bytes[b.P + offset];
        }

        private string Four(Box b, int offset)
        {
            Need(offset >= 0 && offset <= b.Length - 4);
            return Encoding.Latin1.GetString(bytes, b.P + offset, 4);
        }

        private List<Box> Boxes(int start, int end)
        {
            Need(start >= 0 && start <= end && end <= bytes.Length);
            var result = new List<Box>();
            while (start < end)
            {
                Need(end - start >= 8 && result.Count < 64);
                uint n = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(start, 4));
                // No size zero, extended size, integer wrap, box escaping parent or implicit end.
                Need(n >= 8 && n <= end - start);
                int next = start + (int)n;
                result.Add(new Box(Encoding.Latin1.GetString(bytes, start + 4, 4), start, next));
                start = next;
            }
            return result;
        }

        private List<Box> Children(Box b, int prefix = 0)
        {
            Need(prefix >= 0 && prefix <= b.Length);
            return Boxes(b.P + prefix, b.End);
        }

        private static void Only(List<Box> boxes, string allowed)
        {
            var kinds = allowed.Split('|');
            foreach (var b in boxes) Need(kinds.Contains(b.Kind, StringComparer.Ordinal));
        }

        private static Box One(List<Box> boxes, string kind)
        {
            var rows = boxes.Where(b => b.Kind == kind).ToArray();
            Need(rows.Length == 1);
            return rows[0];
        }

        private static Box? Optional(List<Box> boxes, string kind)
        {
            var rows = boxes.Where(b => b.Kind == kind).ToArray();
            Need(rows.Length <= 1);
            return rows.Length == 0 ? null : rows[0];
        }

        private void Full(Box b, uint flags, int length)
        {
            Need(b.Length == length && U32(b, 0) == flags);
        }

        private int Rows(Box b, int countOffset, int rowBytes, int max)
        {
            uint n = U32(b, countOffset);
            Need(n > 0 && n <= max && b.Length == countOffset + 4L + n * (long)rowBytes);
            return (int)n;
        }

        private void Matrix(Box b, int offset)
        {
            for (int i = 0; i < 9; i++)
                Need(U32(b, offset + 4 * i) == (i is 0 or 4 ? 0x00010000u : i == 8 ? 0x40000000u : 0u));
        }

        private static int Scale(uint scale)
        {
            Need(scale is > 0 and <= 1000000);
            return (int)scale;
        }

        private static long Duration(uint duration, int scale)
        {
            Need(duration > 0 && duration <= (MaxSeconds + 1L) * scale);
            return duration;
        }

        internal LocalEditorialPlaybackFacts Read()
        {
            var top = Boxes(0, bytes.Length);
            Only(top, "ftyp|moov|mdat|free");
            Need(top.Count >= 3 && top[0].Kind == "ftyp");
            var ftyp = One(top, "ftyp");
            Need(ftyp.Length >= 12 && ftyp.Length <= 40 && ftyp.Length % 4 == 0);
            Need(Four(ftyp, 0) is "isom" or "iso2" or "mp41" or "mp42");
            bool avcBrand = false;
            for (int i = 8; i < ftyp.Length; i += 4)
            {
                string brand = Four(ftyp, i);
                Need(brand is "isom" or "iso2" or "avc1" or "mp41" or "mp42");
                avcBrand |= brand == "avc1";
            }
            Need(avcBrand);
            var free = Optional(top, "free");
            Need(free is null || free.Value.Length <= 4096);
            var mdat = One(top, "mdat");
            Need(mdat.Length > 0);
            var moov = Children(One(top, "moov"));
            Only(moov, "mvhd|trak|udta");
            var mvhd = One(moov, "mvhd");
            Full(mvhd, 0, 100);
            Need(U32(mvhd, 20) == 0x00010000 && U16(mvhd, 24) == 0x0100);
            Matrix(mvhd, 36);
            int movieScale = Scale(U32(mvhd, 12));
            long movieDuration = Duration(U32(mvhd, 16), movieScale);
            Need(movieDuration <= MaxSeconds * (long)movieScale);
            var tracks = moov.Where(b => b.Kind == "trak").ToArray();
            Need(tracks.Length == 2);
            var first = ReadTrack(tracks[0], mdat, movieScale, movieDuration);
            var second = ReadTrack(tracks[1], mdat, movieScale, movieDuration);
            Need(first.Id != second.Id && first.Audio != second.Audio);
            var video = first.Audio ? second : first;
            var audio = first.Audio ? first : second;
            var meta = Optional(moov, "udta");
            if (meta is not null) Metadata(meta.Value);
            // Every byte of the one mdat belongs to exactly one admitted local sample/chunk.
            // No overlap, alias, holes carrying other data or extra unreferenced payload.
            _ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            long previous = mdat.P;
            foreach (var range in _ranges)
            {
                Need(range.Start == previous);
                previous = range.End;
            }
            Need(previous == mdat.End);
            return new LocalEditorialPlaybackFacts(video.Width, video.Height, video.Samples,
                audio.SampleRate, audio.Channels, video.Timescale, video.Duration,
                TimeSpan.FromSeconds((double)movieDuration / movieScale));
        }

        private Track ReadTrack(Box box, Box mdat, int movieScale, long movieDuration)
        {
            var tr = Children(box);
            Only(tr, "tkhd|edts|mdia");
            var tkhd = One(tr, "tkhd");
            Need(tkhd.Length == 84 && U32(tkhd, 0) is 3 or 7);
            uint id = U32(tkhd, 12);
            Need(id > 0);
            long trackDuration = Duration(U32(tkhd, 20), movieScale);
            Need(Math.Abs(movieDuration - trackDuration) <= 1);
            Matrix(tkhd, 40);
            var md = Children(One(tr, "mdia"));
            Only(md, "mdhd|hdlr|minf");
            var mdhd = One(md, "mdhd");
            Full(mdhd, 0, 24);
            int timescale = Scale(U32(mdhd, 12));
            long duration = Duration(U32(mdhd, 16), timescale);
            var handler = One(md, "hdlr");
            Need(handler.Length is >= 24 and <= 280 && U32(handler, 0) == 0 && U32(handler, 4) == 0);
            string kind = Four(handler, 8);
            Need(kind is "vide" or "soun");
            Need(U32(handler, 12) == 0 && U32(handler, 16) == 0 && U32(handler, 20) == 0);
            bool audio = kind == "soun";
            Need(U16(tkhd, 36) == (audio ? 0x0100 : 0));
            var minf = Children(One(md, "minf"));
            Only(minf, audio ? "smhd|dinf|stbl" : "vmhd|dinf|stbl");
            Full(One(minf, audio ? "smhd" : "vmhd"), audio ? 0u : 1u, audio ? 8 : 12);
            DataReference(One(minf, "dinf"));
            var tables = Children(One(minf, "stbl"));
            Only(tables, audio ? "stsd|stts|stsc|stsz|stco|sgpd|sbgp" : "stsd|stts|stsc|stsz|stco|ctts|stss");
            var stsd = One(tables, "stsd");
            Need(stsd.Length >= 16 && U32(stsd, 0) == 0 && U32(stsd, 4) == 1);
            var entries = Children(stsd, 8);
            Need(entries.Count == 1 && entries[0].Kind == (audio ? "mp4a" : "avc1"));
            var entry = entries[0];
            // Exactly one self-contained data-reference index; no secondary reference.
            Need(U32(entry, 0) == 0 && U16(entry, 4) == 0 && U16(entry, 6) == 1);
            int width = 0, height = 0, sampleRate = 0, channels = 0;
            if (audio)
            {
                (sampleRate, channels) = AudioEntry(entry);
                Need(timescale == sampleRate && U32(tkhd, 76) == 0 && U32(tkhd, 80) == 0);
            }
            else
            {
                (width, height) = VideoEntry(entry);
                Need(U32(tkhd, 76) == (uint)width << 16 && U32(tkhd, 80) == (uint)height << 16);
            }
            var sizes = SampleSizes(One(tables, "stsz"), audio);
            int delta = SampleTimes(One(tables, "stts"), sizes.Length, duration, audio);
            int editStart = Edit(Optional(tr, "edts"), trackDuration);
            if (audio)
            {
                // Only an ordinary AAC priming/trailing trim, not an arbitrary edit program.
                long remaining = (duration - editStart) * movieScale - trackDuration * timescale;
                Need(editStart <= 4096 && remaining >= -timescale && remaining <= 2048L * movieScale + timescale);
                Roll(tables, sizes.Length);
            }
            else
            {
                Need(delta > 0 && timescale <= 120L * delta);
                VideoComposition(tables, sizes.Length, delta, timescale, editStart);
                Need(Math.Abs(duration * movieScale - trackDuration * timescale) <= timescale);
            }
            Chunks(One(tables, "stsc"), One(tables, "stco"), sizes, mdat);
            return new Track(id, audio, width, height, sizes.Length, timescale, duration, sampleRate, channels);
        }

        private void DataReference(Box dinf)
        {
            var list = Children(dinf);
            Only(list, "dref");
            var dref = One(list, "dref");
            Need(dref.Length >= 16 && U32(dref, 0) == 0 && U32(dref, 4) == 1);
            var refs = Children(dref, 8);
            Only(refs, "url ");
            // ISO self-contained bit, exactly four-byte fullbox body; URL/URN strings never accepted.
            Full(One(refs, "url "), 1, 4);
        }

        private (int Width, int Height) VideoEntry(Box entry)
        {
            Need(entry.Length >= 78 && U16(entry, 40) == 1 && U16(entry, 74) == 24);
            int w = U16(entry, 24), h = U16(entry, 26);
            Need(w is >= 2 and <= 4096 && h is >= 2 and <= 4096 && (w & 1) == 0 &&
                (h & 1) == 0 && (long)w * h <= 8388608);
            var items = Children(entry, 78);
            Only(items, "avcC|colr|pasp|btrt");
            AvcConfig(One(items, "avcC"));
            var pasp = Optional(items, "pasp");
            if (pasp is not null)
                Need(pasp.Value.Length == 8 && U32(pasp.Value, 0) == 1 && U32(pasp.Value, 4) == 1);
            var colr = Optional(items, "colr");
            if (colr is not null)
            {
                // Ordinary nclx/nclc integer colour metadata only, never embedded colour profiles.
                var c = colr.Value;
                Need((c.Length == 11 && Four(c, 0) == "nclx" && (U8(c, 10) & 0x7f) == 0) ||
                    (c.Length == 10 && Four(c, 0) == "nclc"));
                Need(U16(c, 4) <= 22 && U16(c, 6) <= 22 && U16(c, 8) <= 22);
            }
            Bitrate(items);
            return (w, h);
        }

        private void AvcConfig(Box b)
        {
            // Bounded AVCDecoderConfigurationRecord only: fixed four-byte sample lengths,
            // baseline/main/high, 8-bit 4:2:0 high-profile extension if present. This is not SPS decoding.
            Need(b.Length is >= 11 and <= 65536 && U8(b, 0) == 1);
            int profile = U8(b, 1), level = U8(b, 3);
            Need(profile is 66 or 77 or 100 && level is > 0 and <= 52 && U8(b, 4) == 0xff);
            int sps = U8(b, 5) & 31;
            Need((U8(b, 5) & 0xe0) == 0xe0 && sps is > 0 and <= 8);
            int pos = 6;
            for (int i = 0; i < sps; i++) Nal(b, ref pos, 7, profile, level);
            int pps = U8(b, pos++);
            Need(pps is > 0 and <= 8);
            for (int i = 0; i < pps; i++) Nal(b, ref pos, 8, profile, level);
            if (pos < b.Length)
            {
                Need(profile == 100 && b.Length - pos == 4 && U8(b, pos) == 0xfd &&
                    U8(b, pos + 1) == 0xf8 && U8(b, pos + 2) == 0xf8 && U8(b, pos + 3) == 0);
                pos += 4;
            }
            Need(pos == b.Length);
        }

        private void Nal(Box b, ref int pos, int type, int profile, int level)
        {
            int n = U16(b, pos);
            pos += 2;
            Need(n >= (type == 7 ? 4 : 2) && n <= b.Length - pos &&
                (U8(b, pos) & 0x9f) == type);
            if (type == 7) Need(U8(b, pos + 1) == profile && U8(b, pos + 3) == level);
            pos += n;
        }

        private (int SampleRate, int Channels) AudioEntry(Box entry)
        {
            Need(entry.Length >= 28 && U16(entry, 8) == 0 && U16(entry, 10) == 0 && U16(entry, 18) == 16);
            int chans = U16(entry, 16);
            uint fixedRate = U32(entry, 24);
            Need(chans is 1 or 2 && (fixedRate & 0xffff) == 0);
            int rate = (int)(fixedRate >> 16);
            var items = Children(entry, 28);
            Only(items, "esds|btrt");
            var esds = One(items, "esds");
            var (ascRate, ascChannels) = AacConfig(esds);
            Need(rate == ascRate && chans == ascChannels);
            Bitrate(items);
            return (rate, chans);
        }

        private static void Bitrate(List<Box> items)
        {
            var bitrate = Optional(items, "btrt");
            Need(bitrate is null || bitrate.Value.Length == 12);
        }

        private (int Start, int End) Descriptor(ref int pos, int end, byte tag)
        {
            Need(pos < end && bytes[pos++] == tag);
            int n = 0;
            bool terminated = false;
            for (int i = 0; i < 4; i++)
            {
                Need(pos < end);
                byte part = bytes[pos++];
                n = (n << 7) | (part & 127);
                if ((part & 128) == 0) { terminated = true; break; }
            }
            Need(terminated && n > 0 && n <= end - pos);
            int start = pos;
            pos += n;
            return (start, pos);
        }

        private (int Rate, int Channels) AacConfig(Box b)
        {
            Need(b.Length is >= 16 and <= 4096 && U32(b, 0) == 0);
            int p = b.P + 4;
            var es = Descriptor(ref p, b.End, 3);
            Need(p == b.End && es.End - es.Start >= 3 && bytes[es.Start + 2] == 0);
            // No dependency, URL or OCR ES descriptor flags. Fixed ordinary MPEG-4 AAC LC only.
            p = es.Start + 3;
            var decoder = Descriptor(ref p, es.End, 4);
            Need(decoder.End - decoder.Start >= 13 && bytes[decoder.Start] == 0x40 &&
                bytes[decoder.Start + 1] == 0x15);
            var sl = Descriptor(ref p, es.End, 6);
            Need(p == es.End && sl.End - sl.Start == 1 && bytes[sl.Start] == 2);
            p = decoder.Start + 13;
            var asc = Descriptor(ref p, decoder.End, 5);
            Need(p == decoder.End && asc.End - asc.Start is 2 or 5);
            byte a = bytes[asc.Start], c = bytes[asc.Start + 1];
            Need((a >> 3) == 2 && (c & 7) == 0);
            int frequency = ((a & 7) << 1) | (c >> 7);
            int channels = (c >> 3) & 15;
            Need(frequency is 3 or 4 && channels is 1 or 2);
            // Permitted FFmpeg AAC-LC sync extension: explicitly no SBR (not HE-AAC).
            if (asc.End - asc.Start == 5)
                Need(bytes[asc.Start + 2] == 0x56 && bytes[asc.Start + 3] == 0xe5 && bytes[asc.Start + 4] == 0);
            return (frequency == 3 ? 48000 : 44100, channels);
        }

        private int[] SampleSizes(Box b, bool audio)
        {
            Need(U32(b, 0) == 0);
            uint fixedSize = U32(b, 4), n = U32(b, 8);
            Need(n > 0 && n <= (audio ? MaxAudioSamples : MaxVideoFrames));
            Need(b.Length == 12L + (fixedSize == 0 ? 4L * n : 0L));
            var sizes = new int[(int)n];
            for (int i = 0; i < sizes.Length; i++)
            {
                uint size = fixedSize == 0 ? U32(b, 12 + 4 * i) : fixedSize;
                Need(size > 0 && size <= (audio ? 65536 : 8 * 1024 * 1024));
                sizes[i] = (int)size;
            }
            return sizes;
        }

        private int SampleTimes(Box b, int samples, long duration, bool audio)
        {
            Need(U32(b, 0) == 0);
            int rows = Rows(b, 4, 8, samples);
            long count = 0, sum = 0;
            uint first = U32(b, 12);
            for (int i = 0; i < rows; i++)
            {
                uint n = U32(b, 8 + 8 * i), d = U32(b, 12 + 8 * i);
                Need(n > 0 && n <= samples - count && d > 0 && d <= 1000000);
                if (audio) Need(d == 1024 || i == rows - 1 && n == 1 && d < 1024);
                else Need(d == first);
                count += n;
                sum += n * (long)d;
            }
            Need(count == samples && sum == duration);
            return (int)first;
        }

        private int Edit(Box? edts, long trackDuration)
        {
            if (edts is null) return 0;
            var list = Children(edts.Value);
            Only(list, "elst");
            var b = One(list, "elst");
            // A single non-empty rate-1 ordinary edit, not arbitrary timeline/composition instructions.
            Full(b, 0, 20);
            uint mediaTime = U32(b, 12);
            Need(U32(b, 4) == 1 && U32(b, 8) == trackDuration &&
                mediaTime <= int.MaxValue && U32(b, 16) == 0x00010000);
            return (int)mediaTime;
        }

        private void VideoComposition(List<Box> tables, int samples, int delta, int timescale, int editStart)
        {
            var pts = new long[samples];
            for (int i = 0; i < samples; i++) pts[i] = i * (long)delta;
            var ctts = Optional(tables, "ctts");
            if (ctts is not null)
            {
                var b = ctts.Value;
                uint version = U32(b, 0);
                Need(version is 0 or 0x01000000);
                int rows = Rows(b, 4, 8, samples), index = 0;
                for (int i = 0; i < rows; i++)
                {
                    uint n = U32(b, 8 + 8 * i), raw = U32(b, 12 + 8 * i);
                    long offset = version == 0 ? raw : unchecked((int)raw);
                    Need(n > 0 && n <= samples - index && Math.Abs(offset) <= 2L * timescale);
                    for (int j = 0; j < n; j++) pts[index++] += offset;
                }
                Need(index == samples);
            }
            Array.Sort(pts);
            // Presentation reorder is permitted, but timestamps must be unique, complete and
            // exactly cover the one declared edit (movie timescale rounding checked by caller).
            for (int i = 0; i < samples; i++) Need(pts[i] == editStart + i * (long)delta);
            var stss = Optional(tables, "stss");
            if (stss is not null)
            {
                var b = stss.Value;
                Need(U32(b, 0) == 0 && U32(b, 8) == 1);
                int rows = Rows(b, 4, 4, samples);
                uint previous = 0;
                for (int i = 0; i < rows; i++)
                {
                    uint n = U32(b, 8 + 4 * i);
                    Need(n > previous && n <= samples);
                    previous = n;
                }
            }
        }

        private void Roll(List<Box> tables, int samples)
        {
            var sgpd = Optional(tables, "sgpd");
            var sbgp = Optional(tables, "sbgp");
            Need(sgpd.HasValue == sbgp.HasValue);
            if (sgpd is null || sbgp is null) return;
            var d = sgpd.Value;
            Full(d, 0x01000000, 18);
            int roll = unchecked((short)U16(d, 16));
            Need(Four(d, 4) == "roll" && U32(d, 8) == 2 && U32(d, 12) == 1 && roll is >= -32 and <= 0);
            var g = sbgp.Value;
            Need(U32(g, 0) == 0 && Four(g, 4) == "roll");
            int rows = Rows(g, 8, 8, samples);
            long count = 0;
            for (int i = 0; i < rows; i++)
            {
                uint n = U32(g, 12 + 8 * i), group = U32(g, 16 + 8 * i);
                Need(n > 0 && n <= samples - count && group <= 1);
                count += n;
            }
            Need(count == samples);
        }

        private void Chunks(Box stsc, Box stco, int[] sizes, Box mdat)
        {
            Need(U32(stco, 0) == 0 && U32(stsc, 0) == 0);
            int chunks = Rows(stco, 4, 4, sizes.Length);
            int rows = Rows(stsc, 4, 12, chunks);
            uint prior = 0;
            for (int i = 0; i < rows; i++)
            {
                uint first = U32(stsc, 8 + 12 * i), per = U32(stsc, 12 + 12 * i);
                Need(first > prior && first <= chunks && (i != 0 || first == 1) &&
                    per > 0 && per <= sizes.Length && U32(stsc, 16 + 12 * i) == 1);
                prior = first;
            }
            int sample = 0, group = 0;
            long priorEnd = mdat.P;
            for (int i = 1; i <= chunks; i++)
            {
                if (group + 1 < rows && U32(stsc, 8 + 12 * (group + 1)) == i) group++;
                uint per = U32(stsc, 12 + 12 * group);
                Need(per <= sizes.Length - sample);
                long start = U32(stco, 4 + 4 * i), size = 0;
                for (int j = 0; j < per; j++) size += sizes[sample++];
                long end = start + size;
                Need(start >= priorEnd && start >= mdat.P && end <= mdat.End && end > start);
                priorEnd = end;
                _ranges.Add(new Range(start, end));
            }
            Need(sample == sizes.Length);
        }

        private void Metadata(Box udta)
        {
            // Only the ordinary local MP4 encoder tag. Arbitrary metadata/locations/DRM/attachments are unsupported.
            var outer = Children(udta);
            Only(outer, "meta");
            var meta = One(outer, "meta");
            Need(U32(meta, 0) == 0);
            var parts = Children(meta, 4);
            Only(parts, "hdlr|ilst");
            var hdlr = One(parts, "hdlr");
            Need(hdlr.Length is >= 24 and <= 280 && U32(hdlr, 0) == 0 && U32(hdlr, 4) == 0 &&
                Four(hdlr, 8) == "mdir" && Four(hdlr, 12) == "appl" && U32(hdlr, 16) == 0 && U32(hdlr, 20) == 0);
            const string encoderTag = "\u00a9too";
            var tags = Children(One(parts, "ilst"));
            Only(tags, encoderTag);
            var datum = Children(One(tags, encoderTag));
            Only(datum, "data");
            var value = One(datum, "data");
            Need(value.Length is > 8 and <= 264 && U32(value, 0) == 1 && U32(value, 4) == 0);
            for (int i = 8; i < value.Length; i++) Need(U8(value, i) is >= 32 and <= 126);
        }
    }
}
