using System.Runtime.InteropServices;

namespace VonSense.TreeSitter;

[StructLayout(LayoutKind.Sequential)]
internal struct NativeNode
{
    internal uint A, B, C, D;
    internal nint Id, Tree;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeCursor
{
    internal nint Tree, Id;
    internal uint A, B, C;
}

internal static unsafe partial class Native
{
    private const string Lib = "libtree-sitter-bundle";

    [LibraryImport(Lib)]
    internal static partial void vs_root(nint tree, out NativeNode result);

    [LibraryImport(Lib)]
    internal static partial void vs_parent(in NativeNode node, out NativeNode result);

    [LibraryImport(Lib)]
    internal static partial void vs_child(in NativeNode node, int index, byte named, out NativeNode result);

    [LibraryImport(Lib)]
    internal static partial void vs_field(in NativeNode node, byte* name, int length, out NativeNode result);

    [LibraryImport(Lib)]
    internal static partial byte vs_eq(in NativeNode a, in NativeNode b);

    [LibraryImport(Lib)]
    internal static partial void vs_cursor_new(in NativeNode node, out NativeCursor cursor);

    [LibraryImport(Lib)]
    internal static partial void vs_cursor_node(ref NativeCursor cursor, out NativeNode result);

    [LibraryImport(Lib)]
    internal static partial void vs_cursor_reset(ref NativeCursor cursor, in NativeNode node);

    [LibraryImport(Lib)]
    internal static partial nint vs_type(in NativeNode node);

    [LibraryImport(Lib)]
    internal static partial int vs_start_byte(in NativeNode node);

    [LibraryImport(Lib)]
    internal static partial int vs_end_byte(in NativeNode node);

    [LibraryImport(Lib)]
    internal static partial TsPoint vs_start_point(in NativeNode node);

    [LibraryImport(Lib)]
    internal static partial TsPoint vs_end_point(in NativeNode node);

    [LibraryImport(Lib)]
    internal static partial byte vs_has_error(in NativeNode node);

    [LibraryImport(Lib)]
    internal static partial byte vs_is_error(in NativeNode node);

    [LibraryImport(Lib)]
    internal static partial byte vs_is_missing(in NativeNode node);

    [LibraryImport(Lib)]
    internal static partial byte vs_is_named(in NativeNode node);

    [LibraryImport(Lib)]
    internal static partial int vs_child_count(in NativeNode node);

    [LibraryImport(Lib)]
    internal static partial int vs_named_child_count(in NativeNode node);

    [LibraryImport(Lib)]
    internal static partial uint ts_language_abi_version(nint language);

    [LibraryImport(Lib)]
    internal static partial nint ts_parser_new();

    [LibraryImport(Lib)]
    internal static partial void ts_parser_delete(nint parser);

    [LibraryImport(Lib)]
    internal static partial byte ts_parser_set_language(nint parser, nint language);

    [LibraryImport(Lib)]
    internal static partial nint ts_parser_parse_string_encoding(nint parser, nint oldTree, void* source, int length, int encoding);

    [LibraryImport(Lib)]
    internal static partial void ts_tree_delete(nint tree);

    [LibraryImport(Lib)]
    internal static partial void ts_tree_cursor_delete(ref NativeCursor cursor);

    [LibraryImport(Lib)]
    internal static partial nint ts_tree_cursor_current_field_name(ref NativeCursor cursor);

    [LibraryImport(Lib)]
    internal static partial byte ts_tree_cursor_goto_first_child(ref NativeCursor cursor);

    [LibraryImport(Lib)]
    internal static partial byte ts_tree_cursor_goto_next_sibling(ref NativeCursor cursor);

    [LibraryImport(Lib)]
    internal static partial byte ts_tree_cursor_goto_parent(ref NativeCursor cursor);

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_c();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_cpp();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_c_sharp();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_python();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_javascript();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_typescript();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_tsx();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_go();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_rust();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_java();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_json();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_yaml();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_html();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_css();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_bash();

    [LibraryImport(Lib)]
    internal static partial nint tree_sitter_kotlin();
}
