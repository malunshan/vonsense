using System.Collections;
using System.Text;

namespace VonSense.Core.Helpers;

/// <summary>按块保留 UTF-8 快照，折叠行只记录起始偏移，展开、着色或校验选区时再解码。</summary>
public sealed class DiffLineSource : IReadOnlyList<string>
{
    private const int BlockSize = 64 * 1024;
    private readonly List<byte[]> _blocks = [];
    private readonly List<int> _starts = [];
    private int _length;

    private DiffLineSource() { }

    public static async Task<DiffLineSource> ReadAsync(Stream stream, CancellationToken ct = default)
    {
        var source = new DiffLineSource();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var block = new byte[BlockSize];
            var count = await stream.ReadAtLeastAsync(block, BlockSize, throwOnEndOfStream: false, ct)
                .ConfigureAwait(false);
            if (count == 0) break;
            if (source._length == 0) source._starts.Add(0);

            var end = checked(source._length + count);
            var offset = 0;
            while (offset < count)
            {
                var lf = Array.IndexOf(block, (byte)'\n', offset, count - offset);
                if (lf < 0) break;
                offset = lf + 1;
                source._starts.Add(source._length + offset);
            }

            source._length = end;
            if (count < BlockSize / 2) Array.Resize(ref block, count);
            source._blocks.Add(block);
            if (count < BlockSize) break;
        }

        return source;
    }

    public int Count => _starts.Count;

    public string this[int index]
    {
        get
        {
            var start = _starts[index];
            var end = index + 1 < Count ? _starts[index + 1] - 1 : _length;
            if (end > start && _blocks[(end - 1) / BlockSize][(end - 1) % BlockSize] == '\r') end--;
            if (end == start) return string.Empty;

            var block = start / BlockSize;
            var offset = start % BlockSize;
            if (end - start <= BlockSize - offset)
            {
                return Encoding.UTF8.GetString(_blocks[block], offset, end - start);
            }

            // 多字节字符可能恰好跨块，拼接完整一行后再解码。
            var bytes = new byte[end - start];
            for (var written = 0; written < bytes.Length; block++, offset = 0)
            {
                var length = Math.Min(bytes.Length - written, BlockSize - offset);
                _blocks[block].AsSpan(offset, length).CopyTo(bytes.AsSpan(written));
                written += length;
            }

            return Encoding.UTF8.GetString(bytes);
        }
    }

    public IEnumerator<string> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
