using System.Text.Json.Serialization;
using BuildingBlocks;
using CustomerService.Chaos;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.Services
    .AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddOptions<ChaosOptions>().BindConfiguration(ChaosOptions.SectionName);
builder.Services.AddSingleton<ChaosState>();
builder.Services.AddScoped<ChaosFilter>();

var app = builder.Build();

app.UseServiceDefaults();
app.MapControllers();
app.MapServiceDefaults();

app.Run();

// Exposed for WebApplicationFactory<Program> in integration tests.
public partial class Program;
