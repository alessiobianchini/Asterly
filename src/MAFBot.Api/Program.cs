using System.Text.Json.Serialization;
using MAFBot.Api.Agents;
using MAFBot.Api.Data;
using MAFBot.Api.Endpoints;
using MAFBot.Api.Orchestration;
using MAFBot.Api.Plugins;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

var configuredConnection = builder.Configuration.GetConnectionString("DefaultConnection");
var connectionString = string.IsNullOrWhiteSpace(configuredConnection)
    ? "Data Source=mafbot.db"
    : configuredConnection;

builder.Services.AddProblemDetails();
builder.Services.AddDbContext<MafBotDbContext>(options =>
    options.UseSqlite(connectionString));
builder.Services.AddHttpClient();
builder.Services.AddSingleton<IBotPluginProvider, GitHubPluginProvider>();
builder.Services.AddSingleton<IBotPluginProvider, AzureDevOpsPluginProvider>();
builder.Services.AddSingleton<IBotPluginProvider, CliAgentPluginProvider>();
builder.Services.AddSingleton<IBotPluginProvider, McpPluginProvider>();
builder.Services.AddSingleton<IBotPluginProvider, WebSearchPluginProvider>();
builder.Services.AddSingleton<IBotPluginProvider, JiraPluginProvider>();
builder.Services.AddSingleton<IBotPluginProvider, SqlReadOnlyPluginProvider>();
builder.Services.AddSingleton<IBotPluginProvider, NotifierPluginProvider>();
builder.Services.AddSingleton<ILlmClientFactory, OpenAiCompatibleClientFactory>();
builder.Services.AddSingleton<IRuntimeAgentFactory, RuntimeAgentFactory>();
builder.Services.AddSingleton<InMemoryRunRegistry>();
builder.Services.AddSingleton<SpeakerSelector>();
builder.Services.AddScoped<IGroupChatOrchestrator, GroupChatOrchestrator>();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:5173"];
builder.Services.AddCors(options =>
{
    options.AddPolicy("ViteDev", policy =>
        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod());
});

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<MafBotDbContext>();
    await db.Database.EnsureCreatedAsync();
    if (!connectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
    {
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;");
    }
    await DbSeeder.SeedAsync(db);
}

app.UseCors("ViteDev");

app.MapDefaultEndpoints();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/api/health/ready", async (MafBotDbContext db, CancellationToken ct) =>
{
    var canConnect = await db.Database.CanConnectAsync(ct);
    return canConnect
        ? Results.Ok(new { status = "ready", database = "connected" })
        : Results.Json(new { status = "unready", database = "disconnected" }, statusCode: StatusCodes.Status503ServiceUnavailable);
});
app.MapBotsEndpoints();
app.MapLlmEndpoints();
app.MapRoomsEndpoints();
app.MapPluginsEndpoints();
app.MapChatAguiEndpoints();

app.Run();

public partial class Program;
