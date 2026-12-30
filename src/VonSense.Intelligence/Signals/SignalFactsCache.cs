using VonSense.Core.Models;

namespace VonSense.Intelligence.Signals;

internal sealed class SignalFactsCache
{
    private readonly Dictionary<string,ContentFacts> _cache = [];
    private readonly Queue<string> _order = [];
    private int _bytes;
    private static int Size(ContentFacts facts) => 256 + facts.Items.Count * 320;
    internal ContentFacts? Find(string key)
    {
        lock (_cache) return _cache.GetValueOrDefault(key);
    }
    internal void Put(string key, ContentFacts facts)
    {
        lock (_cache)
        {
            if (!_cache.TryAdd(key, facts)) return;
            _order.Enqueue(key);
            _bytes += Size(facts);
            while (_bytes > 4 * 1024 * 1024 || _cache.Count > 4000)
                if (_cache.Remove(_order.Dequeue(), out var old)) _bytes -= Size(old);
        }
    }
}
