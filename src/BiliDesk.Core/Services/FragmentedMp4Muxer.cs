using System.Buffers.Binary;
using System.Text;

namespace BiliDesk.Services;

/// <summary>Combines unencrypted, moof-relative single-track DASH fragments without touching samples.</summary>
internal static class FragmentedMp4Muxer
{
    private readonly record struct Box(int Offset, int Header, int Length, string Type)
    {
        public int Body => Offset + Header;
        public int End => Offset + Length;
    }

    private static uint Read(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
    private static void Write(byte[] bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset, 4), value);

    private static List<Box> Parse(byte[] bytes, int start, int end)
    {
        var boxes = new List<Box>();
        while (start < end)
        {
            if (end - start < 8) throw new InvalidDataException("Incomplete MP4 box");
            long length = Read(bytes, start);
            int header = length == 1 ? 16 : 8;
            if (end - start < header) throw new InvalidDataException("Incomplete MP4 box header");
            if (length == 1) length = checked((long)BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(start + 8, 8)));
            if (length < header || length > end - start) throw new InvalidDataException("Invalid MP4 box size");
            boxes.Add(new(start, header, (int)length, Encoding.ASCII.GetString(bytes, start + 4, 4)));
            start += (int)length;
        }
        return boxes;
    }
    private static Box One(IEnumerable<Box> boxes, string type)
    {
        var matches = boxes.Where(b => b.Type == type).Take(2).ToArray();
        if (matches.Length != 1) throw new InvalidDataException($"Expected one MP4 {type} box");
        return matches[0];
    }
    private static List<Box> Children(byte[] bytes, Box box) => Parse(bytes, box.Body, box.End);
    private static byte[] Copy(byte[] bytes, Box box) => bytes.AsSpan(box.Offset, box.Length).ToArray();
    private static byte[] Wrap(string type, params byte[][] parts)
    {
        var result = new byte[checked(8 + parts.Sum(p => p.Length))];
        Write(result, 0, (uint)result.Length);
        Encoding.ASCII.GetBytes(type, result.AsSpan(4, 4));
        int offset = 8;
        foreach (var p in parts) { p.CopyTo(result, offset); offset += p.Length; }
        return result;
    }

    public static byte[] Initialization(byte[] video, byte[] audio)
    {
        var vTop = Parse(video, 0, video.Length);
        var aTop = Parse(audio, 0, audio.Length);
        var v = Children(video, One(vTop, "moov"));
        var a = Children(audio, One(aTop, "moov"));
        var vTrack = Copy(video, One(v, "trak"));
        var aTrack = Copy(audio, One(a, "trak"));
        var vTrex = Copy(video, One(Children(video, One(v, "mvex")), "trex"));
        var aTrex = Copy(audio, One(Children(audio, One(a, "mvex")), "trex"));
        if (vTrex.Length != 32 || aTrex.Length != 32) throw new InvalidDataException("Unexpected MP4 trex size");
        NormalizeTrack(vTrack, Read(vTrex, 12), 1);
        NormalizeTrack(aTrack, Read(aTrex, 12), 2);
        Write(vTrex, 12, 1);
        Write(aTrex, 12, 2);
        Mp4Index.RewriteHev1ToHvc1(vTrack);
        var mvhd = Copy(video, One(v, "mvhd"));
        if (mvhd.Length < 108) throw new InvalidDataException("Truncated MP4 movie header");
        Write(mvhd, mvhd.Length - 4, 3); // next_track_ID
        using var output = new MemoryStream();
        output.Write(Copy(video, One(vTop, "ftyp")));
        output.Write(Wrap("moov", mvhd, vTrack, aTrack, Wrap("mvex", vTrex, aTrex)));
        return output.ToArray();
    }

    private static void NormalizeTrack(byte[] track, uint originalId, uint id)
    {
        var tkhd = One(Children(track, One(Parse(track, 0, track.Length), "trak")), "tkhd");
        if (tkhd.End - tkhd.Body < 24 || track[tkhd.Body] > 1) throw new InvalidDataException("Invalid MP4 track header");
        int offset = tkhd.Body + (track[tkhd.Body] == 1 ? 20 : 12);
        if (Read(track, offset) != originalId) throw new InvalidDataException("MP4 track ID mismatch");
        Write(track, offset, id);
    }

    private readonly record struct Piece(byte[] Track, int RunOffset, int SampleOffset, Box Media);

    private static Piece ReadPiece(byte[] bytes, uint trackId)
    {
        var top = Parse(bytes, 0, bytes.Length);
        var moof = One(top, "moof");
        var mdat = One(top, "mdat");
        var track = Copy(bytes, One(Children(bytes, moof), "traf"));
        var children = Children(track, One(Parse(track, 0, track.Length), "traf"));
        var tfhd = One(children, "tfhd");
        _ = One(children, "tfdt");
        var trun = One(children, "trun");
        if (children.Any(b => b.Type is "saio" or "senc" or "saiz") || tfhd.End - tfhd.Body < 8 || trun.End - trun.Body < 12 ||
            (Read(track, tfhd.Body) & 0x020001) != 0x020000 || (Read(track, trun.Body) & 1) == 0)
            throw new InvalidDataException("Unsupported MP4 fragment offsets or encryption");
        int runOffset = trun.Body + 8;
        int sampleOffset = checked(moof.Offset + (int)Read(track, runOffset) - mdat.Body);
        if (sampleOffset < 0 || sampleOffset >= mdat.End - mdat.Body) throw new InvalidDataException("MP4 samples lie outside mdat");
        Write(track, tfhd.Body + 4, trackId);
        return new(track, runOffset, sampleOffset, mdat);
    }

    public static async Task WriteSegment(Stream output, byte[] video, byte[] audio, int sequence, CancellationToken token, Action<long> setLength)
    {
        var v = ReadPiece(video, 1);
        var a = ReadPiece(audio, 2);
        int vSize = v.Media.End - v.Media.Body, aSize = a.Media.End - a.Media.Body;
        var mfhd = new byte[8];
        Write(mfhd, 4, checked((uint)sequence));
        int start = checked(8 + 16 + v.Track.Length + a.Track.Length + 8);
        Write(v.Track, v.RunOffset, checked((uint)(start + v.SampleOffset)));
        Write(a.Track, a.RunOffset, checked((uint)(start + vSize + a.SampleOffset)));
        var moof = Wrap("moof", Wrap("mfhd", mfhd), v.Track, a.Track);
        var mdat = new byte[8];
        Write(mdat, 0, checked((uint)(8 + vSize + aSize)));
        "mdat"u8.CopyTo(mdat.AsSpan(4));
        setLength((long)moof.Length + 8 + vSize + aSize);
        await output.WriteAsync(moof, token);
        await output.WriteAsync(mdat, token);
        await output.WriteAsync(video.AsMemory(v.Media.Body, vSize), token);
        await output.WriteAsync(audio.AsMemory(a.Media.Body, aSize), token);
    }
}
