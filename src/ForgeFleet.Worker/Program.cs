using ForgeFleet.Shared;

using ForgeFleet.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddLocalSettingsFile();

builder.Services.AddHostedService<WorkerLoop>();

var host = builder.Build();
await host.RunAsync();
