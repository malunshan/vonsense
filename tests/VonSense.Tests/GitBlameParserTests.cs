using VonSense.Core.Localization;
using VonSense.Core.Models;
using VonSense.Git.Parsers;
using Xunit;

namespace VonSense.Tests;

[Collection("Localization")]
public class GitBlameParserTests
{
    [Fact]
    public void Parse_ShouldCacheCommitMetaAndHandleUncommittedLines()
    {
        const string sha1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string sha0 = "0000000000000000000000000000000000000000";

        var porcelain =
            $"{sha1} 1 1 2\n" +
            "author Alice\n" +
            "author-time 1700000000\n" +
            "author-tz +0800\n" +
            "summary Initial implementation\n" +
            "filename src/Foo.cs\n" +
            "\tusing System;\n" +
            $"{sha1} 2 2\n" +
            "\tnamespace Demo;\n" +
            $"{sha0} 3 3 1\n" +
            "author Not Committed Yet\n" +
            "author-time 1700001000\n" +
            "author-tz +0800\n" +
            "summary Version of src/Foo.cs from working tree\n" +
            "filename src/Foo.cs\n" +
            "\tclass Bar {}\n";

        var previousMode = AppLocalization.CurrentMode;
        try
        {
            AppLocalization.SetLanguage(AppLanguageMode.ZhCn);
            var doc = GitBlameParser.Parse("/repo", "HEAD", "src/Foo.cs", porcelain);

            Assert.Equal(3, doc.Lines.Count);
            Assert.Same(doc.Lines[0].CommitSha, doc.Lines[1].CommitSha);
            Assert.Same(doc.Lines[0].ShortSha, doc.Lines[1].ShortSha);
            Assert.Equal("Alice", doc.Lines[0].Author);
            Assert.Equal("Alice", doc.Lines[1].Author);
            Assert.Equal("Initial implementation", doc.Lines[1].Summary);
            Assert.False(doc.Lines[0].IsUncommitted);
            Assert.True(doc.Lines[2].IsUncommitted);
            Assert.Equal("工作区", doc.Lines[2].ShortSha);

            AppLocalization.SetLanguage(AppLanguageMode.EnUs);
            var docEn = GitBlameParser.Parse("/repo", "HEAD", "src/Foo.cs", porcelain);
            Assert.Equal("Working", docEn.Lines[2].ShortSha);
            Assert.Equal("Uncommitted", docEn.Lines[2].Author);
        }
        finally
        {
            AppLocalization.SetLanguage(previousMode);
        }
    }
}
