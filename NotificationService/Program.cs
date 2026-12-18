using BuildingBlocks;
using NotificationService.Models;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.Services.AddControllers();
builder.Services.AddSingleton<INotificationStore, InMemoryNotificationStore>();

var app = builder.Build();

app.UseServiceDefaults();
app.MapControllers();
app.MapServiceDefaults();

app.Run();

// Exposed for WebApplicationFactory<Program> in integration tests.
public partial class Program;
