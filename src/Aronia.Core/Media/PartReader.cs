namespace Aronia.Media;

/// <summary>Reads a file forward, part by part, stepping over what nobody asks for. Small steps stay in its buffer, long ones seek.</summary>
internal sealed class PartReader : IDisposable
{
    private readonly FileStream _file;
    private byte[] _buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
    private readonly CancellationToken _cancellationToken;
    private int _at;
    private int _filled;

    public PartReader(string path, CancellationToken cancellationToken)
    {
        _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0);
        _cancellationToken = cancellationToken;
    }

    /// <summary>The bytes after the current position.</summary>
    public long Left => _file.Length - _file.Position + (_filled - _at);

    public void Dispose()
    {
        _file.Dispose();
        if (_buffer.Length > 0)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
        }
    }

    /// <summary>Fills <paramref name="into"/>; false when the file ends first.</summary>
    public bool Read(Span<byte> into)
    {
        while (!into.IsEmpty)
        {
            if (_at == _filled && !Fill())
            {
                return false;
            }
            var n = Math.Min(into.Length, _filled - _at);
            _buffer.AsSpan(_at, n).CopyTo(into);
            _at += n;
            into = into[n..];
        }
        return true;
    }

    /// <summary>Steps over <paramref name="count"/> bytes; false when the file has fewer.</summary>
    public bool Skip(long count)
    {
        if (count > Left)
        {
            _file.Position = _file.Length;
            _at = _filled = 0;
            return false;
        }
        var here = (int)Math.Min(count, _filled - _at);
        _at += here;
        if (count > here)
        {
            _file.Seek(count - here, SeekOrigin.Current);
        }
        return true;
    }

    /// <summary>Steps to the next <paramref name="value"/>, which is read next; false when there is none.</summary>
    public bool SkipTo(byte value)
    {
        while (_at < _filled || Fill())
        {
            var found = _buffer.AsSpan(_at, _filled - _at).IndexOf(value);
            if (found >= 0)
            {
                _at += found;
                return true;
            }
            _at = _filled;
        }
        return false;
    }

    private bool Fill()
    {
        _cancellationToken.ThrowIfCancellationRequested();
        _at = 0;
        _filled = _file.Read(_buffer);
        return _filled > 0;
    }
}
