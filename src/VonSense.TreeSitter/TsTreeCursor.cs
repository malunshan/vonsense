using System.Runtime.InteropServices;

namespace VonSense.TreeSitter;

public sealed class TsTreeCursor : IDisposable
{
    private sealed class CursorHandle : SafeHandle
    {
        internal NativeCursor Cursor;
        private readonly Owner _tree;

        internal CursorHandle(TsNode node) : base(0, true)
        {
            _tree = node.Tree.Handle;
            var held = false;
            _tree.DangerousAddRef(ref held);
            try
            {
                Native.vs_cursor_new(node.Value, out Cursor);
                SetHandle(1);
            }
            catch
            {
                _tree.DangerousRelease();
                throw;
            }
        }

        public override bool IsInvalid => handle == 0;
        protected override bool ReleaseHandle()
        {
            Native.ts_tree_cursor_delete(ref Cursor);
            _tree.DangerousRelease();
            return true;
        }
    }

    private readonly Lock _gate = new();
    private readonly CursorHandle _handle;
    private readonly TsTree _tree;
    internal TsTreeCursor(TsNode node)
    {
        _tree = node.Tree;
        _handle = new(node);
    }

    public TsNode CurrentNode
    {
        get
        {
            using var guard = _gate.EnterScope();
            using var lease = new Lease(_handle);
            Native.vs_cursor_node(ref _handle.Cursor, out var node);
            return new(_tree, node);
        }
    }

    public string? CurrentFieldName
    {
        get
        {
            using var guard = _gate.EnterScope();
            using var lease = new Lease(_handle);
            return Marshal.PtrToStringUTF8(Native.ts_tree_cursor_current_field_name(ref _handle.Cursor));
        }
    }

    public bool GotoFirstChild()
    {
        using var guard = _gate.EnterScope();
        using var lease = new Lease(_handle);
        return Native.ts_tree_cursor_goto_first_child(ref _handle.Cursor) != 0;
    }

    public bool GotoNextSibling()
    {
        using var guard = _gate.EnterScope();
        using var lease = new Lease(_handle);
        return Native.ts_tree_cursor_goto_next_sibling(ref _handle.Cursor) != 0;
    }

    public bool GotoParent()
    {
        using var guard = _gate.EnterScope();
        using var lease = new Lease(_handle);
        return Native.ts_tree_cursor_goto_parent(ref _handle.Cursor) != 0;
    }

    public void Reset() => Reset(_tree.RootNode);
    public void Reset(TsNode node)
    {
        if (node.Tree != _tree) throw new ArgumentException("Node belongs to a different tree.", nameof(node));
        using var guard = _gate.EnterScope();
        using var lease = new Lease(_handle);
        Native.vs_cursor_reset(ref _handle.Cursor, node.Value);
    }

    public void Dispose() => _handle.Dispose();
}
