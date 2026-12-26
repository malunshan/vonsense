namespace VonSense.Core.Helpers;

public readonly record struct MemoryTrimPolicy(GCCollectionMode Mode, bool DrainFinalizers)
{
    public static int DelayMilliseconds(bool hasActiveTab) => hasActiveTab ? 500 : 180;

    // 关页后可能长期没有新分配，不能依赖下一次分配或 Optimized 模式触发回收。
    public static MemoryTrimPolicy Select(bool hasActiveTab, long heapBytes, long loadBytes, long highThreshold)
    {
        if (!hasActiveTab) return new(GCCollectionMode.Aggressive, DrainFinalizers: true);

        var highPressure = highThreshold > 0 && loadBytes >= highThreshold;
        var largeHeap = heapBytes >= 128L * 1024 * 1024;
        return new(highPressure || largeHeap ? GCCollectionMode.Aggressive : GCCollectionMode.Forced,
            DrainFinalizers: false);
    }

    // 切换或新开多个仓库会成批淘汰上一仓库的列表与文件快照，降低压缩阈值并排空终结器队列。
    public static MemoryTrimPolicy Select(
        bool hasActiveTab, long heapBytes, long loadBytes, long highThreshold, bool repoSwitched)
    {
        if (!repoSwitched)
        {
            return Select(hasActiveTab, heapBytes, loadBytes, highThreshold);
        }

        if (!hasActiveTab) return new(GCCollectionMode.Aggressive, DrainFinalizers: true);

        var highPressure = highThreshold > 0 && loadBytes >= highThreshold;
        var largeHeap = heapBytes >= 48L * 1024 * 1024;
        return new(highPressure || largeHeap ? GCCollectionMode.Aggressive : GCCollectionMode.Forced,
            DrainFinalizers: true);
    }
}
