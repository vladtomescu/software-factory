using System.Net;
using Factory.Engine.Clients;
using Factory.Engine.Orchestration;
using Factory.Engine.Runs;

const int FailedStart = 1;
const string AgentsFolderName = "agents";

IConfiguration arguments = new ConfigurationBuilder().AddCommandLine(args).Build();
string? clientFolder = arguments["client"];
if (string.IsNullOrWhiteSpace(clientFolder))
{
    Console.Error.WriteLine("Usage: Factory.Engine --client <folder>");

    return FailedStart;
}

ClientConfig config;
FactoryHost factory;
try
{
    config = ClientConfig.Load(clientFolder);
    factory = new FactoryHost(config, new ClaudeRunner(arguments["claude"] ?? "claude"), Path.Combine(AppContext.BaseDirectory, AgentsFolderName));
}
catch (ClientConfigException ex)
{
    Console.Error.WriteLine($"The engine did not start. {ex.Message}");

    return FailedStart;
}

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, config.Port));
WebApplication app = builder.Build();

app.MapGet("/api/state", () => Results.Ok(new { status = "running" }));

// The port comes first: a second instance of a client fails here, before it can touch a job.
try
{
    await app.StartAsync();
}
catch (IOException ex)
{
    Console.Error.WriteLine($"The engine did not start, because it cannot listen on 127.0.0.1:{config.Port}. {ex.Message}");

    return FailedStart;
}

await factory.StartAsync(CancellationToken.None);
await app.WaitForShutdownAsync();
await factory.StopAsync(CancellationToken.None);

return 0;

public partial class Program;
