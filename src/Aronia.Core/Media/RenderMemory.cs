namespace Aronia.Media;

/// <summary>
/// The renders a site-only host keeps in memory, the last used ones within <paramref name="limit"/> bytes: it can't write the
/// transform cache, so a render the host with the CMS hasn't made would otherwise be made again for every request that
/// reaches it.
/// </summary>
internal sealed class RenderMemory(long limit)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Blob, string Params), LinkedListNode<((string, string) Key, byte[] Bytes)>> _kept = [];
    private readonly LinkedList<((string, string) Key, byte[] Bytes)> _byUse = new();
    private long _size;

    public byte[]? Find(string blob, string parameters)
    {
        lock (_gate)
        {
            if (!_kept.TryGetValue((blob, parameters), out var node))
            {
                return null;
            }
            _byUse.Remove(node);
            _byUse.AddFirst(node);
            return node.Value.Bytes;
        }
    }

    public void Keep(string blob, string parameters, byte[] bytes)
    {
        lock (_gate)
        {
            if (bytes.Length > limit || _kept.ContainsKey((blob, parameters)))
            {
                return;
            }
            _kept[(blob, parameters)] = _byUse.AddFirst(((blob, parameters), bytes));
            _size += bytes.Length;
            while (_size > limit)
            {
                var last = _byUse.Last!;
                _byUse.RemoveLast();
                _kept.Remove(last.Value.Key);
                _size -= last.Value.Bytes.Length;
            }
        }
    }
}
