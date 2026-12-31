using System.Collections;
using System.Runtime.InteropServices;
using System.Text;

namespace VonSense.TreeSitter;

public readonly struct TsNode : IEquatable<TsNode>
{
    private readonly TsTree? _tree;
    internal readonly NativeNode Value;
    internal TsTree Tree => _tree ?? throw new InvalidOperationException("Null node.");
    internal TsNode(TsTree tree, NativeNode value)
    {
        _tree = value.Id == 0 ? null : tree;
        Value = value;
    }

    public bool IsNull => Value.Id == 0;
    private Lease Acquire() => new(Tree.Handle);
    public string Type
    {
        get
        {
            using var lease = Acquire();
            return Tree.Language.Types.GetOrAdd(Native.vs_type(Value), static ptr => Marshal.PtrToStringUTF8(ptr) ?? string.Empty);
        }
    }

    public int StartByte
    {
        get
        {
            using var lease = Acquire();
            return Native.vs_start_byte(Value);
        }
    }

    public int EndByte
    {
        get
        {
            using var lease = Acquire();
            return Native.vs_end_byte(Value);
        }
    }

    private TsPoint RawStart
    {
        get
        {
            using var lease = Acquire();
            return Native.vs_start_point(Value);
        }
    }

    private TsPoint RawEnd
    {
        get
        {
            using var lease = Acquire();
            return Native.vs_end_point(Value);
        }
    }

    public bool HasError
    {
        get
        {
            using var lease = Acquire();
            return Native.vs_has_error(Value) != 0;
        }
    }

    public bool IsError
    {
        get
        {
            using var lease = Acquire();
            return Native.vs_is_error(Value) != 0;
        }
    }

    public bool IsMissing
    {
        get
        {
            using var lease = Acquire();
            return Native.vs_is_missing(Value) != 0;
        }
    }

    public bool IsNamed
    {
        get
        {
            using var lease = Acquire();
            return Native.vs_is_named(Value) != 0;
        }
    }

    public int ChildCount
    {
        get
        {
            using var lease = Acquire();
            return Native.vs_child_count(Value);
        }
    }

    public int NamedChildCount
    {
        get
        {
            using var lease = Acquire();
            return Native.vs_named_child_count(Value);
        }
    }

    private bool Utf16 => Tree.Encoding == TsEncoding.Utf16;
    private TsPoint Position(TsPoint p) => Utf16 ? new(p.Row, p.Column / 2) : p;
    /// <summary>Zero-based columns in UTF-16 code units for strings or bytes for UTF-8.</summary>
    public TsPoint StartPosition => Position(RawStart);
    public TsPoint EndPosition => Position(RawEnd);
    public int ByteColumn => RawStart.Column;
    public int StartCharIndex => Utf16 ? StartByte / 2 : throw new InvalidOperationException("Expected UTF-16.");
    public int EndCharIndex => Utf16 ? EndByte / 2 : throw new InvalidOperationException("Expected UTF-16.");
    public ReadOnlySpan<char> TextSpan => Tree.Source.AsSpan()[StartCharIndex..EndCharIndex];
    public ReadOnlySpan<byte> Utf8TextSpan => !Utf16 ? Tree.Bytes.AsSpan()[StartByte..EndByte]
        : throw new InvalidOperationException("Expected UTF-8.");
    public string Text => GetText();
    public string GetText() => Utf16 ? TextSpan.ToString() : Encoding.UTF8.GetString(Utf8TextSpan);

    public TsNode? Parent
    {
        get
        {
            using var lease = Acquire();
            Native.vs_parent(Value, out var parent);
            return parent.Id == 0 ? null : new TsNode(Tree, parent);
        }
    }

    public TsNode GetChild(int index) => Child(index, false);
    public TsNode GetNamedChild(int index) => Child(index, true);
    private TsNode Child(int index, bool named)
    {
        if (index < 0) return default;
        using var lease = Acquire();
        Native.vs_child(Value, index, named ? (byte)1 : (byte)0, out var child);
        return new(Tree, child);
    }

    public TsNode? GetChildForField(string field) => TryGetChildForField(field, out var node) ? node : null;
    public unsafe bool TryGetChildForField(string field, out TsNode node)
    {
        ArgumentNullException.ThrowIfNull(field);
        int length = Encoding.UTF8.GetByteCount(field);
        Span<byte> bytes = length <= 256 ? stackalloc byte[length] : new byte[length];
        Encoding.UTF8.GetBytes(field, bytes);
        using var lease = Acquire();
        fixed (byte* ptr = bytes)
        {
            Native.vs_field(Value, ptr, length, out var child);
            node = new(Tree, child);
            return !node.IsNull;
        }
    }

    public bool Equals(TsNode other)
    {
        if (_tree != other._tree) return false;
        if (IsNull) return true;
        using var lease = Acquire();
        return Native.vs_eq(Value, other.Value) != 0;
    }
    public override bool Equals(object? obj) => obj is TsNode node && Equals(node);
    public override int GetHashCode() => HashCode.Combine(_tree, Value.Id);
    public static bool operator ==(TsNode a, TsNode b) => a.Equals(b);
    public static bool operator !=(TsNode a, TsNode b) => !a.Equals(b);

    public ChildList Children => new(this, false);
    public ChildList NamedChildren => new(this, true);
    public ChildList EnumerateChildren() => Children;
    public ChildList EnumerateNamedChildren() => NamedChildren;

    public readonly struct ChildList(TsNode parent, bool named) : IReadOnlyList<TsNode>
    {
        public int Count => named ? parent.NamedChildCount : parent.ChildCount;
        public TsNode this[int index] => parent.Child(index, named);
        public TsNode? FirstOrDefault() => Count == 0 ? null : this[0];
        public TsNode? LastOrDefault() => Count == 0 ? null : this[Count - 1];
        public Enumerator GetEnumerator() => new(this);
        IEnumerator<TsNode> IEnumerable<TsNode>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public struct Enumerator(ChildList children) : IEnumerator<TsNode>
    {
        private readonly int _count = children.Count;
        private int _index = -1;
        public TsNode Current => children[_index];
        object IEnumerator.Current => Current;
        public bool MoveNext() => ++_index < _count;
        public void Reset() => _index = -1;
        public void Dispose() { }
    }
}
