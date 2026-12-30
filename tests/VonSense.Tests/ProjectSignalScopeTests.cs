using VonSense.Core.Helpers;
using VonSense.Core.Models;
using VonSense.Intelligence.Signals;
using Xunit;

namespace VonSense.Tests;

public sealed class ProjectSignalScopeTests
{
    [Theory]
    [InlineData("vendor/a.h", true)]
    [InlineData("src/Foo.Tests/Test.cs", true)]
    [InlineData("src/foo.g.cs", true)]
    [InlineData("packages/foo/index.ts", false)]
    [InlineData("tools/a.cpp", true)]
    [InlineData("components/Contest.cpp", false)]
    [InlineData("spec/a.jsx", true)]
    public void Scope(string path, bool excluded) => Assert.Equal(excluded, ProjectSignalScope.IsExcluded(path));
}
