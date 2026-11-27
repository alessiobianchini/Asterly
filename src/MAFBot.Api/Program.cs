using System.Text.Json.Serialization;
using MAFBot.Api.Agents;
using MAFBot.Api.Data;
using MAFBot.Api.Endpoints;
using MAFBot.Api.Orchestration;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Data Source=mafbot.db";
builder.Services.AddDbContext<MafBotDbContext>(options =>
    options.UseSqlite(connectionString));
builder.Services.AddHttpClient();
builder.Services.AddSingleton<ILlmClientFactory, OpenAiCompatibleClientFactory>();
builder.Services.AddSingleton<IRuntimeAgentFactory, RuntimeAgentFactory>();
builder.Services.AddSingleton<InMemoryRunRegistry>();
builder.Services.AddSingleton<SpeakerSelector>();
builder.Services.AddScoped<IGroupChatOrchestrator, GroupChatOrchestrator>();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddCors(options =>
{
    options.AddPolicy("ViteDev", policy =>
        policy.WithOrigins("http://localhost:5173")
            .AllowAnyHeader()
            .AllowAnyMethod());
});

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<MafBotDbContext>();
    await db.Database.EnsureCreatedAsync();
    await DbSeeder.SeedAsync(db);
}

app.UseCors("ViteDev");

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
app.MapBotsEndpoints();
app.MapLlmEndpoints();
app.MapRoomsEndpoints();
app.MapPluginsEndpoints();
app.MapChatAguiEndpoints();

app.Run();

public partial class Program;
