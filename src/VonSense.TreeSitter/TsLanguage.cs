using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace VonSense.TreeSitter;

public enum TsBuiltinLanguage
{
    C, Cpp, CSharp, Python, JavaScript, TypeScript, Tsx, Go, Rust, Java, Json, Yaml, Html, Css, Bash, Kotlin
}

[StructLayout(LayoutKind.Sequential)]
public readonly record struct TsPoint(int Row, int Column);
public enum TsEncoding { Utf16, Utf8 }

// Each native owner holds its dependency until native cleanup, including on the finalizer path.
internal sealed class Owner : SafeHandle
{
    private readonly Action<nint> _delete;
    private readonly SafeHandle? _parent;

    internal Owner(nint value, Action<nint> delete, SafeHandle? parent = null) : base(0, true)
    {
        if (value == 0) throw new InvalidOperationException("Tree-sitter returned a null handle.");
        _delete = delete;
        var held = false;
        try
        {
            parent?.DangerousAddRef(ref held);
        }
        catch
        {
            delete(value);
            throw;
        }
        _parent = parent;
        SetHandle(value);
    }

    public override bool IsInvalid => handle == 0;

    protected override bool ReleaseHandle()
    {
        _delete(handle);
        _parent?.DangerousRelease();
        return true;
    }
}

internal sealed class ExternalLibraryHandle : SafeHandle
{
    internal ExternalLibraryHandle(nint library) : base(0, true) => SetHandle(library);
    public override bool IsInvalid => handle == 0;
    protected override bool ReleaseHandle()
    {
        NativeLibrary.Free(handle);
        return true;
    }
}

internal readonly ref struct Lease
{
    private readonly SafeHandle _owner;
    internal Lease(SafeHandle owner)
    {
        var held = false;
        owner.DangerousAddRef(ref held);
        _owner = owner;
    }
    internal nint Value => _owner.DangerousGetHandle();
    public void Dispose() => _owner.DangerousRelease();
}

public sealed class TsLanguage : IDisposable
{
    internal readonly Owner Handle;
    internal readonly ConcurrentDictionary<nint, string> Types = new();
    public uint AbiVersion { get; }

    private TsLanguage(nint address, ExternalLibraryHandle? library = null)
    {
        if (address == 0) throw new InvalidOperationException("Null language pointer.");
        AbiVersion = Native.ts_language_abi_version(address);
        if (AbiVersion is < 13 or > 15)
            throw new NotSupportedException($"Unsupported Tree-sitter language ABI {AbiVersion}.");
        Handle = new Owner(address, static _ => { }, library);
    }

    public static TsLanguage GetBuiltin(TsBuiltinLanguage language) => new(language switch
    {
        TsBuiltinLanguage.C => Native.tree_sitter_c(),
        TsBuiltinLanguage.Cpp => Native.tree_sitter_cpp(),
        TsBuiltinLanguage.CSharp => Native.tree_sitter_c_sharp(),
        TsBuiltinLanguage.Python => Native.tree_sitter_python(),
        TsBuiltinLanguage.JavaScript => Native.tree_sitter_javascript(),
        TsBuiltinLanguage.TypeScript => Native.tree_sitter_typescript(),
        TsBuiltinLanguage.Tsx => Native.tree_sitter_tsx(),
        TsBuiltinLanguage.Go => Native.tree_sitter_go(),
        TsBuiltinLanguage.Rust => Native.tree_sitter_rust(),
        TsBuiltinLanguage.Java => Native.tree_sitter_java(),
        TsBuiltinLanguage.Json => Native.tree_sitter_json(),
        TsBuiltinLanguage.Yaml => Native.tree_sitter_yaml(),
        TsBuiltinLanguage.Html => Native.tree_sitter_html(),
        TsBuiltinLanguage.Css => Native.tree_sitter_css(),
        TsBuiltinLanguage.Bash => Native.tree_sitter_bash(),
        TsBuiltinLanguage.Kotlin => Native.tree_sitter_kotlin(),
        _ => throw new ArgumentOutOfRangeException(nameof(language))
    });

    /// <summary>Loads a trusted native grammar with a TSLanguage* factory symbol.</summary>
    public static unsafe TsLanguage LoadExternal(string libraryPath, string symbolName)
    {
        using var library = new ExternalLibraryHandle(NativeLibrary.Load(libraryPath));
        var factory = (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(library.DangerousGetHandle(), symbolName);
        return new TsLanguage(factory(), library);
    }

    public void Dispose() => Handle.Dispose();
}
