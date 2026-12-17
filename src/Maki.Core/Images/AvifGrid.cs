using System.Buffers;
using System.Buffers.Binary;
using Maki.Core.Io;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Images;

/// <summary>Tile layout for a standard ISO/IEC 23008-12 AVIF grid item.</summary>
internal readonly record struct AvifGridPlan(int Cols, int Rows, int TileWidth, int TileHeight)
{
    public long TilePixels => (long)TileWidth * TileHeight;
}

/// <summary>
/// Encodes large or tall pages as a standard AVIF <c>grid</c> derived image item (ISO/IEC 23008-12 / MIAF).
/// libvips's <c>heifsave</c> encodes a whole frame at once, so libaom allocates up to ~50 bytes per pixel
/// across the full page (over 500 MB on a 14 MP webtoon strip). Tiling into uniform AV1 grid items keeps
/// libaom's working set bounded to one tile while streaming rows top-to-bottom through a single libvips region.
/// </summary>
internal static class AvifGrid
{
    internal const int MaxSingleFrameEdge = 4096;
    internal const long MaxSingleFramePixels = 5_000_000;
    internal const int MaxTileEdge = 2560;
    internal const long MaxTilePixels = 2_500_000;
    private const int MinTileEdge = 64;
    private const int MaxGridAxis = 256;
    private const int MaxTileCount = ushort.MaxValue - 1;
    private const int LoaderOverheadBytesPerPixel = 5;
    private const int GridOverheadMegabytes = 20;

    /// <summary>
    /// Computes the uniform grid tile layout for an image of <paramref name="width"/> by
    /// <paramref name="height"/>, or null when a single AV1 frame should be used.
    /// MIAF 7.3.11.4.2 requires even output dimensions for 4:2:0 grids, so odd dimensions stay single-frame.
    /// </summary>
    internal static AvifGridPlan? Plan(int width, int height)
    {
        if (width < MinTileEdge || height < MinTileEdge || (width & 1) != 0 || (height & 1) != 0)
        {
            return null;
        }

        if (width <= MaxSingleFrameEdge && height <= MaxSingleFrameEdge && (long)width * height <= MaxSingleFramePixels)
        {
            return null;
        }

        var cols = (width + MaxTileEdge - 1) / MaxTileEdge;
        var rows = (height + MaxTileEdge - 1) / MaxTileEdge;
        while ((double)width / cols * ((double)height / rows) > MaxTilePixels)
        {
            if ((double)width / cols >= (double)height / rows && cols < MaxGridAxis)
            {
                cols++;
            }
            else if (rows < MaxGridAxis)
            {
                rows++;
            }
            else
            {
                break;
            }
        }

        // Align multi-tile axes to 16 px (matches JPEG 4:2:0 MCUs and PNG strips); single-axis dims are already even.
        var tileW = cols == 1 ? width : Math.Max(MinTileEdge, AlignUp((width + cols - 1) / cols, 16));
        var tileH = rows == 1 ? height : Math.Max(MinTileEdge, AlignUp((height + rows - 1) / rows, 16));

        // Ensure no trailing tile lies completely outside the output canvas (MIAF 7.3.11.4.2).
        while (cols > 1 && (long)(cols - 1) * tileW >= width) cols--;
        while (rows > 1 && (long)(rows - 1) * tileH >= height) rows--;

        if (cols > MaxGridAxis || rows > MaxGridAxis || (cols == 1 && rows == 1) || (long)cols * rows > MaxTileCount)
        {
            return null;
        }

        return new AvifGridPlan(cols, rows, tileW, tileH);
    }

    /// <summary>
    /// Peak memory estimate in megabytes for encoding an image of this shape as AVIF.
    /// Covers libaom's tile working set, any multi-column row band, and worst-case full-frame loader
    /// buffers (progressive JPEG, interlaced PNG, or EXIF-rotated random access).
    /// </summary>
    internal static long EstimatedPeakMegabytes(int width, int height, int bands, int bytesPerPixel, int overheadMegabytes)
    {
        var hasAlpha = bands is 2 or 4;
        if (hasAlpha || Plan(width, height) is not { } plan)
        {
            return (long)width * height * bytesPerPixel / (1 << 20) + overheadMegabytes;
        }

        var tileBytes = plan.TilePixels * bytesPerPixel;
        var bandBytes = plan.Cols > 1 ? (long)width * plan.TileHeight * Math.Max(bands, 1) : 0;
        var loaderBytes = (long)width * height * LoaderOverheadBytesPerPixel;
        return (tileBytes + bandBytes + loaderBytes) / (1 << 20) + Math.Max(overheadMegabytes, GridOverheadMegabytes);
    }

