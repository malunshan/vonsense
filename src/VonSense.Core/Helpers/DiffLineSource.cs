using System.Buffers;
using System.Collections;
using System.Text;

namespace VonSense.Core.Helpers;

/// <summary>按块保留 UTF-8 快照，折叠行只记录起始偏移，展开、着色或校验选区时再解码。</summary>
public sealed class DiffLineSource : IReadOnlyList<string>
{
    private const int BlockSize = 64 * 1024;
    public const int MaxSyntaxLines = 5000;
    private const int MaxSyntaxBytes = 256 * 1024;
    private readonly List<byte[]> _blocks = [];
    private readonly List<int> _starts = [];
    private int _length;

    private DiffLineSource() { }

    public static async Task<DiffLineSource> ReadAsync(Stream stream, CancellationToken ct = default) =>
        (await ReadCoreAsync(stream, false, ct).ConfigureAwait(false)).Snapshot!;

    // 大文件只保留预算内的完整前缀行以恢复多行语法，后续只统计换行符。
    public static Task<(DiffLineSource? Snapshot, int LineCount, IReadOnlyList<string> SyntaxPrefix)> ReadForPreviewAsync(
        Stream stream, CancellationToken ct = default) => ReadCoreAsync(stream, true, ct);

    private static async Task<(DiffLineSource? Snapshot, int LineCount, IReadOnlyList<string> SyntaxPrefix)> ReadCoreAsync(
        Stream stream, bool bounded, CancellationToken ct)
    {
        var source = new DiffLineSource();
        IReadOnlyList<string> prefix = [];
        var block = new byte[BlockSize];
        int breaks = 0;
        bool endsWithLf = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var count = await stream.ReadAtLeastAsync(block, BlockSize, throwOnEndOfStream: false, ct)
                .ConfigureAwait(false);
            if (count == 0) break;
            endsWithLf = block[count - 1] == '\n';
            if (bounded)
            {
                breaks = checked(breaks + block.AsSpan(0, count).Count((byte)'\n'));
                if (source is not null && source._length + count > MaxSyntaxBytes)
                {
                    SavePrefix();
                }
            }
            if (source is null)
            {
                if (count < BlockSize) break;
                continue;
            }
            if (source._length == 0) source._starts.Add(0);

            var end = checked(source._length + count);
            var offset = 0;
            while (offset < count)
            {
                var lf = Array.IndexOf(block, (byte)'\n', offset, count - offset);
                if (lf < 0) break;
                offset = lf + 1;
                source._starts.Add(source._length + offset);
                if (bounded && source._starts.Count > MaxSyntaxLines) break;
            }

            source._length = end;
            if (count < BlockSize / 2) Array.Resize(ref block, count);
            source._blocks.Add(block);
            if (bounded && breaks >= MaxSyntaxLines) SavePrefix();
            if (count < BlockSize) break;
            block = new byte[BlockSize];
        }

        // Git 行号不包含末尾换行符之后的空串，已有快照的索引器仍保留该空串。
        var lineCount = source is null ? checked(breaks + (endsWithLf ? 0 : 1)) : source.Count - (endsWithLf ? 1 : 0);
        return (source, lineCount, prefix);

        void SavePrefix()
        {
            // 最后一个偏移量之后可能是被字节上限截断的半行，不能传给 TextMate。
            if (source is { Count: > 1 })
            {
                source._length = source._starts[^1] - 1;
                source._starts.RemoveAt(source.Count - 1);
                prefix = source;
            }
            source = null;
        }
    }

    // Git 的 blob 输出不可 seek。按字节跳过前缀，只解码请求的行，遇到末行即可终止 git。
    public static async Task<string[]> ReadRangeAsync(Stream stream, int firstLine, int count, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(firstLine, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ct.ThrowIfCancellationRequested();
        var lines = new string[count];
        var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        var lineBuffer = new ArrayBufferWriter<byte>();
        int line = 1, written = 0;
        try
        {
            while (written < count)
            {
                var size = await stream.ReadAsync(buffer.AsMemory(0, BlockSize), ct).ConfigureAwait(false);
                if (size == 0)
                {
                    if (lineBuffer.WrittenCount > 0) FinishLine([]);
                    if (written < count) throw new EndOfStreamException();
                    break;
                }
                int start = 0;
                while (start < size && written < count)
                {
                    var lf = Array.IndexOf(buffer, (byte)'\n', start, size - start);
                    if (lf < 0)
                    {
                        if (line >= firstLine) lineBuffer.Write(buffer.AsSpan(start, size - start));
                        break;
                    }
                    if (line++ >= firstLine) FinishLine(buffer.AsSpan(start, lf - start));
                    start = lf + 1;
                }
            }
            return lines;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        void FinishLine(ReadOnlySpan<byte> end)
        {
            if (lineBuffer.WrittenCount > 0)
            {
                lineBuffer.Write(end);
                end = lineBuffer.WrittenSpan;
            }
            if (!end.IsEmpty && end[^1] == '\r') end = end[..^1];
            lines[written++] = Encoding.UTF8.GetString(end);
            lineBuffer.ResetWrittenCount();
        }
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
