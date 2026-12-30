using System;

namespace Fumo.Coding;

/// <summary>
/// <c>Fumo.Coding</c> 检索与匹配运行时的自适应资源策略与缓存收口入口：
/// 同时依据宿主机静态配置（可用物理内存、逻辑核心数）和当前运行负载（实时内存压力、活跃检索管线数），
/// 动态计算并行 worker 预算、扫描暂存池容量与 <c>NonBacktracking</c> 正则 LRU 容量，并在宿主低载或高压时释放闲置缓存。
/// </summary>
public static class CodingResourceCaches
{
    private const long GiB = 1024L * 1024 * 1024;

    internal readonly record struct MemoryState(
        long TotalAvailableMemoryBytes,
        long MemoryLoadBytes,
        long HighMemoryLoadThresholdBytes,
        int ProcessorCount)
    {
        public static MemoryState Capture()
        {
            var info = GC.GetGCMemoryInfo();
            return new(
                info.TotalAvailableMemoryBytes,
                info.MemoryLoadBytes,
                info.HighMemoryLoadThresholdBytes,
                Environment.ProcessorCount);
        }

        public double LoadRatio
        {
            get
            {
                if (MemoryLoadBytes <= 0) return 0d;
                var denom = HighMemoryLoadThresholdBytes > 0 ? HighMemoryLoadThresholdBytes : TotalAvailableMemoryBytes;
                return denom <= 0 ? 0d : (double)MemoryLoadBytes / denom;
            }
        }

        public bool IsHighPressure => LoadRatio >= 0.82;
        public bool IsElevatedPressure => LoadRatio >= 0.65 && LoadRatio < 0.82;
    }

    internal static int ComputeGrepWorkerCount(MemoryState state, int activePipelines)
    {
        var cores = Math.Max(1, state.ProcessorCount);
        var globalCeiling = state.IsHighPressure
            ? Math.Clamp(cores / 2, 2, 8)
            : state.IsElevatedPressure
                ? Math.Clamp(cores * 3 / 4, 2, 16)
                : Math.Clamp(cores, 2, 24);
        var concurrent = Math.Max(1, activePipelines);
        if (concurrent <= 1) return globalCeiling;
        return Math.Clamp(globalCeiling / concurrent, 1, globalCeiling);
    }

    internal static int ComputeScratchPoolCapacity(MemoryState state)
    {
        var cores = Math.Max(1, state.ProcessorCount);
        var baseCap = state.TotalAvailableMemoryBytes switch
        {
            <= 0 => Math.Clamp(cores, 2, 8),
            <= 8 * GiB => Math.Clamp(cores / 2, 2, 4),
            <= 16 * GiB => Math.Clamp(cores, 2, 8),
            <= 32 * GiB => Math.Clamp(cores, 2, 12),
            _ => Math.Clamp(cores, 2, 16),
        };
        if (state.IsHighPressure) return Math.Max(2, baseCap / 4);
        if (state.IsElevatedPressure) return Math.Max(2, baseCap / 2);
        return baseCap;
    }

    internal static int ComputeRegexCacheCapacity(MemoryState state)
    {
        var baseCap = state.TotalAvailableMemoryBytes switch
        {
            <= 0 => 8,
            <= 8 * GiB => 4,
            <= 16 * GiB => 8,
            <= 32 * GiB => 12,
            _ => 16,
        };
        if (state.IsHighPressure) return Math.Max(2, baseCap / 4);
        if (state.IsElevatedPressure) return Math.Max(3, baseCap / 2);
        return baseCap;
    }

    internal static TimeSpan ComputeRegexIdleTtl(MemoryState state) =>
        state.IsHighPressure
            ? TimeSpan.FromSeconds(30)
            : state.IsElevatedPressure
                ? TimeSpan.FromMinutes(2)
                : TimeSpan.FromMinutes(5);

    /// <summary>
    /// 裁剪 <c>Fumo.Coding</c> 内部的闲置扫描暂存与正则自动机缓存（纯内存释放，零 GC 停顿）。
    /// <paramref name="aggressive"/> 为 true 时（如空闲归还或高内存压力）直接清空过期/全部可重建缓存。
    /// </summary>
    public static int Trim(bool aggressive = false)
    {
        var trimmed = 0;
        trimmed += GrepFileScanner.TrimScratchPool(aggressive);
        trimmed += GrepMatcher.TrimRegexCache(aggressive);
        return trimmed;
    }
}
