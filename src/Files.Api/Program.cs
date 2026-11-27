var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/", () => TypedResults.Ok(new { service = "Files.Api" }));

app.Run();
