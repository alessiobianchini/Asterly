var builder = DistributedApplication.CreateBuilder(args);

var api = builder.AddDotnetProject("mafbot-api", "../MAFBot.Api/MAFBot.Api.csproj")
    .WithHttpHealthCheck("/api/health/ready");

builder.AddViteApp("mafbot-web", "../mafbot-web")
    .WithPnpm()
    .WithReference(api)
    .WaitFor(api)
    .WithExternalHttpEndpoints();

builder.Build().Run();
