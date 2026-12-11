using AutomateX.Common;
using AutomateX.WorkflowService.Application;
using AutomateX.WorkflowService.Infrastructure;
using Azure.Messaging.ServiceBus;
using Quartz;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults<WorkflowDbContext>("AutomateX Workflow Service");
builder.Services.AddScoped<IWorkflowRepository, WorkflowRepository>();
builder.Services.Configure<DevAuthOptions>(builder.Configuration.GetSection(DevAuthOptions.Section));
builder.Services.AddSingleton<DevTokenIssuer>();

builder.Services.AddGrpc();
builder.Services.AddInternalAuthentication();

builder.Services.AddOptions<OutboxOptions>()
    .Bind(builder.Configuration.GetSection(OutboxOptions.Section))
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddSingleton(_ => new ServiceBusClient(builder.Configuration["ServiceBus:ConnectionString"]));
builder.Services.AddHostedService<ExecutionRequestPublisher>();

builder.Services.AddQuartz(_ => { });
builder.Services.AddQuartzHostedService(o => o.WaitForJobsToComplete = true);
builder.Services.AddHostedService<ScheduleSynchronizer>();

var app = builder.Build();

app.UseInternalPortIsolation();
app.UseServiceDefaults();
app.MapGrpcService<WorkflowSnapshotsGrpcService>();
await app.MigrateDatabaseAsync<WorkflowDbContext>();
app.Run();