    /// <summary>
    /// Largest height (up to <paramref name="maxPieceHeight"/>) of an untiled single-frame AVIF piece for
    /// <paramref name="width"/>, so split-page weighting covers the heaviest legal piece even when a taller
    /// piece would cross into grid tiling.
    /// </summary>
    internal static int MaxUntiledHeight(int width, int maxPieceHeight)
    {
        if (width <= 0 || maxPieceHeight <= 0) return 0;
        var byPixels = (int)Math.Min(maxPieceHeight, MaxSingleFramePixels / width);
        return Math.Min(byPixels, MaxSingleFrameEdge);
    }

    /// <summary>
    /// Attempts to encode <paramref name="image"/> as a tiled AVIF <c>grid</c>, returning null when the
    /// image should be encoded as a single frame (below threshold, odd dimensions, alpha channel, or
    /// mismatched codec configuration across tiles).
    /// </summary>
    internal static byte[]? TryEncode(VipsImage image, int quality, int effort)
    {
        if (image.HasAlpha() || Plan(image.Width, image.Height) is not { } plan)
        {
            return null;
        }

        using var payloads = PooledStreams.Get("AvifGrid.Payloads");
        var payloadLengths = new int[plan.Rows * plan.Cols];
        TileHeader? firstHeader = null;
        var tileIndex = 0;

        for (var r = 0; r < plan.Rows; r++)
        {
            var y = r * plan.TileHeight;
            var cropH = Math.Min(plan.TileHeight, image.Height - y);
            // Materialize one row band in native memory (freed immediately on Dispose, zero LOH) so each
            // tile's HeifsaveBuffer never pulls from the sequential loader out of order.
            using var bandCrop = image.Crop(0, y, image.Width, cropH);
            using var rowImage = bandCrop.CopyMemory();

            for (var c = 0; c < plan.Cols; c++)
            {
                var x = c * plan.TileWidth;
                var cropW = Math.Min(plan.TileWidth, image.Width - x);
                using var cropped = plan.Cols > 1 ? rowImage.Crop(x, 0, cropW, cropH) : null;
                var slice = cropped ?? rowImage;
                using var padded = cropW < plan.TileWidth || cropH < plan.TileHeight
                    ? slice.Embed(0, 0, plan.TileWidth, plan.TileHeight, extend: Enums.Extend.Copy)
                    : null;
                var tileImage = padded ?? slice;

                var keep = r == 0 && c == 0 ? Enums.ForeignKeep.Icc : Enums.ForeignKeep.None;
                var avif = tileImage.HeifsaveBuffer(q: quality, bitdepth: 8, compression: Enums.ForeignHeifCompression.Av1,
                    effort: effort, keep: keep);
                var parsed = ParseSingleAvif(avif);

                if (firstHeader is null)
                {
                    firstHeader = parsed.ToHeader(avif);
                }
                else if (!TileConfigMatches(firstHeader.Value, avif, parsed))
                {
                    return null;
                }

                payloads.Write(avif, parsed.Payload.Offset, parsed.Payload.Length);
                payloadLengths[tileIndex++] = parsed.Payload.Length;
            }
        }

        return MuxGrid(image.Width, image.Height, plan, firstHeader!.Value, payloadLengths, payloads);
    }

    /// <summary>
    /// Whether the primary item of an AVIF file is a <c>grid</c>, read from the <c>meta</c> box alone.
    /// Firefox decodes no grid image, so the reader sends such a page to it as WebP.
    /// </summary>
    internal static bool IsGrid(ReadOnlySpan<byte> data)
    {
        try
        {
            var pos = 0;
            while (pos + 8 <= data.Length)
            {
                var (end, headerLen) = ReadBoxHeader(data, pos, data.Length);
                if (data.Slice(pos + 4, 4).SequenceEqual("meta"u8))
                {
                    return PrimaryIsGrid(data, pos + headerLen + 4, end);
                }

                pos = end;
            }
        }
        catch (InvalidDataException)
        {
        }

        return false;
    }

    /// <summary>
    /// Displayed width and height of an AVIF file's primary image from its <c>meta</c> box alone, applying
    /// <c>irot</c> rotation and returning null when a <c>clap</c> crop or incomplete metadata leaves the
    /// displayed size uncertain.
    /// </summary>
    internal static (int Width, int Height)? TryDisplayedSize(ReadOnlySpan<byte> data)
    {
        try
        {
            var pos = 0;
            while (pos + 8 <= data.Length)
            {
                var (end, headerLen) = ReadBoxHeader(data, pos, data.Length);
                if (data.Slice(pos + 4, 4).SequenceEqual("meta"u8))
                {
                    var bodyStart = pos + headerLen + 4;
                    if (bodyStart >= end) return null;
                    var (w, h) = PrimaryDisplayedDimensions(data, bodyStart, end);
                    return w > 0 && h > 0 ? (w, h) : null;
                }

                pos = end;
            }
        }
        catch (InvalidDataException)
        {
        }

        return null;
    }

