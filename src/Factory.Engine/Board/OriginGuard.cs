using Microsoft.Extensions.Primitives;

namespace Factory.Engine.Board;

/// <summary>Keeps the board for the browser tab of its owner. A request must name a loopback host, so a page that points a foreign name at 127.0.0.1 gets nothing. An action request, any method that changes state, must also come from the board's own origin. No page may show the board in a frame, so a foreign page cannot trick a click on Approve.</summary>
/// <remarks>A request without an Origin header passes, because a browser always sends one on a cross-origin action and a script on this machine is not the threat. A browser that sends Sec-Fetch-Site must say same-origin or none.</remarks>
public static class OriginGuard
{
    private const string OriginHeader = "Origin";
    private const string FetchSiteHeader = "Sec-Fetch-Site";
    private const string SameOrigin = "same-origin";
    private const string NoSite = "none";
    private const string NoFrames = "DENY";

    private static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "[::1]"];

    /// <summary>Forbids frames on every answer, and refuses a request with 403 when <see cref="Refusal"/> finds a reason.</summary>
    public static IApplicationBuilder UseOriginGuard(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        return app.Use(async (context, next) =>
        {
            context.Response.Headers.XFrameOptions = NoFrames;

            string? refusal = Refusal(context.Request);
            if (refusal is null)
            {
                await next(context);

                return;
            }

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = refusal });
        });
    }

    /// <summary>Returns why the request is refused, or null when it may pass.</summary>
    public static string? Refusal(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!LoopbackHosts.Contains(request.Host.Host, StringComparer.OrdinalIgnoreCase))
        {
            return $"The board answers only on a loopback address, not on '{request.Host.Host}'.";
        }

        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
        {
            return null;
        }

        if (request.Headers.TryGetValue(FetchSiteHeader, out StringValues site) && site != SameOrigin && site != NoSite)
        {
            return $"The board refuses an action from another site ({site}).";
        }

        if (!request.Headers.TryGetValue(OriginHeader, out StringValues origin))
        {
            return null;
        }

        bool sameOrigin = Uri.TryCreate(origin.ToString(), UriKind.Absolute, out Uri? uri)
            && uri.Scheme == Uri.UriSchemeHttp
            && string.Equals(uri.Authority, request.Host.ToUriComponent(), StringComparison.OrdinalIgnoreCase);

        return sameOrigin ? null : $"The board refuses an action from the origin '{origin}'.";
    }
}
