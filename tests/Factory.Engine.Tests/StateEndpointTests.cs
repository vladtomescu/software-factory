using System.Net;
using Xunit;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Factory.Engine.Tests;

public class StateEndpointTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public StateEndpointTests(WebApplicationFactory<Program> factory)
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
