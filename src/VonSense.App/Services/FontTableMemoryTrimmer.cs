using System.Runtime.CompilerServices;
using Avalonia.Media.Fonts;

namespace VonSense.App.Services;

internal static class FontTableMemoryTrimmer
{
    // Avalonia 12.2.2 的 GlyfTable.TryLoad 通过此标签向 Skia 请求整份轮廓表。
    // 在首次加载字体前让查询返回缺表，避免在 LOH 上复制和缓存每种字重的 glyf。
    // Skia 仍使用原生轮廓渲染。托管 GetGlyphOutline 和精确墨迹边界将不可用。
    public static void DisableManagedOutlines()
    {
        try
        {
            ref var tag = ref GlyfTag(null);
            if (tag == OpenTypeTag.Parse("glyf")) tag = new OpenTypeTag(uint.MaxValue);
        }
        catch (Exception ex) when (ex is MissingFieldException or MissingMethodException
                                   or TypeLoadException or NotSupportedException)
        {
            // Avalonia 内部实现变更时保留默认加载行为。
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "<Tag>k__BackingField")]
    private static extern ref OpenTypeTag GlyfTag(
        [UnsafeAccessorType("Avalonia.Media.Fonts.Tables.Glyf.GlyfTable, Avalonia.Base")] object? declaringType);
}
