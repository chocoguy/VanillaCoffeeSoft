
using System.Threading.RateLimiting;
using Api.Helpers;
using Api.Services;
using Api.SQLService;
using Api.WebDataService;
using Dapper;
using Microsoft.AspNetCore.HttpOverrides;


SqlMapper.RemoveTypeMap(typeof(DateTime));
SqlMapper.RemoveTypeMap(typeof(DateTime?));
SqlMapper.AddTypeHandler(new SqliteDateTimeHandler());
SqlMapper.AddTypeHandler(new SqliteNullableDateTimeHandler());

var builder = WebApplication.CreateBuilder(args);
var malApiKey = builder.Configuration.GetSection("MalClientId").Value;
var metraApiKey = builder.Configuration.GetSection("MetraGtfsKey").Value;
var systemVersion = builder.Configuration.GetSection("SystemVersion").Value;


builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();

builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.Logging.AddFilter("System", LogLevel.Warning);
builder.Logging.AddFilter("Api", LogLevel.Information);



//Services

builder.Services.AddScoped<IAnimeRespository, AnimeRepository>();
builder.Services.AddScoped<IWindyPointsRepository, WindyPointsRepository>();
builder.Services.AddScoped<IBlueTrainsRepository, BlueTrainsRepository>();
builder.Services.AddScoped<IBlueTrainsStaticImportRepository, BlueTrainsStaticImportRepository>();
builder.Services.AddScoped<IBlueTrainsRealtimeRepository, BlueTrainsRealtimeRepository>();
builder.Services.AddScoped<IMalWebData, MalWebData>();
builder.Services.AddScoped<IMetraWebData, MetraWebData>();
builder.Services.AddScoped<ILiveTrainPositionService, LiveTrainPositionService>();
builder.Services.AddScoped<IBatchAnimeSearchService, BatchAnimeSearchService>();
builder.Services.AddScoped<IAniListWebData, AniListWebData>();
builder.Services.AddScoped<IAnimeTitleResolver, AnimeTitleResolver>();
builder.Services.AddHostedService<StaleRecordSyncService>();
builder.Services.AddHostedService<SeasonalSyncService>();
//builder.Services.AddHostedService<BlueTrainsStaticSyncService>();
//builder.Services.AddHostedService<BlueTrainsRealtimeSyncService>();
//builder.Services.AddHostedService<BlueTrainsRetentionService>();

builder.Services.AddOpenApi();
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new Rfc3339JsonConverter());
        options.JsonSerializerOptions.Converters.Add(new NullableRfc3339JsonConverter());
    });
builder.Services.AddHttpClient(
    "MalClient",
    client =>
    {
        client.BaseAddress = new Uri("https://api.myanimelist.net/v2/");
        client.DefaultRequestHeaders.Add("X-MAL-CLIENT-ID", malApiKey);
        client.Timeout = TimeSpan.FromSeconds(15);
    }
);

builder.Services.AddHttpClient(
    "AniListClient",
    client =>
    {
        client.BaseAddress = new Uri(
            builder.Configuration.GetValue("AniList:BaseUrl", "https://graphql.anilist.co")!);
        client.DefaultRequestHeaders.Add("Accept", "application/json");
        client.Timeout = TimeSpan.FromSeconds(20);
    }
);

builder.Services.AddHttpClient(
    "MetraClientRealTime",
    client =>
    {
        client.BaseAddress = new Uri("https://gtfspublic.metrarr.com/gtfs/public/");
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {metraApiKey}");
    }
);

builder.Services.AddHttpClient(
    "MetraClientStatic",
    client =>
    {
        client.BaseAddress = new Uri("https://schedules.metrarail.com/gtfs/");
    }
);

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", builder => builder.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
});


builder.Services.AddSingleton<IAniTrakDbConnectionFactory, AniTrakDbConnectionFactory>();
builder.Services.AddSingleton<IWindyPointsDbConnectionFactory, WindyPointsDbConnectionFactory>();
builder.Services.AddSingleton<IBlueTrainsStaticDbConnectionFactory, BlueTrainsStaticDbConnectionFactory>();
builder.Services.AddSingleton<IBlueTrainsRealtimeDbConnectionFactory, BlueTrainsRealtimeDbConnectionFactory>();

builder.Services.AddSingleton<IMetraPositionFeed, MetraPositionFeedCache>();
builder.Services.AddKeyedSingleton<IUpstreamRequestGate>("mal", (sp, _) =>
    new UpstreamRequestGate(
        new UpstreamGateOptions
        {
            Name = "MAL",
            MinInterval = TimeSpan.FromMilliseconds(
                builder.Configuration.GetValue("Mal:MinRequestIntervalMs", 500)),
            Cooldown = TimeSpan.FromSeconds(
                builder.Configuration.GetValue("Mal:CooldownSeconds", 60))
        },
        sp.GetRequiredService<ILogger<UpstreamRequestGate>>()));

builder.Services.AddKeyedSingleton<IUpstreamRequestGate>("anilist", (sp, _) =>
    new UpstreamRequestGate(
        new UpstreamGateOptions
        {
            Name = "AniList",
            MinInterval = TimeSpan.FromMilliseconds(
                builder.Configuration.GetValue("AniList:MinRequestIntervalMs", 350)),
            MaxPerWindow = builder.Configuration.GetValue("AniList:MaxPerWindow", 28),
            Window = TimeSpan.FromSeconds(
                builder.Configuration.GetValue("AniList:WindowSeconds", 60)),
            Cooldown = TimeSpan.FromSeconds(
                builder.Configuration.GetValue("AniList:CooldownSeconds", 60))
        },
        sp.GetRequiredService<ILogger<UpstreamRequestGate>>()));

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Only API routes are limited; pages, images, css, etc. are never throttled.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        context.Request.Path.StartsWithSegments("/api")
            ? RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 60,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                })
            : RateLimitPartition.GetNoLimiter("static"));
});


var app = builder.Build();

//Runs before app.Run() so no hosted service or request holds a connection to the database yet.
var journalMode = app.Services.GetRequiredService<IAniTrakDbConnectionFactory>().EnsureRollbackJournal();
app.Logger.LogInformation("VanillaCoffeeSoft database journal mode: {JournalMode}", journalMode);

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
});
app.UseCors("AllowAll");
app.UseRateLimiter();

// Landing page: "/" serves wwwroot/index.html
app.UseDefaultFiles();
app.UseHttpsRedirection();
app.UseStaticFiles();


if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}


app.MapControllers();
app.MapGet("/api/version", () => Results.Ok("VCS Api Version: " + systemVersion + " Released November 28, 2026"));

app.Run();
