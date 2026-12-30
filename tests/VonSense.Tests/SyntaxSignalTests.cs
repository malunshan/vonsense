using VonSense.Core.Helpers;
using VonSense.Core.Models;
using VonSense.Intelligence.Dependencies.Extractors;
using VonSense.Intelligence.Signals;
using Xunit;

namespace VonSense.Tests;

public sealed class SyntaxSignalTests
{
    [Theory]
    [InlineData("a.cs","class P { static void Main(string[] args) {} }")]
    [InlineData("a.cs","class C { [Authorize, HttpGet(\"/items\")] public void Get() {} }")]
    [InlineData("a.cs","class C { [Authorize, HttpPostAttribute] public void Post() {} }")]
    [InlineData("a.cpp","int main() { return 0; }")]
    [InlineData("a.cpp","extern \"C\" int main(int argc, char** argv) { return 0; }")]
    [InlineData("a.cpp","int WINAPI WinMain(void* a, void* b, char* c, int d) { return 0; }")]
    [InlineData("a.cpp","int APIENTRY wWinMain(void* a, void* b, wchar_t* c, int d) { return 0; }")]
    [InlineData("a.cpp","int __stdcall WinMain(void* a) { return 0; }")]
    [InlineData("a.c","int WINAPI WinMain(void* a) { return 0; }")]
    [InlineData("a.c","int main(void) { return 0; }")]
    [InlineData("a.ts","router.get('/a', handler);")]
    [InlineData("a.js","if (require.main === module) boot();")]
    [InlineData("a.tsx","createRoot(root).render(<App/>);")]
    public void Entries(string path, string source) =>
        Assert.Contains(SyntaxSignalWalker.Analyze(path,source).Items,e => e.Kind == SignalKind.Entry);

    [Theory]
    [InlineData("a.cs","class P { static void Main<T>(string[] args) {} }")]
    [InlineData("a.cpp","class Foo { int main() { return 0; } };")]
    [InlineData("a.cpp","struct Bar { int main() { return 0; } };")]
    [InlineData("a.cpp","class Foo { int main(); }; int Foo::main() { return 0; }")]
    [InlineData("a.cpp","namespace Ns { int main() { return 0; } }")]
    public void NonEntriesAreIgnored(string path, string source) =>
        Assert.DoesNotContain(SyntaxSignalWalker.Analyze(path, source).Items, e => e.Kind == SignalKind.Entry);

