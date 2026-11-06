using System.Net;
using System.Text.Json.Serialization;
using Factory.Engine.Board;
using Factory.Engine.Clients;
using Factory.Engine.Orchestration;
using Factory.Engine.Runs;

const int FailedStart = 1;
const string AgentsFolderName = "agents";
const string WebRootFolderName = "wwwroot";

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

// The content root is the current folder, so the board's files come from next to the program.
WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, WebRootFolderName),
});
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, config.Port));
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// The host stays out of the hosted services: the program starts its loop itself, after the port is taken.
builder.Services.AddSingleton(config);
builder.Services.AddSingleton(factory);

WebApplication app = builder.Build();
app.UseOriginGuard();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapBoardApi();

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