    private const int MaxStreamMetaBoxBytes = 4 * 1024 * 1024;

    internal readonly record struct AvifInfo(bool IsGrid, int Width, int Height, bool Unknown = false);

    internal static bool IsGrid(Stream stream)
    {
        var info = Inspect(stream);
        return info.IsGrid || info.Unknown;
    }

    internal static AvifInfo Inspect(Stream stream)
    {
        if (!stream.CanSeek)
        {
            return new AvifInfo(false, 0, 0, Unknown: true);
        }

        var startPos = stream.Position;
        var limit = stream.Length;
        Span<byte> header = stackalloc byte[16];
        try
        {
            var pos = startPos;
            while (pos + 8 <= limit)
            {
                stream.Position = pos;
                if (stream.ReadAtLeast(header[..8], 8, throwOnEndOfStream: false) < 8)
                {
                    return default;
                }

                var size32 = BinaryPrimitives.ReadUInt32BigEndian(header);
                var headerLen = 8;
                ulong boxSize;
                if (size32 == 0)
                {
                    boxSize = (ulong)(limit - pos);
                }
                else if (size32 == 1)
                {
                    if (pos + 16 > limit || stream.ReadAtLeast(header.Slice(8, 8), 8, throwOnEndOfStream: false) < 8)
                    {
                        return default;
                    }

                    boxSize = BinaryPrimitives.ReadUInt64BigEndian(header.Slice(8, 8));
                    headerLen = 16;
                }
                else
                {
                    boxSize = size32;
                }

                if (boxSize < (ulong)headerLen || boxSize > (ulong)(limit - pos))
                {
                    return default;
                }

                var end = pos + (long)boxSize;
                if (header.Slice(4, 4).SequenceEqual("meta"u8))
                {
                    var bodyStart = pos + headerLen + 4;
                    var bodyLen = end - bodyStart;
                    if (bodyLen <= 0)
                    {
                        return default;
                    }

                    if (bodyLen > MaxStreamMetaBoxBytes)
                    {
                        return new AvifInfo(false, 0, 0, Unknown: true);
                    }

                    stream.Position = bodyStart;
                    var rented = ArrayPool<byte>.Shared.Rent((int)bodyLen);
                    try
                    {
                        var read = stream.ReadAtLeast(rented.AsSpan(0, (int)bodyLen), (int)bodyLen, throwOnEndOfStream: false);
                        var meta = rented.AsSpan(0, read);
                        var isGrid = PrimaryIsGrid(meta, 0, read);
                        var (w, h) = (0, 0);
                        try
                        {
                            (w, h) = PrimaryDisplayedDimensions(meta, 0, read);
                        }
                        catch (InvalidDataException)
                        {
                        }

                        return new AvifInfo(isGrid, w, h);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }

                pos = end;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
        }
        finally
        {
            stream.Position = startPos;
        }

        return default;
    }

    private enum PropertyKind : byte { Other, Ispe, Irot, Clap, Invalid }

    private readonly record struct ItemProperty(PropertyKind Kind, int A = 0, int B = 0);

    private static (int Width, int Height) PrimaryDisplayedDimensions(ReadOnlySpan<byte> meta, int start, int end)
    {
        uint? primary = null;
        var iprpStart = -1;
        var iprpEnd = -1;
        for (var pos = start; pos + 8 <= end;)
        {
            var (boxEnd, headerLen) = ReadBoxHeader(meta, pos, end);
            var type = meta.Slice(pos + 4, 4);
            var body = pos + headerLen;
            if (type.SequenceEqual("pitm"u8) && body + 4 <= boxEnd)
            {
                primary = meta[body] == 0
                    ? body + 6 <= boxEnd ? BinaryPrimitives.ReadUInt16BigEndian(meta.Slice(body + 4, 2)) : null
                    : body + 8 <= boxEnd ? BinaryPrimitives.ReadUInt32BigEndian(meta.Slice(body + 4, 4)) : null;
            }
            else if (type.SequenceEqual("iprp"u8))
            {
                iprpStart = body;
                iprpEnd = boxEnd;
            }

            pos = boxEnd;
        }

        if (primary is not { } primaryId || iprpStart < 0)
        {
            return (0, 0);
        }

        List<ItemProperty>? props = null;
        for (var p = iprpStart; p + 8 <= iprpEnd;)
        {
            var (boxEnd, headerLen) = ReadBoxHeader(meta, p, iprpEnd);
            if (meta.Slice(p + 4, 4).SequenceEqual("ipco"u8))
            {
                props = [];
                for (var q = p + headerLen; q + 8 <= boxEnd;)
                {
                    var (propEnd, propHeader) = ReadBoxHeader(meta, q, boxEnd);
                    var propType = meta.Slice(q + 4, 4);
                    var propBody = q + propHeader;
                    if (propType.SequenceEqual("ispe"u8))
                    {
                        if (propBody + 12 <= propEnd)
                        {
                            var w = BinaryPrimitives.ReadUInt32BigEndian(meta.Slice(propBody + 4, 4));
                            var h = BinaryPrimitives.ReadUInt32BigEndian(meta.Slice(propBody + 8, 4));
                            props.Add(w is > 0 and <= int.MaxValue && h is > 0 and <= int.MaxValue
                                ? new ItemProperty(PropertyKind.Ispe, (int)w, (int)h)
                                : new ItemProperty(PropertyKind.Invalid));
                        }
                        else
                        {
                            props.Add(new ItemProperty(PropertyKind.Invalid));
                        }
                    }
                    else if (propType.SequenceEqual("irot"u8))
                    {
                        props.Add(propBody + 1 <= propEnd
                            ? new ItemProperty(PropertyKind.Irot, meta[propBody] & 0x03)
                            : new ItemProperty(PropertyKind.Invalid));
                    }
                    else if (propType.SequenceEqual("clap"u8))
                    {
                        props.Add(new ItemProperty(PropertyKind.Clap));
                    }
                    else
                    {
                        props.Add(new ItemProperty(PropertyKind.Other));
                    }

                    q = propEnd;
                }
            }

            p = boxEnd;
        }

        if (props is null || props.Count == 0)
        {
            return (0, 0);
        }

        var hasIspe = false;
        var width = 0;
        var height = 0;
        var quarterTurns = 0;

        for (var p = iprpStart; p + 8 <= iprpEnd;)
        {
            var (boxEnd, headerLen) = ReadBoxHeader(meta, p, iprpEnd);
            if (meta.Slice(p + 4, 4).SequenceEqual("ipma"u8))
            {
                var body = p + headerLen;
                if (body + 8 > boxEnd) return (0, 0);
                var version = meta[body];
                var largeIndex = (meta[body + 3] & 1) != 0;
                var entryCount = BinaryPrimitives.ReadUInt32BigEndian(meta.Slice(body + 4, 4));
                var cursor = body + 8;
                var idLen = version < 1 ? 2 : 4;
                var assocLen = largeIndex ? 2 : 1;

                for (uint e = 0; e < entryCount; e++)
                {
                    if (cursor + idLen + 1 > boxEnd) return (0, 0);
                    var itemId = idLen == 4
                        ? BinaryPrimitives.ReadUInt32BigEndian(meta.Slice(cursor, 4))
                        : BinaryPrimitives.ReadUInt16BigEndian(meta.Slice(cursor, 2));
                    cursor += idLen;
                    var assocCount = meta[cursor++];
                    var assocBytes = assocCount * assocLen;
                    if (cursor + assocBytes > boxEnd) return (0, 0);

                    if (itemId == primaryId)
                    {
                        for (var a = 0; a < assocCount; a++)
                        {
                            var propIndex = largeIndex
                                ? BinaryPrimitives.ReadUInt16BigEndian(meta.Slice(cursor, 2)) & 0x7FFF
                                : meta[cursor] & 0x7F;
                            cursor += assocLen;
                            if (propIndex == 0 || propIndex > props.Count) return (0, 0);
                            var prop = props[propIndex - 1];
                            switch (prop.Kind)
                            {
                                case PropertyKind.Ispe:
                                    if (hasIspe && (width != prop.A || height != prop.B)) return (0, 0);
                                    width = prop.A;
                                    height = prop.B;
                                    hasIspe = true;
                                    break;
                                case PropertyKind.Irot:
                                    quarterTurns = (quarterTurns + prop.A) & 3;
                                    break;
                                case PropertyKind.Clap:
                                case PropertyKind.Invalid:
                                    return (0, 0);
                            }
                        }
                    }
                    else
                    {
                        cursor += assocBytes;
                    }
                }
            }

            p = boxEnd;
        }

        if (!hasIspe)
        {
            return (0, 0);
        }

        return (quarterTurns & 1) != 0 ? (height, width) : (width, height);
    }

    private static bool PrimaryIsGrid(ReadOnlySpan<byte> data, int start, int end)
    {
        uint? primary = null;
        var iinfStart = -1;
        var iinfEnd = -1;
        for (var pos = start; pos + 8 <= end;)
        {
            var (boxEnd, headerLen) = ReadBoxHeader(data, pos, end);
            var type = data.Slice(pos + 4, 4);
            var body = pos + headerLen;
            if (type.SequenceEqual("pitm"u8) && body + 4 <= boxEnd)
            {
                primary = data[body] == 0
                    ? body + 6 <= boxEnd ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(body + 4, 2)) : null
                    : body + 8 <= boxEnd ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(body + 4, 4)) : null;
            }
            else if (type.SequenceEqual("iinf"u8))
            {
                iinfStart = body;
                iinfEnd = boxEnd;
            }

            pos = boxEnd;
        }

        if (primary is not { } id || iinfStart < 0 || iinfStart + 4 > iinfEnd)
        {
            return false;
        }

        var p = iinfStart + 4 + (data[iinfStart] == 0 ? 2 : 4);
        while (p + 8 <= iinfEnd)
        {
            var (infeEnd, headerLen) = ReadBoxHeader(data, p, iinfEnd);
            var body = p + headerLen;
            if (data.Slice(p + 4, 4).SequenceEqual("infe"u8) && body + 4 <= infeEnd)
            {
                var version = data[body];
                var idLen = version == 3 ? 4 : 2;
                var typeAt = body + 4 + idLen + 2;
                if (version >= 2 && typeAt + 4 <= infeEnd)
                {
                    var itemId = idLen == 4
                        ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(body + 4, 4))
                        : BinaryPrimitives.ReadUInt16BigEndian(data.Slice(body + 4, 2));
                    if (itemId == id)
                    {
                        return data.Slice(typeAt, 4).SequenceEqual("grid"u8);
                    }
                }
            }

            p = infeEnd;
        }

