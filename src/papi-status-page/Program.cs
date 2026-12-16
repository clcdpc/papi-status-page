using Clc.Configuration;
using Clc.Deployment.AspNetCore;
using Clc.Logging;
using papi_status_page;
using papi_status_page.Configuration;

if (ClcDeploymentValidator.TryRun(args, DeploymentSettings.ValidateFile, Console.Out, out var exitCode))
    return exitCode;
if (ClcConfigurationCommandLine.TryHandle(args, DeploymentSettings.DirectoryName, out exitCode))
    return exitCode;

var builder = WebApplication.CreateBuilder(args);
builder.AddClcConfiguration(DeploymentSettings.DirectoryName);
builder.Logging.ClearProviders();
builder.AddClcLogging();

var telemetry = Environment.GetEnvironmentVariable("APPLICATIONINSIGHTS_CONNECTION_STRING");
if (!string.IsNullOrWhiteSpace(telemetry))
    builder.Services.AddApplicationInsightsTelemetry(options => options.ConnectionString = telemetry);

builder.Services.AddStatusPage();
await using var app = builder.Build();
app.MapStatusPage();
await app.RunAsync();
return 0;
