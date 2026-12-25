using MongoDB.Driver;
using LogViewer.Api.Data;

var builder = WebApplication.CreateBuilder(args);

// ===== 0. 缓存服务 =====
builder.Services.AddSingleton<LogViewer.Api.Services.LogCacheService>();

// ===== 1. 飞书通知服务 =====
builder.Services.AddScoped<LogViewer.Api.Services.FeishuNotifier>();

// ===== 1. 数据库配置 =====
var mongo = builder.Configuration.GetRequiredSection("MongoDB");
var settings = MongoClientSettings.FromConnectionString(mongo["ConnectionString"]
    ?? throw new InvalidOperationException("缺少 MongoDB:ConnectionString 配置"));
var username = mongo["Username"];
var password = mongo["Password"];
if (string.IsNullOrWhiteSpace(username) != string.IsNullOrEmpty(password))
    throw new InvalidOperationException("MongoDB 用户名和密码必须同时填写或同时留空");
if (!string.IsNullOrWhiteSpace(username))
    settings.Credential = MongoCredential.CreateCredential(mongo["AuthSource"] ?? "admin", username, password);

builder.Services.AddSingleton<IMongoClient>(_ => new MongoClient(settings));
builder.Services.AddSingleton<AppDbContext>();

// ===== 2. MVC + Razor（开发环境支持修改视图不重启）=====
builder.Services.AddControllersWithViews()
    .AddRazorRuntimeCompilation();

// ===== 3. Swagger（仅开发环境）=====
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new() { Title = "LogViewer API", Version = "v1" });
});

// ===== 4. CORS =====
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

var app = builder.Build();

// ===== 5. 路径基地址（支持 /logViewer 子路径部署）=====
var pathBase = app.Configuration["App:PathBase"] ?? "";
app.UsePathBase("/" + pathBase.TrimStart('/'));

// ===== 5.1 静态文件（支持 /logViewer/css/app.css）=====
app.UseStaticFiles();

// ===== 6. 中间件顺序 =====
// Swagger
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "LogViewer API v1"));
}

app.UseCors();

// MVC + API 路由（统一加 pathBase 前缀）
app.MapControllers();
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=LogViewer}/{action=Index}/{id?}"
);

// 启动前确认日志库可用，并同步查询索引和过期策略。
await app.Services.GetRequiredService<AppDbContext>().EnsureIndexesAsync();

// 启动时异步加载缓存
_ = Task.Run(async () =>
{
    await Task.Delay(500); // 等待服务完全启动
    try
    {
        var cache = app.Services.GetRequiredService<LogViewer.Api.Services.LogCacheService>();
        await cache.WarmUpAsync();
        Console.WriteLine("[Cache] 缓存预热完成");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[Cache] 缓存预热失败: {ex.Message}");
    }
});

app.Run();
