using System.Collections.Concurrent;
using System.Threading.Channels;
using VonSense.Core.Helpers;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;
using VonSense.Intelligence.Dependencies.Extractors;

namespace VonSense.Intelligence.Signals;

public static class SignalDiagnostics
{
    public static long Parses, Hits, Reads;
}

internal sealed class SignalAnalysisSession : IAsyncDisposable
{
    private int _remaining = 4 * 1024 * 1024;
    private readonly SignalFactsCache _cache;
    private readonly bool _all;
    private readonly CancellationToken _ct;
    private readonly Channel<(string Key,string Path,byte[] Data)> _queue =
        Channel.CreateBounded<(string,string,byte[])>(new BoundedChannelOptions(4) { SingleReader = true });
    private readonly Task _worker;
    private readonly ConcurrentDictionary<string,string> _keys = new();
    private readonly ConcurrentDictionary<string, byte> _queued = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string,ContentFacts> _facts = new();
    public SignalAnalysisSession(SignalFactsCache cache, bool all, CancellationToken ct)
    {
        _cache = cache;
        _all = all;
        _ct = ct;
        _worker = Task.Run(ConsumeAsync);
    }

    public bool InScope(string path) => _all || !ProjectSignalScope.IsExcluded(path);

    public bool Cached(string path, string fingerprint)
    {
        if (!InScope(path)) return true;
        var lang = TreeSitterSymbolExtractor.DetectLanguage(path);
        var isPackageJson = Path.GetFileName(path).Equals("package.json", StringComparison.OrdinalIgnoreCase);
        if (!TreeSitterSymbolExtractor.SupportsSignals(lang) && !isPackageJson) return true;
        var key = $"{fingerprint}|{lang}|1";
        _keys[path] = key;
        if (!_facts.ContainsKey(key))
        {
            if (_cache.Find(key) is not { } hit) return false;
            Retain(key,hit);
        }
        Interlocked.Increment(ref SignalDiagnostics.Hits);
        return true;
    }

    public RawExtractionResult Extract(IDependencyExtractor extractor, string path, string fingerprint, string text)
    {
        if (Cached(path, fingerprint)) return extractor.Extract(path,text,_ct);
        if (extractor is ISharedSyntaxExtractor or PackageJsonDependencyExtractor)
            Interlocked.Increment(ref SignalDiagnostics.Reads);
        if (extractor is ISharedSyntaxExtractor shared)
        {
            Interlocked.Increment(ref SignalDiagnostics.Parses);
            var result = shared.ExtractWithFacts(path,text,out var facts,_ct);
            Store(_keys[path],facts);
            return result;
        }
        if (extractor is PackageJsonDependencyExtractor)
            Store(_keys[path],PackageJsonDependencyExtractor.BinFacts(text));
        return extractor.Extract(path,text,_ct);
    }

    private void Retain(string key, ContentFacts facts)
    {
        lock (_facts)
        {
            if (_facts.ContainsKey(key)) return;
            _remaining -= 128 + 320 * facts.Items.Count;
            _facts[key] = _remaining >= 0 ? facts : new([],true);
        }
    }

    private void Store(string key, ContentFacts facts)
    {
        Retain(key,facts);
        _cache.Put(key,facts);
    }

    public ValueTask QueueAsync(string path, byte[] bytes)
    {
        // Keep every path in _keys, but admit only one producer per content/language key.
        if (!_keys.TryGetValue(path, out var key) || _facts.ContainsKey(key) || !_queued.TryAdd(key, 0))
            return ValueTask.CompletedTask;
        Interlocked.Increment(ref SignalDiagnostics.Reads);
        return _queue.Writer.WriteAsync((key, path, bytes), _ct);
    }

    private async Task ConsumeAsync()
    {
        await foreach (var (key,path,bytes) in _queue.Reader.ReadAllAsync(_ct))
        {
            if (_facts.ContainsKey(key)) continue;
            Interlocked.Increment(ref SignalDiagnostics.Parses);
            try { Store(key, SyntaxSignalWalker.Analyze(path,System.Text.Encoding.UTF8.GetString(bytes).TrimStart((char)0xfeff),_ct)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Store(key,new([],true)); }
        }
    }

    public async Task<Dictionary<string,ContentFacts>> FinishAsync()
    {
        _queue.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
        return _keys.ToDictionary(p => p.Key,p => _facts.GetValueOrDefault(p.Value) ?? new ContentFacts([],true));
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        try
        {
            await _worker.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested)
        {
        }
    }
}
