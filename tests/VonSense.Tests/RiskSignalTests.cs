using VonSense.Core.Helpers;
using VonSense.Core.Models;
using VonSense.Intelligence.Signals;
using Xunit;

namespace VonSense.Tests;

public sealed class RiskSignalTests
{
    [Theory]
    [InlineData("a.cs","class X { void F() { lock(cache) { cache.Clear(); } Task.Run(F); } }",RiskKind.None)]
    [InlineData("a.cs","class X { void F() { using var x = db.BeginTransaction(); } }",RiskKind.Transaction)]
    [InlineData("a.cs","class X { void F() { Interlocked.Increment(ref count); } }",RiskKind.Concurrency)]
    [InlineData("a.cpp","void f(){free(ptr);}",RiskKind.Resource)]
    [InlineData("a.cpp","void f(){std::lock_guard<std::mutex> lock(m);}",RiskKind.Concurrency)]
    [InlineData("a.cpp","void f(){std::thread worker(run);}",RiskKind.Concurrency)]
    [InlineData("a.cs","class X { async Task F() { using var file = Open(); await Task.Run(file.Dispose); } }",RiskKind.None)]
    [InlineData("a.cs","class X { void F() { lock(a) { lock(b) {} } } }",RiskKind.Concurrency)]
    [InlineData("a.cs","class X { void F() { ReleaseComPointer(ptr); } }",RiskKind.Resource)]
    [InlineData("a.c","void f(){pthread_mutex_lock(&m);}",RiskKind.Concurrency)]
    [InlineData("a.c","void f(){sqlite3_exec(db,\"BEGIN\",0,0,0);}",RiskKind.Transaction)]
    [InlineData("a.js","Promise.all(tasks); // new Worker()",RiskKind.None)]
    [InlineData("a.ts","new Worker('run');",RiskKind.Concurrency)]
    [InlineData("a.js","fs.close(fd);",RiskKind.Resource)]
    [InlineData("a.ts","prisma.$transaction(fn);",RiskKind.Transaction)]
    [InlineData("a.js","db.query('  ; start   transaction; ');",RiskKind.Transaction)]
    [InlineData("a.c","void f(){PQexec(conn,\"  ; START TRANSACTION;\");}",RiskKind.Transaction)]
    [InlineData("a.js","db.query('START JOB');",RiskKind.None)]
    [InlineData("a.cs","class W { async Task Run() { await _gate.WaitAsync(); _gate.Release(); } private readonly SemaphoreSlim _gate = new(1,1); }",RiskKind.Concurrency)]
    [InlineData("a.cs","class W { void Read() { _rw.EnterReadLock(); } private readonly ReaderWriterLockSlim _rw = new(); }",RiskKind.Concurrency)]
    [InlineData("a.cs","class W { void Clean() { _pool.Release(); } }",RiskKind.None)]
    public void ExplicitBoundaries(string path,string code,RiskKind expected)
    {
        var hits = SyntaxSignalWalker.Analyze(path,code).Items.Where(e => e.Strong && e.Kind == SignalKind.Risk);
        if (expected == RiskKind.None) Assert.Empty(hits);
        else Assert.Contains(hits,e => e.Risk == expected);
    }
}
