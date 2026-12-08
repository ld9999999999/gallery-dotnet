using System.Buffers.Binary;

namespace Gallery.Develop;

/// <summary>
/// The editor's 100% view, put together from full-resolution tiles of the picture as edited (cropped and straightened):
/// a fixed grid of <see cref="TileSize"/> squares, kept up to a memory budget, the least recently used dropped first.
/// Another part of the picture, or 200% after 100%, then needs only the tiles not kept yet, all fetched in one request
/// (see <see cref="WriteBatch"/>). Each tile is cut from the same full-resolution picture a single crop of the region
/// would be, so the view joined from tiles is the same, pixel for pixel.
/// </summary>
public sealed class DetailTiles(long budgetBytes = DetailTiles.DefaultBudget)
{
    /// <summary>Small enough that the tiles around a view add little to it (a quarter at most for a 2400 × 1800 view).</summary>
    public const int TileSize = 256;
    /// <summary>About 190 tiles as half floats: a 2400 × 1800 view twice over.</summary>
    public const long DefaultBudget = 72L << 20;
    /// <summary>The most tiles one batch may ask for: more than a 4096 × 4096 view needs.</summary>
    public const int MaxBatch = 300;

    private sealed class Tile(DevelopHeader header, ushort[] halfs)
    {
        public DevelopHeader Header { get; } = header;
        public ushort[] Halfs { get; } = halfs;
        public long Stamp;
        public long Bytes => Halfs.Length * 2L;
    }

    private readonly Dictionary<(int Col, int Row), Tile> _tiles = new();
    private string _key = "";
    private long _stamp, _view; // a counter for recency, and its value when the current view asked for its tiles

    public int Count => _tiles.Count;
    public long Bytes => _tiles.Values.Sum(t => t.Bytes);

    /// <summary>
    /// Says what the tiles are of (the photo, and its crop and straightening). Another key drops every tile kept,
    /// since they belong to another picture.
    /// </summary>
    public void Use(string key)
    {
        if (key == _key) return;
        _key = key;
        _tiles.Clear();
    }

    /// <summary>The grid tiles under a region of the picture as edited.</summary>
    public static IEnumerable<(int Col, int Row)> Under(int x, int y, int w, int h)
    {
        for (var row = Math.Max(0, y) / TileSize; row <= (y + h - 1) / TileSize; row++)
            for (var col = Math.Max(0, x) / TileSize; col <= (x + w - 1) / TileSize; col++)
                yield return (col, row);
    }

    /// <summary>
    /// The tiles under the region that aren't kept. The kept ones become the most recently used, and they, with the
    /// tiles put next, are not dropped to make room until another view asks.
    /// </summary>
    public List<(int Col, int Row)> Missing(int x, int y, int w, int h)
    {
        _view = ++_stamp;
        var missing = new List<(int, int)>();
        foreach (var t in Under(x, y, w, h))
        {
            if (_tiles.TryGetValue(t, out var tile)) tile.Stamp = _view;
            else missing.Add(t);
        }
        return missing;
    }

    /// <summary>Keeps a tile (a .gdev of its region, as the server sends it), dropping the least recently used beyond the budget.</summary>
    public void Put(int col, int row, byte[] gdev)
    {
        var (header, halfs) = DevelopFile.Read(new MemoryStream(gdev, writable: false));
        _tiles[(col, row)] = new Tile(header, halfs) { Stamp = ++_stamp };
        var bytes = Bytes;
        foreach (var (key, tile) in _tiles.OrderBy(kv => kv.Value.Stamp).ToList())
        {
            if (bytes <= budgetBytes || tile.Stamp >= _view) break; // what the current view needs stays
            _tiles.Remove(key);
            bytes -= tile.Bytes;
        }
    }

    /// <summary>Reads a batch of tiles (see <see cref="WriteBatch"/>) and keeps them. Returns how many there were.</summary>
    public int PutBatch(byte[] batch)
    {
        var n = 0;
        foreach (var (col, row, gdev) in ReadBatch(batch))
        {
            Put(col, row, gdev);
            n++;
        }
        return n;
    }

    /// <summary>The region joined from the kept tiles, as one full-resolution picture for the renderer.</summary>
    public LinearImage Compose(int x, int y, int w, int h)
    {
        float[] r = new float[w * h], g = new float[w * h], b = new float[w * h];
        var table = LinearImage.HalfTable.Value;
        DevelopHeader? any = null;
        foreach (var (col, row) in Under(x, y, w, h))
        {
            if (!_tiles.TryGetValue((col, row), out var tile)) throw new InvalidOperationException($"tile {col},{row} of the 100% view is missing");
            var th = tile.Header;
            any ??= th;
            int tx = th.CropX ?? 0, ty = th.CropY ?? 0;
            int x0 = Math.Max(x, tx), y0 = Math.Max(y, ty), x1 = Math.Min(x + w, tx + th.Width), y1 = Math.Min(y + h, ty + th.Height);
            for (var py = y0; py < y1; py++)
            {
                var src = ((py - ty) * th.Width + (x0 - tx)) * 3;
                var dst = (py - y) * w + (x0 - x);
                for (var px = x0; px < x1; px++, src += 3, dst++)
                {
                    r[dst] = table[tile.Halfs[src]];
                    g[dst] = table[tile.Halfs[src + 1]];
                    b[dst] = table[tile.Halfs[src + 2]];
                }
            }
        }
        var header = (any ?? throw new InvalidOperationException("the region is empty")) with
        {
            Width = w, Height = h, CropX = x, CropY = y, Layout = DevelopFile.Interleaved,
        };
        return new LinearImage(header, w, h, r, g, b);
    }

    private static ReadOnlySpan<byte> Magic => "GDTL"u8;

    /// <summary>
    /// A batch of tiles in one response: <c>"GDTL"</c> -> count (uint32), then for each tile its column and row
    /// (int32 each), its length (uint32) and the tile as a .gdev of its region. All little-endian.
    /// </summary>
    public static void WriteBatch(Stream output, IReadOnlyCollection<(int Col, int Row, byte[] Gdev)> tiles)
    {
        Span<byte> head = stackalloc byte[12];
        output.Write(Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(head, (uint)tiles.Count);
        output.Write(head[..4]);
        foreach (var (col, row, gdev) in tiles)
        {
            BinaryPrimitives.WriteInt32LittleEndian(head, col);
            BinaryPrimitives.WriteInt32LittleEndian(head[4..], row);
            BinaryPrimitives.WriteUInt32LittleEndian(head[8..], (uint)gdev.Length);
            output.Write(head);
            output.Write(gdev);
        }
    }

    public static IEnumerable<(int Col, int Row, byte[] Gdev)> ReadBatch(byte[] batch)
    {
        if (batch.Length < 8 || !batch.AsSpan(0, 4).SequenceEqual(Magic)) throw new InvalidDataException("not a batch of tiles");
        var count = BinaryPrimitives.ReadUInt32LittleEndian(batch.AsSpan(4));
        var at = 8;
        for (var i = 0; i < count; i++)
        {
            if (at + 12 > batch.Length) throw new InvalidDataException("the batch of tiles is cut short");
            var col = BinaryPrimitives.ReadInt32LittleEndian(batch.AsSpan(at));
            var row = BinaryPrimitives.ReadInt32LittleEndian(batch.AsSpan(at + 4));
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(batch.AsSpan(at + 8));
            at += 12;
            if (length < 0 || at + length > batch.Length) throw new InvalidDataException("the batch of tiles is cut short");
            yield return (col, row, batch.AsSpan(at, length).ToArray());
            at += length;
        }
    }
}
