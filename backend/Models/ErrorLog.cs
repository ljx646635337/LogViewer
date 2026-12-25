using LogViewer.Api.Dtos;

namespace LogViewer.Api.Models;

public class ErrorLog
{
    public long Id { get; set; }
    public string Level { get; set; } = "error";
    public string ClusterName { get; set; } = "";
    public string NodeName { get; set; } = "";
    public string Tag { get; set; } = "";
    public string Title { get; set; } = "";
    public string Msg { get; set; } = "";
    public string? Traceback { get; set; }
    public long TimeMs { get; set; }

    // 与 BSON 日期精度一致，避免缓存和数据库在毫秒边界返回不同结果。
    public DateTime CreatedAt { get; set; } = DateTimeOffset.FromUnixTimeMilliseconds(
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).UtcDateTime;

    public LogItemDto ToDto() => new()
    {
        Id = Id, Level = Level, ClusterName = ClusterName, NodeName = NodeName,
        Tag = Tag, Title = Title, Msg = Msg, Traceback = Traceback, TimeMs = TimeMs,
        // 保留原接口的北京时间（不带时区后缀）。
        CreatedAt = DateTime.SpecifyKind(CreatedAt.AddHours(8), DateTimeKind.Unspecified)
    };
}
