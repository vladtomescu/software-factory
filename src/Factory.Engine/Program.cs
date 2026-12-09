using System.Net;
using System.Text.Json.Serialization;
using Factory.Engine;
using Factory.Engine.Board;
using Factory.Engine.Clients;
using Factory.Engine.Orchestration;
using Factory.Engine.Runs;

const int FailedStart = 1;
const string AgentsFolderName = "agents";
const string WebRootFolderName = "wwwroot";

EngineArguments engineArguments = EngineArguments.Parse(args);
IConfiguration arguments = new ConfigurationBuilder().AddCommandLine(engineArguments.Settings).Build();
string? clientFolder = arguments["client"];
if (string.IsNullOrWhiteSpace(clientFolder))
{
    Console.Error.WriteLine("Usage: Factory.Engine --client <folder>");

    return FailedStart;
}

ClientConfig config;
FactoryHost factory;
PanelService panels;
try
{
    config = ClientConfig.Load(clientFolder);
    IAgentRunner runner = new PricedRunner(BuildRunner(config, arguments), config.Prices);
    factory = new FactoryHost(config, runner, Path.Combine(AppContext.BaseDirectory, AgentsFolderName));
    panels = new PanelService(config, new ClientScripts(config).CollectPanelAsync, runner);
}
catch (ClientConfigException ex)
{
    Console.Error.WriteLine($"The engine did not start. {ex.Message}");

    return FailedStart;
}

WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = engineArguments.Settings,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, WebRootFolderName),
});
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, config.Port));
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddSingleton(config);
builder.Services.AddSingleton(factory);
builder.Services.AddSingleton(panels);

WebApplication app = builder.Build();
app.UseOriginGuard();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache" });
app.MapBoardApi();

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

if (!engineArguments.NoPanelStart)
{
    panels.StartMissing();
}

await app.WaitForShutdownAsync();
await factory.StopAsync(CancellationToken.None);
await panels.DisposeAsync();

return 0;

static IAgentRunner BuildRunner(ClientConfig config, IConfiguration arguments)
{
    return config.Runner switch
    {
        ClaudeRunner.RunnerName => new ClaudeRunner(arguments["claude"] ?? "claude"),
        CodexRunner.RunnerName => new CodexRunner(arguments["codex"] ?? "codex"),
        OpenCodeRunner.RunnerName => new OpenCodeRunner(arguments["opencode"] ?? "opencode"),
        AntigravityRunner.RunnerName => new AntigravityRunner(arguments["antigravity"] ?? "agy"),
        _ => throw new ClientConfigException($"Client config field 'runner' names '{config.Runner}', and the engine has no runner by that name."),
    };
}

public partial class Program;
