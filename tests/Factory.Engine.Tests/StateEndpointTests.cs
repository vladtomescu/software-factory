using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Factory.Engine.Tests;

/// <summary>Starts the engine's web part in memory on the fixture client. The factory's loop does not run, because the test host stops the program at its build step.</summary>
public sealed class EngineWebFactory : WebApplicationFactory<Program>
{
    protected override IHost CreateHost(IHostBuilder builder)
    {
        string clientFolder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "client");
        builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["client"] = clientFolder }));

        return base.CreateHost(builder);
    }
}

public class StateEndpointTests : IClassFixture<EngineWebFactory>
{
    private readonly EngineWebFactory _factory;

    public StateEndpointTests(EngineWebFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GetState_Requested_ReturnsOk()
    {
        HttpClient client = _factory.CreateClient();

        HttpResponseMessage response = await client.GetAsync("/api/state");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
