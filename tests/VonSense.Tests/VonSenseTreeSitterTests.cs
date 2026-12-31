using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using VonSense.Intelligence;
using VonSense.TreeSitter;
using Xunit;

namespace VonSense.Tests;

public sealed class VonSenseTreeSitterTests
{
    [Fact]
    public void LayoutMatchesNativeBridge()
    {
        Assert.Equal(32, Marshal.SizeOf<NativeNode>());
        Assert.Equal(16, Marshal.OffsetOf<NativeNode>(nameof(NativeNode.Id)).ToInt32());
        Assert.Equal(24, Marshal.OffsetOf<NativeNode>(nameof(NativeNode.Tree)).ToInt32());
        Assert.Equal(8, Marshal.SizeOf<TsPoint>());
        var point = new TsPoint(0, 1);
        ref var start = ref Unsafe.As<TsPoint, int>(ref point);
        Assert.Equal((nint)4, Unsafe.ByteOffset(ref start, ref Column(ref point)));

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Column>k__BackingField")]
        static extern ref int Column(ref TsPoint point);

        Assert.Equal(32, Marshal.SizeOf<NativeCursor>());
        Assert.Equal(8, Marshal.OffsetOf<NativeCursor>(nameof(NativeCursor.Id)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<NativeCursor>(nameof(NativeCursor.A)).ToInt32());
    }

    [Theory]
    [InlineData(TsBuiltinLanguage.C, "int x;")]
    [InlineData(TsBuiltinLanguage.Cpp, "class Foo {};")]
    [InlineData(TsBuiltinLanguage.CSharp, "class Foo {}")]
    [InlineData(TsBuiltinLanguage.Python, "print('hello')\n")]
    [InlineData(TsBuiltinLanguage.JavaScript, "let x = 1;")]
    [InlineData(TsBuiltinLanguage.TypeScript, "let x: number = 1;")]
    [InlineData(TsBuiltinLanguage.Tsx, "const x = <div/>;")]
    [InlineData(TsBuiltinLanguage.Go, "package main\nfunc main() {}\n")]
    [InlineData(TsBuiltinLanguage.Rust, "fn main() {}")]
    [InlineData(TsBuiltinLanguage.Java, "class Foo {}")]
    [InlineData(TsBuiltinLanguage.Json, "{\"a\":1}")]
    [InlineData(TsBuiltinLanguage.Yaml, "a: 1\n")]
    [InlineData(TsBuiltinLanguage.Html, "<div>ok</div>")]
    [InlineData(TsBuiltinLanguage.Css, "div { color: red; }")]
    [InlineData(TsBuiltinLanguage.Bash, "echo hello\n")]
    [InlineData(TsBuiltinLanguage.Kotlin, "fun main() {}\n")]
    public void BuiltinGrammar(TsBuiltinLanguage kind, string source)
    {
        using var language = TsLanguage.GetBuiltin(kind);
        Assert.InRange(language.AbiVersion, 13u, 15u);
        using var parser = new TsParser(language);
        using var tree = parser.Parse(source);
        Assert.False(tree.RootNode.HasError);
        Assert.True(tree.RootNode.GetChild(tree.RootNode.ChildCount).IsNull);
        Assert.True(tree.RootNode.GetChild(-1).IsNull);
        Assert.True(tree.RootNode.GetNamedChild(-1).IsNull);
        using var cursor = tree.Walk();
        Assert.True(cursor.GotoFirstChild());
        Assert.Equal(tree.RootNode, cursor.CurrentNode.Parent);
        Assert.Equal(tree.RootNode.GetChild(0), cursor.CurrentNode);
        Assert.True(cursor.GotoParent());
        Assert.Equal(tree.RootNode, cursor.CurrentNode);
    }

    [Fact]
    public void CoordinatesAndSnapshotsRespectEncoding()
    {
        const string source = "{\r\n  \"中文😀\": \"A😀\"}";
        using var language = TsLanguage.GetBuiltin(TsBuiltinLanguage.Json);
        using var parser = new TsParser(language);
        var chars = source.ToCharArray();
        using var text = parser.Parse(chars.AsSpan());
        chars.AsSpan().Clear();
        var pair = text.RootNode.GetNamedChild(0).GetNamedChild(0);
        Assert.True(pair.TryGetChildForField("value", out var value));
        Assert.Null(pair.GetChildForField("missing"));
        Assert.Equal("\"A😀\"", value.TextSpan.ToString());
        Assert.Equal(new TsPoint(1, 10), value.StartPosition);
        Assert.Equal(new TsPoint(1, 15), value.EndPosition);
        Assert.Equal(20, value.ByteColumn);
        Assert.Equal(13, value.StartCharIndex);
        Assert.Equal(36, value.EndByte);
        Assert.Throws<InvalidOperationException>(() => value.Utf8TextSpan.Length);
        var bytes = Encoding.UTF8.GetBytes(source);
        using var utf8 = parser.ParseUtf8(bytes);
        Array.Clear(bytes);
        var other = utf8.RootNode.GetNamedChild(0).GetNamedChild(0).GetChildForField("value")!.Value;
        Assert.Equal(value.Text, other.GetText());
        Assert.Equal(new TsPoint(1, 16), other.StartPosition);
        Assert.Equal(19, other.StartByte);
        Assert.Equal(26, other.EndByte);
        Assert.True(other.Utf8TextSpan.SequenceEqual("\"A😀\""u8));
        Assert.Throws<InvalidOperationException>(() => other.TextSpan.Length);
        Assert.Throws<InvalidOperationException>(() => other.StartCharIndex);
        using var empty = parser.Parse("");
        using var emptyBytes = parser.ParseUtf8(ReadOnlyMemory<byte>.Empty);
        Assert.Empty(empty.RootNode.Text);
        Assert.Empty(emptyBytes.RootNode.Text);
    }

    [Fact]
    public void CursorAndTreeKeepExternalLanguageAlive()
    {
        using var language = TsLanguage.LoadExternal(PathFor("libtree-sitter-bundle"), "tree_sitter_c_sharp");
        using var parser = new TsParser(language);
        language.Dispose();
        using var tree = parser.Parse("class C {}");
        parser.Dispose();
        using var cursor = tree.Walk();
        Assert.True(cursor.GotoFirstChild());
        var declaration = cursor.CurrentNode;
        Assert.True(cursor.GotoFirstChild());
        Assert.True(cursor.GotoNextSibling());
        Assert.Equal("name", cursor.CurrentFieldName);
        Assert.Equal("C", cursor.CurrentNode.Text);
        cursor.Reset(declaration);
        Assert.Equal(declaration, cursor.CurrentNode);
        cursor.Reset();
        tree.Dispose();
        Assert.Equal("compilation_unit", cursor.CurrentNode.Type);
        cursor.Dispose();
        Assert.Throws<ObjectDisposedException>(() => cursor.CurrentNode);
        Assert.Throws<ObjectDisposedException>(() => declaration.Type);
    }

    [Fact]
    public void FailedParentLeaseReleasesNewHandle()
    {
        using var parent = new Owner(1, static _ => { });
        parent.Dispose();
        var released = new List<nint>();
        Assert.Throws<ObjectDisposedException>(() => new Owner(2, released.Add, parent));
        Assert.Equal((nint)2, Assert.Single(released));
    }

    [Fact]
    public void ExternalErrors()
    {
        Assert.Throws<DllNotFoundException>(() => TsLanguage.LoadExternal(PathFor("does_not_exist"), "missing"));
        Assert.Throws<EntryPointNotFoundException>(() => TsLanguage.LoadExternal(PathFor("libtree-sitter-bundle"), "missing"));
        Assert.Throws<NotSupportedException>(() => TsLanguage.LoadExternal(PathFor("invalid_language"), "tree_sitter_invalid"));
    }

    private static string PathFor(string name)
    {
        if (!OperatingSystem.IsWindows() && !name.StartsWith("lib", StringComparison.Ordinal))
            name = "lib" + name;
        var extension = OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() ? ".dylib" : ".so";
        return Path.Combine(AppContext.BaseDirectory, name + extension);
    }

    [Fact]
    public void DisposeDuringNodeReads()
    {
        using var language = TsLanguage.GetBuiltin(TsBuiltinLanguage.Json);
        using var parser = new TsParser(language);
        for (int i = 0; i < 64; i++)
        {
            using var tree = parser.Parse("[1,2]");
            var root = tree.RootNode;
            Parallel.Invoke(tree.Dispose, () =>
            {
                try { _ = root.GetChild(0).Text; }
                catch (ObjectDisposedException) { }
            });
            Assert.Throws<ObjectDisposedException>(() => root.HasError);
        }
    }

    [Theory]
    [InlineData("class A { int[] X = []; }", "collection_expression")]
    [InlineData("unsafe class A { void M(nint p) { var x = *(nint**)p; } }", "pointer_type")]
    [InlineData("static class E { extension(string x) { public int N => x.Length; } }", "extension_declaration")]
    [InlineData("#if DEBUG\nusing System;\n#endif\nclass A {}", "preproc_if")]
    public void ModernCSharp(string source, string kind)
    {
        using var language = TsLanguage.GetBuiltin(TsBuiltinLanguage.CSharp);
        using var parser = new TsParser(language);
        using var tree = parser.Parse(source);
        Assert.False(tree.RootNode.HasError);
        Assert.True(Contains(tree.RootNode));

        bool Contains(TsNode n) => n.Type == kind || n.NamedChildren.Any(Contains);
    }

    [Fact]
    public void RealErrorsAreStillReported()
    {
        const string source = "class A {\nint[] X = [];\nint y = ;\n}";
        using var language = TsLanguage.GetBuiltin(TsBuiltinLanguage.CSharp);
        using var parser = new TsParser(language);
        using var tree = parser.Parse(source);
        Assert.Equal(3, TreeSitterSymbolExtractor.FindFirstRealSyntaxErrorLine(tree.RootNode, SupportedSyntaxLanguage.CSharp, source));
    }
}
