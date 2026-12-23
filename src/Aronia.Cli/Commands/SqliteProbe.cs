using System.Buffers.Binary;
using System.Text;

namespace Aronia.Cli.Commands;

/// <summary>
/// Reads row counts and the event log's last rowid from a SQLite database file without a native library, so the CLI
/// stays one single-file binary: enough of SQLite's file format (its header and WAL, table B-trees and schema records)
/// to count the system tables <c>aronia dev --reset</c> names. The database's own system tables are the source.
/// </summary>
internal sealed class SqliteProbe : IDisposable
{
    private readonly FileStream _stream;
    private readonly int _pageSize;
    private readonly int _usableSize;
    private readonly Dictionary<long, byte[]> _walPages;
    private readonly Dictionary<long, byte[]> _cache = [];

    private SqliteProbe(FileStream stream, int pageSize, int usableSize, Dictionary<long, byte[]> walPages)
    {
        _stream = stream;
        _pageSize = pageSize;
        _usableSize = usableSize;
        _walPages = walPages;
    }

    public static SqliteProbe Open(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            if (stream.Length < 100)
            {
                throw new InvalidDataException("The file is shorter than SQLite's header.");
            }
            var header = new byte[100];
            ReadAt(stream, 0, header);
            if (!header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8))
            {
                throw new InvalidDataException("The file isn't a SQLite 3 database.");
            }
            var rawPageSize = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(16, 2));
            var pageSize = rawPageSize == 1 ? 65536 : rawPageSize;
            if (pageSize is < 512 or > 65536 || (pageSize & (pageSize - 1)) != 0)
            {
                throw new InvalidDataException($"The database's page size ({pageSize}) isn't valid.");
            }
            var reserved = header[20];
            if (reserved >= pageSize - 480)
            {
                throw new InvalidDataException("The database's reserved bytes per page aren't valid.");
            }
            var usable = pageSize - reserved;
            var wal = ReadWal(path + "-wal", pageSize);
            return new SqliteProbe(stream, pageSize, usable, wal);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The row count of each named table, and the largest rowid of <paramref name="maxRowIdTable"/> (null when that
    /// table has no rows). Every table must exist: an empty database is not a migrated Aronia one.
    /// </summary>
    public (Dictionary<string, long> Counts, long? MaxRowId) Count(IReadOnlyCollection<string> tables, string? maxRowIdTable)
    {
        var roots = SchemaTables();
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        long? maxRowId = null;
        foreach (var name in tables)
        {
            if (!roots.TryGetValue(name, out var root))
            {
                throw new InvalidDataException($"The database has no '{name}' table.");
            }
            var withRowIds = maxRowIdTable is not null && name == maxRowIdTable;
            var count = CountRows(root, out var max, withRowIds);
            if (withRowIds && max > 0)
            {
                maxRowId = max;
            }
            counts[name] = count;
        }
        return (counts, maxRowId);
    }

    private long CountRows(int rootPage, out long maxRowId, bool rowIds)
    {
        maxRowId = 0;
        long total = 0;
        var stack = new Stack<int>();
        var visited = new HashSet<int>();
        stack.Push(rootPage);
        while (stack.Count > 0)
        {
            var pageNumber = stack.Pop();
            if (pageNumber <= 0 || !visited.Add(pageNumber))
            {
                throw new InvalidDataException($"The database's table tree has a bad page ({pageNumber}).");
            }
            var page = ReadPage(pageNumber);
            var header = pageNumber == 1 ? 100 : 0;
            if (header + 8 > _usableSize)
            {
                throw new InvalidDataException("The database's page header is outside the page.");
            }
            var type = page[header];
            var cells = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(header + 3, 2));
            switch (type)
            {
                case 0x0D: // table leaf
                    total += cells;
                    if (rowIds)
                    {
                        for (var i = 0; i < cells; i++)
                        {
                            var cell = CellOffset(page, header + 8 + i * 2, header + 8);
                            ReadVarint(page, ref cell, _usableSize); // payload length
                            var rowId = ReadVarint(page, ref cell, _usableSize);
                            if (rowId > maxRowId)
                            {
                                maxRowId = rowId;
                            }
                        }
                    }
                    break;
                case 0x05: // table interior
                    if (header + 12 > _usableSize)
                    {
                        throw new InvalidDataException("The database's interior page header is outside the page.");
                    }
                    var right = (int)BinaryPrimitives.ReadUInt32BigEndian(page.AsSpan(header + 8, 4));
                    for (var i = 0; i < cells; i++)
                    {
                        var cell = CellOffset(page, header + 12 + i * 2, header + 12);
                        if (cell + 4 > _usableSize)
                        {
                            throw new InvalidDataException("The database's interior cell is outside the page.");
                        }
                        stack.Push((int)BinaryPrimitives.ReadUInt32BigEndian(page.AsSpan(cell, 4)));
                    }
                    stack.Push(right);
                    break;
                default:
                    throw new InvalidDataException($"The database's table has an unexpected page type (0x{type:X2}).");
            }
        }
        return total;
    }

    private Dictionary<string, int> SchemaTables()
    {
        var tables = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<int>();
        var visited = new HashSet<int>();
        stack.Push(1);
        while (stack.Count > 0)
        {
            var pageNumber = stack.Pop();
            if (pageNumber <= 0 || !visited.Add(pageNumber))
            {
                throw new InvalidDataException($"The database's schema tree has a bad page ({pageNumber}).");
            }
            var page = ReadPage(pageNumber);
            var header = pageNumber == 1 ? 100 : 0;
            if (header + 8 > _usableSize)
            {
                throw new InvalidDataException("The database's schema page header is outside the page.");
            }
            var type = page[header];
            var cells = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(header + 3, 2));
            if (type == 0x05)
            {
                if (header + 12 > _usableSize)
                {
                    throw new InvalidDataException("The database's schema interior page header is outside the page.");
                }
                var right = (int)BinaryPrimitives.ReadUInt32BigEndian(page.AsSpan(header + 8, 4));
                for (var i = 0; i < cells; i++)
                {
                    var cell = CellOffset(page, header + 12 + i * 2, header + 12);
                    if (cell + 4 > _usableSize)
                    {
                        throw new InvalidDataException("The database's schema interior cell is outside the page.");
                    }
                    stack.Push((int)BinaryPrimitives.ReadUInt32BigEndian(page.AsSpan(cell, 4)));
                }
                stack.Push(right);
            }
            else if (type == 0x0D)
            {
                for (var i = 0; i < cells; i++)
                {
                    var cell = CellOffset(page, header + 8 + i * 2, header + 8);
                    var payload = ReadPayload(page, ref cell);
                    if (ReadSchemaRow(payload) is { } row)
                    {
                        tables[row.Name] = row.RootPage;
                    }
                }
            }
            else
            {
                throw new InvalidDataException($"The database's schema has an unexpected page type (0x{type:X2}).");
            }
        }
        return tables;
    }

    private static (string Name, int RootPage)? ReadSchemaRow(byte[] payload)
    {
        var pos = 0;
        var headerBytes = (int)ReadVarint(payload, ref pos, payload.Length);
        if (headerBytes <= pos || headerBytes > payload.Length)
        {
            throw new InvalidDataException("The database's schema record header isn't valid.");
        }
        var types = new List<long>();
        while (pos < headerBytes)
        {
            types.Add((long)ReadVarint(payload, ref pos, payload.Length));
        }
        if (types.Count < 4 || pos != headerBytes)
        {
            return null;
        }
        var data = headerBytes;
        var values = new object?[4];
        for (var i = 0; i < types.Count; i++)
        {
            var serial = types[i];
            var size = SizeOf(serial, out var kind);
            if (data + size > payload.Length)
            {
                throw new InvalidDataException("The database's schema record is truncated.");
            }
            if (i < 4)
            {
                values[i] = kind switch
                {
                    ValueKind.Integer => ReadInteger(payload.AsSpan(data, size), serial),
                    ValueKind.Text => Encoding.UTF8.GetString(payload, data, size),
                    _ => null,
                };
            }
            data += size;
        }
        if (values[0] is "table" && values[1] is string name && values[3] is long root)
        {
            return (name, (int)root);
        }
        return null;
    }

    private byte[] ReadPayload(byte[] page, ref int pos)
    {
        var length = (int)ReadVarint(page, ref pos, _usableSize);
        ReadVarint(page, ref pos, _usableSize); // rowid
        if (length < 0)
        {
            throw new InvalidDataException("The database's record length isn't valid.");
        }
        var maxLocal = _usableSize - 35;
        int local;
        if (length <= maxLocal)
        {
            local = length;
        }
        else
        {
            var minLocal = ((_usableSize - 12) * 32 / 255) - 23;
            local = minLocal + ((length - minLocal) % (_usableSize - 4));
            if (local > maxLocal)
            {
                local = minLocal;
            }
        }
        if (pos + local > _usableSize)
        {
            throw new InvalidDataException("The database's record is outside its page.");
        }
        var payload = new byte[length];
        page.AsSpan(pos, local).CopyTo(payload);
        pos += local;
        var remaining = length - local;
        if (remaining > 0)
        {
            if (pos + 4 > _usableSize)
            {
                throw new InvalidDataException("The database's record has no room for its overflow page.");
            }
            var next = (int)BinaryPrimitives.ReadUInt32BigEndian(page.AsSpan(pos, 4));
            var at = local;
            var visited = new HashSet<int>();
            while (remaining > 0)
            {
                if (next <= 0 || !visited.Add(next))
                {
                    throw new InvalidDataException($"The database's record has a bad overflow page ({next}).");
                }
                var overflow = ReadPage(next);
                var nextPage = (int)BinaryPrimitives.ReadUInt32BigEndian(overflow.AsSpan(0, 4));
                var take = Math.Min(remaining, _usableSize - 4);
                overflow.AsSpan(4, take).CopyTo(payload.AsSpan(at));
                at += take;
                remaining -= take;
                next = nextPage;
            }
        }
        return payload;
    }

    private int CellOffset(byte[] page, int pointerOffset, int minimum)
    {
        var offset = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(pointerOffset, 2));
        if (offset < minimum || offset >= _usableSize)
        {
            throw new InvalidDataException("The database's cell pointer is outside its page.");
        }
        return offset;
    }

    private byte[] ReadPage(int pageNumber)
    {
        if (_walPages.TryGetValue(pageNumber, out var walPage))
        {
            return walPage;
        }
        if (_cache.TryGetValue(pageNumber, out var cached))
        {
            return cached;
        }
        var offset = (long)(pageNumber - 1) * _pageSize;
        if (offset < 0 || offset + _pageSize > _stream.Length)
        {
            throw new InvalidDataException($"The database's page {pageNumber} is past the end of the file.");
        }
        var page = new byte[_pageSize];
        ReadAt(_stream, offset, page);
        _cache[pageNumber] = page;
        return page;
    }

    private static Dictionary<long, byte[]> ReadWal(string path, int pageSize)
    {
        var committed = new Dictionary<long, byte[]>();
        if (!File.Exists(path))
        {
            return committed;
        }
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < 32)
        {
            return committed;
        }
        var header = new byte[32];
        ReadAt(stream, 0, header);
        var magic = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
        if (magic is not (0x377F0682u or 0x377F0683u))
        {
            throw new InvalidDataException("The database's WAL has an unknown header.");
        }
        var walPageSize = (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
        if (walPageSize != pageSize)
        {
            throw new InvalidDataException("The database's WAL has another page size than the database.");
        }
        var salt = header.AsSpan(16, 8).ToArray();
        var frameSize = 24L + pageSize;
        var frame = new byte[24];
        var page = new byte[pageSize];
        var pending = new Dictionary<long, byte[]>();
        for (var offset = 32L; offset + frameSize <= stream.Length; offset += frameSize)
        {
            ReadAt(stream, offset, frame);
            if (!frame.AsSpan(8, 8).SequenceEqual(salt))
            {
                break;
            }
            var pageNumber = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(0, 4));
            var databasePages = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(4, 4));
            if (pageNumber == 0)
            {
                throw new InvalidDataException("The database's WAL names page zero.");
            }
            ReadAt(stream, offset + 24, page);
            pending[pageNumber] = (byte[])page.Clone();
            if (databasePages != 0)
            {
                committed = new Dictionary<long, byte[]>(pending);
            }
        }
        return committed;
    }

    private static void ReadAt(FileStream stream, long offset, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var got = RandomAccess.Read(stream.SafeFileHandle, buffer.AsSpan(read), offset + read);
            if (got <= 0)
            {
                throw new InvalidDataException("The database file ended in the middle of a page.");
            }
            read += got;
        }
    }

    private static long ReadVarint(byte[] data, ref int pos, int limit)
    {
        if (pos >= limit)
        {
            throw new InvalidDataException("The database's record ends inside a varint.");
        }
        ulong value = 0;
        for (var i = 0; i < 8; i++)
        {
            if (pos >= limit)
            {
                throw new InvalidDataException("The database's record ends inside a varint.");
            }
            var b = data[pos++];
            value = (value << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0)
            {
                return (long)value;
            }
        }
        if (pos >= limit)
        {
            throw new InvalidDataException("The database's record ends inside a varint.");
        }
        value = (value << 8) | data[pos++];
        return (long)value;
    }

    private enum ValueKind
    {
        Null,
        Integer,
        Text,
        Skip,
    }

    private static int SizeOf(long serial, out ValueKind kind)
    {
        switch (serial)
        {
            case 0:
                kind = ValueKind.Null;
                return 0;
            case 1:
                kind = ValueKind.Integer;
                return 1;
            case 2:
                kind = ValueKind.Integer;
                return 2;
            case 3:
                kind = ValueKind.Integer;
                return 3;
            case 4:
                kind = ValueKind.Integer;
                return 4;
            case 5:
                kind = ValueKind.Integer;
                return 6;
            case 6:
                kind = ValueKind.Integer;
                return 8;
            case 7:
                kind = ValueKind.Skip;
                return 8;
            case 8:
            case 9:
                kind = ValueKind.Integer;
                return 0;
            case 10:
            case 11:
                kind = ValueKind.Null;
                return 0;
            default:
                if ((serial & 1) == 0)
                {
                    kind = ValueKind.Skip;
                    return checked((int)((serial - 12) / 2));
                }
                kind = ValueKind.Text;
                return checked((int)((serial - 13) / 2));
        }
    }

    private static long ReadInteger(ReadOnlySpan<byte> bytes, long serial)
    {
        if (serial == 8)
        {
            return 0;
        }
        if (serial == 9)
        {
            return 1;
        }
        long value = (sbyte)bytes[0];
        for (var i = 1; i < bytes.Length; i++)
        {
            value = (value << 8) | bytes[i];
        }
        return value;
    }

    public void Dispose() => _stream.Dispose();
}
