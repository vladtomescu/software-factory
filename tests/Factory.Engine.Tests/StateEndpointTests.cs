using System.Net;
using Xunit;

namespace Factory.Engine.Tests;

[Trait("Category", "Slow")]
public class StateEndpointTests : IClassFixture<BoardWebFactory>
{
    private readonly BoardWebFactory _factory;

    public StateEndpointTests(BoardWebFactory factory)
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
