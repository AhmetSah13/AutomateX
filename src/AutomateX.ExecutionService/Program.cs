using AutomateX.Common;
using AutomateX.ExecutionService.Application;
using AutomateX.ExecutionService.Infrastructure;
using AutomateX.ExecutionService.Infrastructure.Actions;
using AutomateX.ExecutionService.Infrastructure.Messaging;
using AutomateX.Protos;
using Azure.Messaging.ServiceBus;
using Azure.Storage.Blobs;

var builder = WebApplication.CreateBuilder(args);
var services = builder.Services;
var configuration = builder.Configuration;

builder.AddServiceDefaults<ExecutionDbContext>("AutomateX Execution Service");
services.AddScoped<IExecutionRepository, ExecutionRepository>();

// Accepting executions: queue -> gRPC snapshot -> database
services.AddOptions<ConsumerOptions>()
    .Bind(configuration.GetSection(ConsumerOptions.Section)).ValidateDataAnnotations().ValidateOnStart();
services.AddSingleton(_ => new ServiceBusClient(configuration["ServiceBus:ConnectionString"]));
services.AddGrpcClient<WorkflowSnapshots.WorkflowSnapshotsClient>(o =>
    o.Address = configuration.GetValue<Uri>("WorkflowService:InternalUrl"));
services.AddScoped<IWorkflowSnapshotSource, GrpcWorkflowSnapshotSource>();
services.AddHostedService<ExecutionRequestConsumer>();

// Running executions: database -> actions
services.AddScoped<ExecutionProcessor>();
services.AddHostedService<ExecutionRunner>();

services.AddOptions<HttpActionOptions>().Bind(configuration.GetSection(HttpActionOptions.Section));
services.AddSingleton<DestinationPolicy>();
services.AddHttpClient<IWorkflowAction, HttpRequestAction>(client => client.Timeout = Timeout.InfiniteTimeSpan) // the action has its own
    .ConfigurePrimaryHttpMessageHandler(provider => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = provider.GetRequiredService<DestinationPolicy>().ConnectAsync,
    })
    .AddHttpActionResilience();

services.AddOptions<SmtpOptions>()
    .Bind(configuration.GetSection(SmtpOptions.Section)).ValidateDataAnnotations().ValidateOnStart();
services.AddScoped<IWorkflowAction, EmailAction>();

services.AddSingleton(_ => new BlobServiceClient(configuration["BlobStorage:ConnectionString"]));
services.AddSingleton<ReportStorage>();
services.AddScoped<IWorkflowAction, ReportAction>();

var app = builder.Build();

app.UseServiceDefaults();
await app.MigrateDatabaseAsync<ExecutionDbContext>();
app.Run();