        return false;
    }

    private static bool TileConfigMatches(TileHeader first, byte[] otherData, ParsedTileRanges other)
    {
        if (!first.Av1C.AsSpan().SequenceEqual(otherData.AsSpan(other.Av1C.Offset, other.Av1C.Length)) ||
            !first.Pixi.AsSpan().SequenceEqual(otherData.AsSpan(other.Pixi.Offset, other.Pixi.Length)))
        {
            return false;
        }

        // Compare any nclx colr properties across tiles (ICC profiles are only requested on tile 0).
        var firstNclx = first.NclxColr;
        var otherNclx = other.NclxColr;
        if (firstNclx is null && otherNclx is null) return true;
        return firstNclx is not null && otherNclx is { } range &&
               firstNclx.AsSpan().SequenceEqual(otherData.AsSpan(range.Offset, range.Length));
    }

    private static int AlignUp(int value, int alignment) => (value + alignment - 1) / alignment * alignment;

    private readonly record struct ByteRange(int Offset, int Length);

    private readonly record struct TileHeader(byte[] Av1C, byte[] Pixi, List<byte[]> Colr, byte[]? NclxColr);

    private readonly record struct ParsedTileRanges(
        ByteRange Av1C, ByteRange Pixi, List<ByteRange> Colr, ByteRange? NclxColr, ByteRange Payload)
    {
        public TileHeader ToHeader(byte[] data)
        {
            var colr = new List<byte[]>(Colr.Count);
            foreach (var c in Colr)
            {
                colr.Add(data[c.Offset..(c.Offset + c.Length)]);
            }

            var nclx = NclxColr is { } n ? data[n.Offset..(n.Offset + n.Length)] : null;
            return new TileHeader(
                data[Av1C.Offset..(Av1C.Offset + Av1C.Length)],
                data[Pixi.Offset..(Pixi.Offset + Pixi.Length)],
                colr,
                nclx);
        }
    }

    private static ParsedTileRanges ParseSingleAvif(byte[] data)
    {
        ByteRange? av1C = null;
        ByteRange? pixi = null;
        var colr = new List<ByteRange>(2);
        ByteRange? nclxColr = null;
        (int Start, int End)? mdatSpan = null;
        var hasIloc = false;
        (int Offset, int Length)? ilocRange = null;

        var pos = 0;
        while (pos + 8 <= data.Length)
        {
            var (boxEnd, headerLen) = ReadBoxHeader(data, pos, data.Length);
            var type = data.AsSpan(pos + 4, 4);
            if (type.SequenceEqual("mdat"u8))
            {
                if (mdatSpan is not null)
                {
                    throw new InvalidDataException("Encoded AVIF tile contained multiple mdat boxes.");
                }

                mdatSpan = (pos + headerLen, boxEnd);
            }
            else if (type.SequenceEqual("meta"u8))
            {
                if (pos + headerLen + 4 > boxEnd)
                {
                    throw new InvalidDataException("Truncated meta box in encoded AVIF tile.");
                }

                ParseMeta(data, pos + headerLen + 4, boxEnd, ref av1C, ref pixi, colr, ref nclxColr, ref hasIloc, ref ilocRange);
            }

            pos = boxEnd;
        }

        if (av1C is not { } av1CRange || pixi is not { } pixiRange || mdatSpan is not { } mdat || !hasIloc || ilocRange is not { } range)
        {
            throw new InvalidDataException("Encoded AVIF tile did not contain the expected ISOBMFF boxes.");
        }

        var rangeEnd = (long)range.Offset + range.Length;
        if (range.Offset < mdat.Start || range.Length <= 0 || rangeEnd > mdat.End)
        {
            throw new InvalidDataException("Encoded AVIF tile iloc extent fell outside mdat bounds.");
        }

        return new ParsedTileRanges(av1CRange, pixiRange, colr, nclxColr, new ByteRange(range.Offset, range.Length));
    }

    private static void ParseMeta(byte[] data, int start, int end, ref ByteRange? av1C, ref ByteRange? pixi,
        List<ByteRange> colr, ref ByteRange? nclxColr, ref bool hasIloc, ref (int Offset, int Length)? ilocRange)
    {
        var pos = start;
        while (pos + 8 <= end)
        {
            var (boxEnd, headerLen) = ReadBoxHeader(data, pos, end);
            var type = data.AsSpan(pos + 4, 4);
            if (type.SequenceEqual("iprp"u8) || type.SequenceEqual("ipco"u8))
            {
                ParseMeta(data, pos + headerLen, boxEnd, ref av1C, ref pixi, colr, ref nclxColr, ref hasIloc, ref ilocRange);
            }
            else if (type.SequenceEqual("av1C"u8))
            {
                av1C = new ByteRange(pos, boxEnd - pos);
            }
            else if (type.SequenceEqual("pixi"u8))
            {
                pixi = new ByteRange(pos, boxEnd - pos);
            }
            else if (type.SequenceEqual("colr"u8))
            {
                var boxLen = boxEnd - pos;
                var box = new ByteRange(pos, boxLen);
                colr.Add(box);
                if (boxLen >= 12 && data.AsSpan(pos + 8, 4).SequenceEqual("nclx"u8))
                {
                    nclxColr = box;
                }
            }
            else if (type.SequenceEqual("iloc"u8))
            {
                hasIloc = true;
                ilocRange = ParseSingleItemIloc(data, pos + headerLen, boxEnd);
            }

            pos = boxEnd;
        }
    }

    private static (int Offset, int Length)? ParseSingleItemIloc(byte[] data, int start, int end)
    {
        if (start + 6 > end) return null;
        var version = data[start];
        if (version > 2) return null;
        var p = start + 4; // skip version + flags
        var offsetSize = data[p] >> 4;
        var lengthSize = data[p] & 0x0F;
        var baseOffsetSize = data[p + 1] >> 4;
        var indexSize = version is 1 or 2 ? data[p + 1] & 0x0F : 0;
        p += 2;

        uint itemCount;
        if (version < 2)
        {
            if (p + 2 > end) return null;
            itemCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
            p += 2;
        }
        else
        {
            if (p + 4 > end) return null;
            itemCount = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
            p += 4;
        }

        if (itemCount != 1) return null;
        var itemIdBytes = version < 2 ? 2 : 4;
        if (p + itemIdBytes > end) return null;
        p += itemIdBytes;

        if (version is 1 or 2)
        {
            if (p + 2 > end) return null;
            var constructionMethod = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2)) & 0x0F;
            if (constructionMethod != 0) return null;
            p += 2;
        }

        if (p + 2 > end) return null;
        var dataRefIndex = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
        if (dataRefIndex != 0) return null;
        p += 2;

        if (!TryReadSizedUInt(data, ref p, end, baseOffsetSize, out var baseOffset)) return null;
        if (p + 2 > end) return null;
        var extentCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
        p += 2;
        if (extentCount != 1) return null;

        if (indexSize > 0 && !TryReadSizedUInt(data, ref p, end, indexSize, out _)) return null;
        if (!TryReadSizedUInt(data, ref p, end, offsetSize, out var extentOffset)) return null;
        if (!TryReadSizedUInt(data, ref p, end, lengthSize, out var extentLength)) return null;

        if (extentOffset > ulong.MaxValue - baseOffset) return null;
        var totalOffset = baseOffset + extentOffset;
        if (totalOffset > int.MaxValue || extentLength == 0 || extentLength > int.MaxValue) return null;
        if (totalOffset > (ulong)int.MaxValue - extentLength) return null;
        return ((int)totalOffset, (int)extentLength);
    }

    private static bool TryReadSizedUInt(byte[] data, ref int pos, int end, int size, out ulong value)
    {
        value = 0;
        if (size == 0) return true;
        if (size is not (4 or 8) || pos + size > end) return false;
        value = size == 4
            ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4))
            : BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(pos, 8));
        pos += size;
        return true;
    }

    private static (int End, int HeaderLen) ReadBoxHeader(ReadOnlySpan<byte> data, int pos, int limit)
    {
        var size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        var headerLen = 8;
        ulong boxSize;
        if (size == 0)
        {
            boxSize = (ulong)(limit - pos);
        }
        else if (size == 1)
        {
            if (pos + 16 > limit) throw new InvalidDataException("Truncated extended ISOBMFF box.");
            boxSize = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
            headerLen = 16;
        }
        else
        {
            boxSize = size;
        }

        if (boxSize < (ulong)headerLen || boxSize > (ulong)(limit - pos))
        {
            throw new InvalidDataException("Invalid ISOBMFF box size.");
        }

        return (pos + (int)boxSize, headerLen);
    }

    private static byte[] MuxGrid(int width, int height, AvifGridPlan plan, TileHeader header, int[] payloadLengths,
        MemoryStream payloads)
    {
        var tileCount = payloadLengths.Length;
        var ftyp = Box("ftyp"u8, [
            (byte)'a', (byte)'v', (byte)'i', (byte)'f',
            0, 0, 0, 0,
            (byte)'m', (byte)'i', (byte)'f', (byte)'1',
            (byte)'a', (byte)'v', (byte)'i', (byte)'f',
            (byte)'m', (byte)'i', (byte)'a', (byte)'f',
        ]);

        var hdlr = FullBox("hdlr"u8, 0, 0, [
            0, 0, 0, 0,
            (byte)'p', (byte)'i', (byte)'c', (byte)'t',
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0
        ]);

        var pitm = FullBox("pitm"u8, 0, 0, U16(1));

        var iinfBody = new MemoryStream(2 + (1 + tileCount) * 21);
        iinfBody.Write(U16((ushort)(1 + tileCount)));
        iinfBody.Write(Infe(1, flags: 0, "grid"u8));
        for (var i = 0; i < tileCount; i++)
        {
            // Flag 1 marks constituent grid tiles as hidden items (ISO/IEC 23008-12).
            iinfBody.Write(Infe((ushort)(2 + i), flags: 1, "av01"u8));
        }

        var iinf = FullBox("iinf"u8, 0, 0, iinfBody.ToArray());

        var dimgBody = new MemoryStream(4 + tileCount * 2);
        dimgBody.Write(U16(1));
        dimgBody.Write(U16((ushort)tileCount));
        for (var i = 0; i < tileCount; i++)
        {
            dimgBody.Write(U16((ushort)(2 + i)));
        }

        var iref = FullBox("iref"u8, 0, 0, Box("dimg"u8, dimgBody.ToArray()));

        var ipcoList = new List<byte[]>(8);
        var propGridIspe = AddProp(ipcoList, Ispe(width, height));
        var propTileIspe = AddProp(ipcoList, Ispe(plan.TileWidth, plan.TileHeight));
        var propPixi = AddProp(ipcoList, header.Pixi);
        var propAv1C = AddProp(ipcoList, header.Av1C);

        var propColr = new List<(int Idx, bool IsNclx)>(header.Colr.Count);
        foreach (var colr in header.Colr)
        {
            var isNclx = colr.Length >= 12 && colr.AsSpan(8, 4).SequenceEqual("nclx"u8);
            propColr.Add((AddProp(ipcoList, colr), isNclx));
        }

        var ipco = Box("ipco"u8, Concat(ipcoList));

        var ipmaBody = new MemoryStream(4 + (1 + tileCount) * 8);
        ipmaBody.Write(U32((uint)(1 + tileCount)));
        {
            var gridProps = new List<(int Idx, bool Essential)>(2 + propColr.Count)
            {
                (propGridIspe, false),
                (propPixi, false)
            };
            foreach (var (idx, _) in propColr)
            {
                gridProps.Add((idx, false));
            }

            WriteIpmaEntry(ipmaBody, 1, gridProps);
        }

        var tileProps = new List<(int Idx, bool Essential)>(4)
        {
            (propAv1C, true),
            (propTileIspe, false),
            (propPixi, false)
        };
        foreach (var (idx, isNclx) in propColr)
        {
            if (isNclx)
            {
                tileProps.Add((idx, false));
            }
        }

        for (var i = 0; i < tileCount; i++)
        {
            WriteIpmaEntry(ipmaBody, (ushort)(2 + i), tileProps);
        }

        var ipma = FullBox("ipma"u8, 0, 0, ipmaBody.ToArray());
        var iprp = Box("iprp"u8, Concat([ipco, ipma]));

        var wideGrid = width > ushort.MaxValue || height > ushort.MaxValue;
        var gridDesc = new byte[wideGrid ? 12 : 8];
        gridDesc[0] = 0;
        gridDesc[1] = wideGrid ? (byte)1 : (byte)0;
        gridDesc[2] = (byte)(plan.Rows - 1);
        gridDesc[3] = (byte)(plan.Cols - 1);
        if (wideGrid)
        {
            BinaryPrimitives.WriteUInt32BigEndian(gridDesc.AsSpan(4, 4), (uint)width);
            BinaryPrimitives.WriteUInt32BigEndian(gridDesc.AsSpan(8, 4), (uint)height);
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(gridDesc.AsSpan(4, 2), (ushort)width);
            BinaryPrimitives.WriteUInt16BigEndian(gridDesc.AsSpan(6, 2), (ushort)height);
        }

        var idat = Box("idat"u8, gridDesc);

        var totalPayload = payloads.Length;

        // Use base_offset_size = 0 with absolute file offsets: libavif 1.0.4 rejects non-zero base_offset_size.
        // Header: 12 (fullbox) + 2 (size fields) + 2 (item_count) = 16 bytes; 16 bytes per item.
        var ilocSize = 16 + (1 + tileCount) * 16;
        var metaSize = 12 + hdlr.Length + pitm.Length + iinf.Length + iref.Length + iprp.Length + ilocSize + idat.Length;
        var totalSize = (long)ftyp.Length + metaSize + 8 + totalPayload;
        if (totalSize > int.MaxValue)
        {
            throw new InvalidDataException("Muxed AVIF grid exceeds maximum buffer size.");
        }

        var mdatDataOffset = (uint)(ftyp.Length + metaSize + 8);
        var ilocBody = new MemoryStream(ilocSize - 12);
        ilocBody.WriteByte(0x44); // offset_size=4, length_size=4
        ilocBody.WriteByte(0x00); // base_offset_size=0, index_size=0
        ilocBody.Write(U16((ushort)(1 + tileCount)));
        WriteIlocItem(ilocBody, 1, constructionMethod: 1, offset: 0, length: (uint)gridDesc.Length);
        uint cursor = mdatDataOffset;
        for (var i = 0; i < tileCount; i++)
        {
            var len = (uint)payloadLengths[i];
            WriteIlocItem(ilocBody, (ushort)(2 + i), constructionMethod: 0, offset: cursor, length: len);
            cursor += len;
        }

        var iloc = FullBox("iloc"u8, 1, 0, ilocBody.ToArray());
        var meta = FullBox("meta"u8, 0, 0, Concat([hdlr, pitm, iinf, iref, iprp, iloc, idat]));

        var output = GC.AllocateUninitializedArray<byte>((int)totalSize);
        var offset = 0;
        ftyp.CopyTo(output, offset); offset += ftyp.Length;
        meta.CopyTo(output, offset); offset += meta.Length;
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(offset, 4), (uint)(8 + totalPayload)); offset += 4;
        "mdat"u8.CopyTo(output.AsSpan(offset, 4)); offset += 4;
        payloads.Position = 0;
        payloads.ReadExactly(output, offset, (int)totalPayload);

        return output;
    }

    private static int AddProp(List<byte[]> list, byte[] prop)
    {
        list.Add(prop);
        return list.Count;
    }

    private static void WriteIlocItem(Stream stream, ushort id, ushort constructionMethod, uint offset, uint length)
    {
        stream.Write(U16(id));
        stream.Write(U16(constructionMethod));
        stream.Write(U16(0));
        stream.Write(U16(1));
        stream.Write(U32(offset));
        stream.Write(U32(length));
    }

    private static void WriteIpmaEntry(Stream stream, ushort itemId, List<(int Idx, bool Essential)> props)
    {
        stream.Write(U16(itemId));
        stream.WriteByte((byte)props.Count);
        foreach (var (idx, essential) in props)
        {
            stream.WriteByte((byte)((essential ? 0x80 : 0) | (idx & 0x7F)));
        }
    }

    private static byte[] Infe(ushort itemId, uint flags, ReadOnlySpan<byte> itemType)
    {
        var body = new byte[9];
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(0, 2), itemId);
        itemType.CopyTo(body.AsSpan(4, 4));
        body[8] = 0;
        return FullBox("infe"u8, 2, flags, body);
    }

    private static byte[] Ispe(int width, int height)
    {
        var body = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(4, 4), (uint)height);
        return FullBox("ispe"u8, 0, 0, body);
    }

    private static byte[] Box(ReadOnlySpan<byte> type, byte[] payload)
    {
        var result = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), (uint)result.Length);
        type.CopyTo(result.AsSpan(4, 4));
        payload.CopyTo(result, 8);
        return result;
    }

    private static byte[] FullBox(ReadOnlySpan<byte> type, byte version, uint flags, byte[] payload)
    {
        var result = new byte[12 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), (uint)result.Length);
        type.CopyTo(result.AsSpan(4, 4));
        result[8] = version;
        result[9] = (byte)((flags >> 16) & 0xFF);
        result[10] = (byte)((flags >> 8) & 0xFF);
        result[11] = (byte)(flags & 0xFF);
        payload.CopyTo(result, 12);
        return result;
    }

    private static byte[] Concat(IReadOnlyList<byte[]> parts)
    {
        var total = 0;
        foreach (var part in parts) total += part.Length;
        var result = new byte[total];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }

    private static byte[] U16(ushort value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] U32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }
}
