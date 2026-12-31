namespace VonSense.TreeSitter;

public sealed class TsParser : IDisposable
{
    private readonly Owner _handle;
    private readonly TsLanguage _language;
    private readonly Lock _gate = new();

    public TsParser(TsLanguage language)
    {
        ArgumentNullException.ThrowIfNull(language);
        using var lease = new Lease(language.Handle);
        _language = language;
        _handle = new Owner(Native.ts_parser_new(), Native.ts_parser_delete, language.Handle);
        if (Native.ts_parser_set_language(_handle.DangerousGetHandle(), lease.Value) == 0)
        {
            Dispose();
            throw new NotSupportedException("Tree-sitter rejected the language.");
        }
    }

    public TsTree Parse(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ParseCore(source, null);
    }

    public TsTree Parse(ReadOnlySpan<char> source) => Parse(source.ToString());
    public TsTree ParseUtf8(byte[] source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ParseUtf8(source.AsMemory());
    }
    public TsTree ParseUtf8(ReadOnlyMemory<byte> source) => ParseCore(null, source.ToArray());

    private unsafe TsTree ParseCore(string? text, byte[]? bytes)
    {
        lock (_gate)
        {
            using var lease = new Lease(_handle);
            fixed (char* chars = text)
            fixed (byte* data = bytes)
            {
                var tree = Native.ts_parser_parse_string_encoding(lease.Value, 0,
                    text is null ? data : chars, bytes?.Length ?? checked(text!.Length * 2), text is null ? 0 : 1);
                return new TsTree(tree, _language, text, bytes);
            }
        }
    }

    public void Dispose() => _handle.Dispose();
}

public sealed class TsTree : IDisposable
{
    internal readonly Owner Handle;
    internal readonly TsLanguage Language;
    internal readonly string? Source;
    internal readonly byte[]? Bytes;
    public TsEncoding Encoding => Source is null ? TsEncoding.Utf8 : TsEncoding.Utf16;

    internal TsTree(nint value, TsLanguage language, string? source, byte[]? bytes)
    {
        Handle = new Owner(value, Native.ts_tree_delete, language.Handle);
        Language = language;
        Source = source;
        Bytes = bytes;
    }

    public TsNode RootNode
    {
        get
        {
            using var lease = new Lease(Handle);
            Native.vs_root(lease.Value, out var node);
            return new(this, node);
        }
    }

    public TsTreeCursor Walk() => new(RootNode);
    public void Dispose() => Handle.Dispose();
}
