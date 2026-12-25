using LogViewer.Api.Data;
using LogViewer.Api.Dtos;
using LogViewer.Api.Models;
using MongoDB.Driver;
using MongoDB.Driver.Linq;

namespace LogViewer.Api.Services;

public class LogCacheService(AppDbContext db, ILogger<LogCacheService> logger, IConfiguration config)
{
    private readonly int _maxLogs = config.GetValue("Cache:MaxLogs", 5000);
    private readonly int _cacheDays = config.GetValue("Cache:CacheDays", 7);
    private readonly int _refreshCooldownSeconds = config.GetValue("Cache:RefreshCooldownSeconds", 3);
    private readonly object _gate = new();
    private readonly SemaphoreSlim _rebuild = new(1, 1);
    private List<ErrorLog>? _cache;
    private List<ErrorLog>? _pending;
    private long _lastRefreshTimeMs;

    private DateTime CacheStart => DateTime.UtcNow.AddDays(-Math.Min(_cacheDays,
        db.RetentionDays > 0 ? db.RetentionDays : _cacheDays));

    public Task WarmUpAsync() => RebuildCacheAsync();

    public void AppendLog(ErrorLog log)
    {
        lock (_gate)
        {
            _pending?.Add(log);
            if (_cache == null || _cache.Any(l => l.Id == log.Id)) return;
            var index = _cache.FindIndex(l => l.CreatedAt < log.CreatedAt ||
                (l.CreatedAt == log.CreatedAt && l.Id < log.Id));
            _cache.Insert(index < 0 ? _cache.Count : index, log);
            if (_cache.Count > _maxLogs) _cache.RemoveAt(_maxLogs);
        }
    }

    private async Task RebuildCacheAsync(bool force = false)
    {
        await _rebuild.WaitAsync();
        try
        {
            lock (_gate)
            {
                if (!force && _cache != null) return;
                _pending = new();
            }
            var cutoff = CacheStart;
            var logs = await db.ErrorLogs.Find(l => l.CreatedAt >= cutoff)
                .SortByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id)
                .Limit(_maxLogs).ToListAsync();
            lock (_gate)
            {
                // 合并查询期间完成的上报，避免刷新丢失新日志。
                _cache = logs.Concat(_pending).DistinctBy(l => l.Id)
                    .OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id)
                    .Take(_maxLogs).ToList();
                logger.LogInformation("[Cache] 缓存重建完成，共 {Count} 条", _cache.Count);
            }
        }
        finally
        {
            lock (_gate) _pending = null;
            _rebuild.Release();
        }
    }

    public double GetCooldownRemainingSeconds()
    {
        var elapsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Interlocked.Read(ref _lastRefreshTimeMs);
        return Math.Max(0, _refreshCooldownSeconds - elapsed / 1000.0);
    }

    public async Task<(bool success, double cooldownRemaining)> RefreshAsync()
    {
        lock (_gate)
        {
            var remaining = GetCooldownRemainingSeconds();
            if (remaining > 0) return (false, remaining);
            Interlocked.Exchange(ref _lastRefreshTimeMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        await RebuildCacheAsync(true);
        return (true, 0);
    }

    private ErrorLog[]? Snapshot(DateTime start)
    {
        lock (_gate)
        {
            // 缓存达到上限时，不能用不完整的数据计算历史分页和统计。
            if (_cache == null || _maxLogs <= 0 ||
                (_cache.Count >= _maxLogs && start <= _cache[^1].CreatedAt)) return null;
            return _cache.ToArray();
        }
    }

    public async Task<LogPagedResultDto> QueryAsync(LogQueryDto query)
    {
        var start = query.start_time is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(query.start_time.Value).UtcDateTime : DateTime.MinValue;
        var end = query.end_time is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(query.end_time.Value).UtcDateTime : DateTime.UtcNow;
        var cached = start < CacheStart ? null : Snapshot(start);
        IQueryable<ErrorLog> logs = cached == null ? db.ErrorLogs.AsQueryable() : cached.AsQueryable();
        logs = logs.Where(l => l.CreatedAt >= start && l.CreatedAt <= end);
        if (!string.IsNullOrWhiteSpace(query.level)) logs = logs.Where(l => l.Level == query.level);
        if (!string.IsNullOrWhiteSpace(query.cluster_name)) logs = logs.Where(l => l.ClusterName == query.cluster_name);
        if (!string.IsNullOrWhiteSpace(query.node_name)) logs = logs.Where(l => l.NodeName == query.node_name);
        if (!string.IsNullOrWhiteSpace(query.tag)) logs = logs.Where(l => l.Tag == query.tag);
        if (!string.IsNullOrWhiteSpace(query.keyword)) logs = logs.Where(l => l.Msg.Contains(query.keyword));

        var total = cached == null ? await logs.CountAsync() : logs.Count();
        var page = Math.Max(1, query.page);
        var pageSize = Math.Clamp(query.page_size, 1, 100);
        var batch = logs.OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id)
            .Skip((page - 1) * pageSize).Take(pageSize);
        var items = cached == null ? await batch.ToListAsync() : batch.ToList();
        return new LogPagedResultDto
        {
            Items = items.ConvertAll(l => l.ToDto()), Total = total, Page = page, PageSize = pageSize
        };
    }

    public async Task<(int todayErrorCount, int totalCount, long lastLogTime)> GetStatsAsync()
    {
        var today = DateTime.UtcNow.AddHours(8).Date.AddHours(-8);
        var start = CacheStart;
        var cached = Snapshot(start);
        if (cached != null)
        {
            return (cached.Count(l => l.Level == "error" && l.CreatedAt >= today),
                cached.Count(l => l.CreatedAt >= start),
                cached.Where(l => l.CreatedAt >= start).MaxBy(l => l.CreatedAt)?.TimeMs ?? 0);
        }
        var logs = db.ErrorLogs.AsQueryable().Where(l => l.CreatedAt >= start);
        var errors = await logs.CountAsync(l => l.Level == "error" && l.CreatedAt >= today);
        var count = await logs.CountAsync();
        var last = await logs.OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id)
            .Select(l => l.TimeMs).FirstOrDefaultAsync();
        return (errors, count, last);
    }
}
