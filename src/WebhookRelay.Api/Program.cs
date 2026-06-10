using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using WebhookRelay.Infrastructure;
using WebhookRelay.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Missing connection string 'Postgres'.");

builder.Services.AddInfrastructure(connectionString);

builder.Services.AddHealthChecks()
    .AddDbContextCheck<WebhookRelayDbContext>(name: "postgres", tags: ["ready"]);

var app = builder.Build();

app.MapHealthChecks("/healthz", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/readyz", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });

app.MapGet("/", () => "webhook-relay api");

app.Run();
