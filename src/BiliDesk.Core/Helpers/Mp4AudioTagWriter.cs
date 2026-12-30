using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BiliDesk.Helpers;

/// <summary>写入音频 MP4(m4a) 的 iTunes 标签数据。</summary>
public sealed class Mp4AudioTags
{
    /// <summary>©nam 曲名</summary>
    public string Title { get; init; } = "";

    /// <summary>©ART 艺术家(UP 主昵称)</summary>
    public string Artist { get; init; } = "";

    /// <summary>©alb 专辑(一般用主视频标题)</summary>
    public string Album { get; init; } = "";

    /// <summary>©day 年份(如 "2026", 空 = 不写)</summary>
    public string Year { get; init; } = "";

    /// <summary>©cmt 备注(B 站原视频链接)</summary>
    public string Comment { get; init; } = "";

    /// <summary>trkn 曲目号(&gt;0 才写; 分 P 序号)</summary>
    public int TrackNumber { get; init; }

    /// <summary>trkn 总曲目数(0 = 不写总数)</summary>
    public int TrackCount { get; init; }

    /// <summary>covr 封面字节(JPEG 或 PNG; 其它格式会被忽略)</summary>
    public byte[]? CoverBytes { get; init; }
}

/// <summary>
/// 纯 C# 生成 MP4 音频标签盒(<c>moov/udta/meta/ilst</c>), 不依赖外部库。
/// </summary>
public static class Mp4AudioTagWriter
{
    private static readonly byte[] TextDataType = { 0, 0, 0, 1 };
    private static readonly byte[] JpegDataType = { 0, 0, 0, 13 };
    private static readonly byte[] PngDataType = { 0, 0, 0, 14 };
    private static readonly byte[] Zero4 = new byte[4];

    private static readonly byte[] TypeNam = { 0xA9, (byte)'n', (byte)'a', (byte)'m' };
    private static readonly byte[] TypeArt = { 0xA9, (byte)'A', (byte)'R', (byte)'T' };
    private static readonly byte[] TypeAlb = { 0xA9, (byte)'a', (byte)'l', (byte)'b' };
    private static readonly byte[] TypeDay = { 0xA9, (byte)'d', (byte)'a', (byte)'y' };
    private static readonly byte[] TypeCmt = { 0xA9, (byte)'c', (byte)'m', (byte)'t' };
    private static readonly byte[] TypeTrkn = { (byte)'t', (byte)'r', (byte)'k', (byte)'n' };
    private static readonly byte[] TypeCovr = { (byte)'c', (byte)'o', (byte)'v', (byte)'r' };

    public static byte[]? BuildMetadataUdta(Mp4AudioTags? tags)
    {
        if (tags == null) return null;

        var items = new List<byte[]>();
        AddTextItem(items, TypeNam, tags.Title);
        AddTextItem(items, TypeArt, tags.Artist);
        AddTextItem(items, TypeAlb, tags.Album);
        AddTextItem(items, TypeDay, tags.Year);
        AddTextItem(items, TypeCmt, tags.Comment);

        if (tags.TrackNumber > 0)
        {
            var payload = new byte[8];
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2, 2), (ushort)Math.Min(tags.TrackNumber, ushort.MaxValue));
            if (tags.TrackCount > 0)
                BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(4, 2), (ushort)Math.Min(tags.TrackCount, ushort.MaxValue));
            items.Add(BuildItem(TypeTrkn, Zero4, payload));
        }

        if (TryClassifyCover(tags.CoverBytes, out var coverType, out var coverPayload))
            items.Add(BuildItem(TypeCovr, coverType, coverPayload));

        if (items.Count == 0) return null;

        var ilstPayload = Concat(items);
        var ilst = MakeBox(Ascii("ilst"), ilstPayload);
        var hdlr = BuildHdlr();
        var meta = MakeBox(Ascii("meta"), Concat(new byte[4], hdlr, ilst));
        return MakeBox(Ascii("udta"), meta);
    }

    private static void AddTextItem(List<byte[]> into, byte[] type4, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var payload = Encoding.UTF8.GetBytes(text.Trim());
        into.Add(BuildItem(type4, TextDataType, payload));
    }

    private static bool TryClassifyCover(byte[]? cover, out byte[] type, out byte[] payload)
    {
        type = Array.Empty<byte>();
        payload = Array.Empty<byte>();
        if (cover == null || cover.Length < 8) return false;

        if (cover[0] == 0xFF && cover[1] == 0xD8 && cover[2] == 0xFF)
        {
            type = JpegDataType;
            payload = cover;
            return true;
        }
        if (cover[0] == 0x89 && cover[1] == 0x50 && cover[2] == 0x4E && cover[3] == 0x47 &&
            cover[4] == 0x0D && cover[5] == 0x0A && cover[6] == 0x1A && cover[7] == 0x0A)
        {
            type = PngDataType;
            payload = cover;
            return true;
        }
        return false;
    }

    private static byte[] BuildItem(byte[] itemType, byte[] dataType, byte[] payload)
    {
        var dataBox = MakeBox(Ascii("data"), Concat(dataType, Zero4, payload));
        return MakeBox(itemType, dataBox);
    }

    private static byte[] BuildHdlr()
    {
        var nameBytes = Encoding.ASCII.GetBytes("Apple\0");
        var hdlrPayload = new byte[4 + 4 + 4 + 12 + nameBytes.Length];
        Encoding.ASCII.GetBytes("mdir").CopyTo(hdlrPayload, 8);
        nameBytes.CopyTo(hdlrPayload, 24);
        return MakeBox(Ascii("hdlr"), hdlrPayload);
    }

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    private static byte[] MakeBox(byte[] type4, byte[] payload)
    {
        var box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        type4.CopyTo(box, 4);
        payload.CopyTo(box, 8);
        return box;
    }

    private static byte[] Concat(List<byte[]> parts) => Concat(parts.ToArray());

    private static byte[] Concat(params byte[][] parts)
    {
        using var ms = new MemoryStream();
        foreach (var p in parts)
            if (p != null && p.Length > 0) ms.Write(p, 0, p.Length);
        return ms.ToArray();
    }
}
