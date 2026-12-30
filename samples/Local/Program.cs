var builder = WebApplication.CreateBuilder(args);
builder.Services.AddImageFormatter();
var app = builder.Build();
app.UseImageFormatter();
app.MapGet("/", () => Results.Content("""
    <!doctype html><title>Local pictures</title>
    <h1>Local pictures</h1>
    <img alt="Dawn" src="/pictures/dawn.jpg?preset=card">
    <img alt="Day" src="/pictures/day.jpg?preset=card&amp;bg=navy">
    <img alt="Dusk" src="/pictures/dusk.jpg?preset=small">
    """, "text/html"));
await app.RunAsync().ConfigureAwait(false);
