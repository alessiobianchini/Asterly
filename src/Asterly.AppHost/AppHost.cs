var builder = DistributedApplication.CreateBuilder(args);

var api = builder.AddDotnetProject("asterly-api", "../Asterly.Api/Asterly.Api.csproj")
    .WithHttpHealthCheck("/api/health/ready");

builder.AddViteApp("asterly-web", "../asterly-web")
    .WithPnpm()
    .WithReference(api)
    .WaitFor(api)
    .WithExternalHttpEndpoints();

builder.Build().Run();
