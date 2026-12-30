namespace VonSense.Core.Helpers;

public static class ProjectSignalScope
{
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "vendor","vendors","third_party","third-party","thirdparty","external","node_modules","bower_components",
        ".yarn",".pnpm","vcpkg_installed","bin","obj","dist","build","out","generated","__generated__",".next",
        "coverage","test","tests","__tests__","spec","specs","fixtures","__mocks__","testing","tool","tools",
        "tooling","benchmarks","scripts"
    };
    private static readonly string[] Generated = [".g.cs",".g.i.cs",".designer.cs",".generated.cs",".generated.cpp",
        ".generated.h",".pb.cc",".pb.h",".min.js",".min.mjs",".bundle.js",".generated.ts",".generated.tsx","Tests.cs"];

    public static bool IsExcluded(string path)
    {
        const StringComparison ci = StringComparison.OrdinalIgnoreCase;
        var parts = path.Replace('\\','/').Split('/');
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var d = parts[i];
            if (Excluded.Contains(d) || d.StartsWith("cmake-build-", ci) || d.EndsWith(".Tests", ci) ||
                d.EndsWith(".UnitTests", ci) || d.EndsWith(".IntegrationTests", ci) ||
                d.Equals("packages", ci) && parts[i+1].Equals(".cache", ci)) return true;
        }
        var name = Path.GetFileNameWithoutExtension(parts[^1]);
        return Generated.Any(s => parts[^1].EndsWith(s, ci)) || name.StartsWith("test_", ci) ||
            name.EndsWith(".test", ci) || name.EndsWith(".spec", ci) || name.EndsWith("_test", ci) || name.EndsWith("_tests", ci);
    }
}