    [Theory]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(29)]
    [InlineData(30)]
    public void Decisions(int n)
    {
        var code = "function calc(x){/* if */ const a='if';" + string.Concat(Enumerable.Repeat("if(x)x++;", n-1)) + "}";
        var items = SyntaxSignalWalker.Analyze("p.js",code).Items;
        Assert.Equal(n >= 20,items.Any(e => e.Score == n));
        Assert.Equal(n >= 30,items.Any(e => e.Strong));
    }

    [Theory]
    [InlineData("f.cs","class C { int X(int n) {", "} }")]
    [InlineData("f.cpp","int f(int n){","}")]
    [InlineData("f.c","int f(int n){","}")]
    [InlineData("f.tsx","function f(n:number) {","}")]
    public void ShortCircuitOperators(string path,string prefix,string suffix)
    {
        var source = prefix + string.Concat(Enumerable.Repeat("if (n > 2 && n < 5) n++;",15)) + "return n;" + suffix;
        Assert.Contains(SyntaxSignalWalker.Analyze(path,source).Items, e => e.Score == 31);
    }

    [Fact]
    public void CSharpSwitchStatement_CountsCasesAndWhenClausesWithoutCountingDefault()
    {
        // Base 1 + 15 plain cases + 2 guarded cases (case + when = 4) + 1 default (0) = 20
        var cases = string.Concat(Enumerable.Range(1, 15).Select(i => $"case {i}: return {i}; "));
        var source = $$"""
            class C {
                int F(int x) {
                    switch (x) {
                        {{cases}}
                        case > 100 when x < 200: return 100;
                        case < 0 when x > -10: return -1;
                        default: return 0;
                    }
                }
            }
            """;
        var hit = Assert.Single(SyntaxSignalWalker.Analyze("sw.cs", source).Items, e => e.Rule == "Complexity");
        Assert.Equal(20, hit.Score);
    }

    [Fact]
    public void CSharpSwitchExpression_CountsNonDiscardArmsAndWhenClauses()
    {
        // Base 1 + 17 constant arms + 1 relational arm with when (+2) + discard arm (0) = 20
        var arms = string.Concat(Enumerable.Range(1, 17).Select(i => $"{i} => {i}, "));
        var source = $$"""
            class C {
                int F(int x) => x switch {
                    {{arms}}
                    > 100 when x < 200 => 100,
                    _ => 0
                };
            }
            """;
        var hit = Assert.Single(SyntaxSignalWalker.Analyze("swe.cs", source).Items, e => e.Rule == "Complexity");
        Assert.Equal(20, hit.Score);
    }

    [Fact]
    public void CppAndJsSwitch_CountCasesAndSkipDefault()
    {
        var cppCases = string.Concat(Enumerable.Range(1, 19).Select(i => $"case {i}: return {i}; "));
        var cpp = $"int f(int x) {{ switch (x) {{ {cppCases} default: return 0; }} }}";
        Assert.Contains(SyntaxSignalWalker.Analyze("sw.cpp", cpp).Items, e => e.Rule == "Complexity" && e.Score == 20);

        var jsCases = string.Concat(Enumerable.Range(1, 19).Select(i => $"case {i}: return {i}; "));
        var js = $"function f(x) {{ switch (x) {{ {jsCases} default: return 0; }} }}";
        Assert.Contains(SyntaxSignalWalker.Analyze("sw.js", js).Items, e => e.Rule == "Complexity" && e.Score == 20);
    }

    [Fact]
    public void LiteralsAreSkippedWhileInterpolationsRemainAnalyzed()
    {
        var ifs = string.Concat(Enumerable.Repeat("if (x > 0) x++;", 18));
        var cs = """"
            class C {
                string F(int x) {
                    var a = @"if (x > 0 && x < 2) {}";
                    var b = """if (x > 0 && x < 2) {}""";
                    var c = '?';
                    var d = $"val {(x > 0 ? 1 : 2)}";
            """" + "\n" + ifs + "\nreturn a + b + c + d; } }";
        // Base 1 + 1 ternary inside interpolation + 18 ifs = 20 (literals ignored)
        var csHit = Assert.Single(SyntaxSignalWalker.Analyze("lit.cs", cs).Items, e => e.Rule == "Complexity");
        Assert.Equal(20, csHit.Score);

        var ts = "function f(x: number) { const s = `hello ${x > 0 ? 1 : 2} if (x) {}`; " +
            string.Concat(Enumerable.Repeat("if (x > 0) x++;", 18)) + " return s; }";
        var tsHit = Assert.Single(SyntaxSignalWalker.Analyze("lit.ts", ts).Items, e => e.Rule == "Complexity");
        Assert.Equal(20, tsHit.Score);

        var cpp = "void f(int x) { const char* s = R\"(if (x && y) {})\"; char c = '?'; " +
            string.Concat(Enumerable.Repeat("if (x > 0) x++;", 19)) + " }";
        var cppHit = Assert.Single(SyntaxSignalWalker.Analyze("lit.cpp", cpp).Items, e => e.Rule == "Complexity");
        Assert.Equal(20, cppHit.Score);
    }

    [Fact]
    public void PackageJsonBinFacts_NormalizesAndBlocksTraversalAndDeepObjects()
    {
        var validSingle = PackageJsonDependencyExtractor.BinFacts("""{ "name": "app", "bin": "././bin/./cli.js" }""");
        var singleHit = Assert.Single(validSingle.Items);
        Assert.Equal("bin/cli.js", singleHit.Detail);

        var mixedObject = PackageJsonDependencyExtractor.BinFacts("""
            {
              "name": "app",
              "bin": {
                "ok-slash": "././tools/run.js",
                "ok-win": ".\\scripts\\cli.js",
                "bad-backslash": "..\\escape.js",
                "bad-forward": "../escape.js",
                "bad-inner": "sub\\..\\escape.js",
                "bad-abs": "/usr/bin/app",
                "bad-drive": "C:\\app.js",
                "bad-dot": "./",
                "nested-obj": { "deep": "should-ignore.js" },
                "nested-arr": ["should-ignore-arr.js"]
              }
            }
            """);
        Assert.Equal(["tools/run.js", "scripts/cli.js"], mixedObject.Items.Select(e => e.Detail ?? string.Empty).ToArray());
    }
}
