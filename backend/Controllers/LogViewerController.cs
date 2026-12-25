using Microsoft.AspNetCore.Mvc;
using LogViewer.Api.Services;

namespace LogViewer.Api.Controllers;

public class LogViewerController(LogCacheService cache) : Controller
{
    private readonly LogCacheService _cache = cache;

    public async Task<IActionResult> Index()
    {
        // 从缓存获取统计数据
        var (todayErrorCount, totalCount, lastLogTime) = await _cache.GetStatsAsync();

        ViewData["TodayErrorCount"] = todayErrorCount;
        ViewData["TotalCount"] = totalCount;
        ViewData["LastLogTime"] = lastLogTime > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(lastLogTime).ToString("yyyy-MM-dd HH:mm:ss")
            : "—";

        return View();
    }
}
