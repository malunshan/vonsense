using VonSense.Core.Helpers;
using VonSense.Core.Models;
using VonSense.Intelligence.Signals;
using Xunit;

namespace VonSense.Tests;

public sealed class SignalBudgetTests
{
    [Fact]
    public void CapsEvidence()
    {
        var facts = SyntaxSignalWalker.Analyze("x.ts",string.Concat(Enumerable.Repeat("new Worker('job');",80)));
        Assert.Equal(32,facts.Items.Count);
        Assert.True(facts.Partial);
    }

    [Fact]
    public void Cancellation() => Assert.Throws<OperationCanceledException>(() =>
        SyntaxSignalWalker.Analyze("x.js","alert(1);",new CancellationToken(true)));

    [Fact]
    public async Task Session_SkipsNonSignalFilesAndSwallowsCancelOnDisposeOnly()
    {
        var cache = new SignalFactsCache();
        await using (var session = new SignalAnalysisSession(cache, all: true, CancellationToken.None))
        {
            Assert.True(session.Cached("dir/foo-package.json", "fp1"));
            Assert.True(session.Cached("src/notes.txt", "fp2"));
            Assert.False(session.Cached("src/script.py", "fp2"));
            Assert.False(session.Cached("dir/package.json", "fp3"));
            Assert.False(session.Cached("src/app.ts", "fp4"));
        }

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await using (var cancelledDispose = new SignalAnalysisSession(cache, all: true, cts.Token))
        {
            // DisposeAsync should swallow OperationCanceledException when _ct is cancelled.
        }

        await using var cancelledFinish = new SignalAnalysisSession(cache, all: true, cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledFinish.FinishAsync());
    }
}
