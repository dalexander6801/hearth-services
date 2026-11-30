using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hearth.Api;
using Hearth.Application;
using Hearth.Infrastructure;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

// Secrets (bridge key, API keys) come from the environment or deploy/.env, never from files in git.
builder.Services.AddHearthApplication(builder.Configuration);
builder.Services.AddHearthInfrastructure(builder.Configuration);

// One JSON shape for REST and SignalR, matching hearth-ui/src/api/types.ts.
var enums = new JsonStringEnumConverter(JsonNamingPolicy.CamelCase);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(enums));
builder.Services.AddSignalR().AddJsonProtocol(options => options.PayloadSerializerOptions.Converters.Add(enums));
builder.Services.AddHostedService<HubBroadcaster>();
builder.Services.AddOpenApi();

var app = builder.Build();

var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
app.Services.GetRequiredService<StateStore>().Update(state => state with { System = state.System with { Version = version.Split('+')[0] } });
app.Services.GetRequiredService<RoutineEngine>().Publish();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.MapHearthApi();
app.MapHub<HomeHub>("/hub/home");

app.Run();

/// <summary>Exposed so the API tests can host the application in memory.</summary>
public partial class Program;
