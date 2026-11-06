WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
WebApplication app = builder.Build();

app.MapGet("/api/state", () => Results.Ok(new { status = "running" }));

app.Run();

public partial class Program;
