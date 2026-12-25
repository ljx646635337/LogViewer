using LogViewer.Api.Models;
using MongoDB.Bson;
using MongoDB.Driver;

namespace LogViewer.Api.Data;

public sealed class AppDbContext
{
    private readonly IMongoCollection<BsonDocument> _counters;
    public IMongoCollection<ErrorLog> ErrorLogs { get; }
    public int RetentionDays { get; }

    public AppDbContext(IMongoClient client, IConfiguration config)
    {
        var settings = config.GetRequiredSection("MongoDB");
        var db = client.GetDatabase(settings["DatabaseName"]);
        ErrorLogs = db.GetCollection<ErrorLog>(settings["CollectionName"]);
        _counters = db.GetCollection<BsonDocument>("log_viewer_counters");
        RetentionDays = settings.GetValue<int>("RetentionDays");
        if (RetentionDays < 0 || RetentionDays > int.MaxValue / 86400)
            throw new InvalidOperationException("MongoDB:RetentionDays 超出 TTL 支持范围");
    }

    public async Task InsertAsync(ErrorLog log)
    {
        // 每个集合独立计数，多实例写入仍沿用数字 ID。
        var counter = await _counters.FindOneAndUpdateAsync(
            new BsonDocument("_id", ErrorLogs.CollectionNamespace.CollectionName),
            Builders<BsonDocument>.Update.Inc("value", 1L),
            new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After });
        log.Id = counter["value"].AsInt64;
        await ErrorLogs.InsertOneAsync(log);
    }

    public async Task EnsureIndexesAsync()
    {
        var keys = Builders<ErrorLog>.IndexKeys;
        var sort = keys.Descending(l => l.CreatedAt).Descending(l => l.Id);
        var indexes = ErrorLogs.Indexes;
        await indexes.CreateManyAsync(new CreateIndexModel<ErrorLog>[]
        {
            new(sort),
            new(keys.Combine(keys.Ascending(l => l.Level), sort)),
            new(keys.Combine(keys.Ascending(l => l.ClusterName), sort)),
            new(keys.Combine(keys.Ascending(l => l.NodeName), sort)),
            new(keys.Combine(keys.Ascending(l => l.Tag), sort))
        });

        // 只管理本应用命名的 TTL 索引，保留期变更时不需要 collMod 管理权限。
        const string name = "log_viewer_ttl";
        using var cursor = await indexes.ListAsync();
        var existing = (await cursor.ToListAsync()).SingleOrDefault(i => i["name"] == name);
        var ttl = TimeSpan.FromDays(RetentionDays);
        if (existing != null)
        {
            if (RetentionDays > 0 && existing["expireAfterSeconds"].ToDouble() == ttl.TotalSeconds) return;
            await indexes.DropOneAsync(name);
        }
        if (RetentionDays > 0)
            await indexes.CreateOneAsync(new CreateIndexModel<ErrorLog>(keys.Ascending(l => l.CreatedAt),
                new CreateIndexOptions { Name = name, ExpireAfter = ttl }));
    }
}
