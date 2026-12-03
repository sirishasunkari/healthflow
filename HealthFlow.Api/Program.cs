using Azure.Core;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using HealthFlow.Api;
using HealthFlow.Api.Data;
using HealthFlow.Api.Messaging;
using HealthFlow.Api.Processing;
using Microsoft.EntityFrameworkCore;

// Startup: reads appsettings*.json and launchSettings.json (port 5080, Development environment).
var builder = WebApplication.CreateBuilder(args);
// Machine-specific settings (e.g. your Service Bus namespace), git-ignored.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);

// DI registrations: the container creates these objects and hands them to constructors that ask for them.
builder.Services.AddControllers();
// One HealthFlowDbContext per HTTP request, connected to the database named in ConnectionStrings:HealthFlow.
builder.Services.AddDbContext<HealthFlowDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("HealthFlow")));
// Errors are returned as RFC 9110 ProblemDetails JSON; SQL failures become 503 instead of 500.
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<DatabaseUnavailableExceptionHandler>();

// Async processing: the relay (outbox → Service Bus) and the worker (Service Bus → processing) run as background
// services in this same process (a modular monolith). Without a namespace they are not started.
builder.Services.AddScoped<PatientProcessor>();
var serviceBus = builder.Configuration.GetSection("ServiceBus").Get<ServiceBusSettings>() ?? new ServiceBusSettings();
builder.Services.AddSingleton(serviceBus);
if (!string.IsNullOrWhiteSpace(serviceBus.FullyQualifiedNamespace))
{
    // Locally (Development): the az CLI login (use the personal AZURE_CONFIG_DIR). In Azure: managed identity. No keys.
    // Not chained: on a laptop the managed identity endpoint never answers, so a chain would hang on it.
    TokenCredential credential = builder.Environment.IsDevelopment()
        ? new AzureCliCredential()
        : new ManagedIdentityCredential();
    builder.Services.AddSingleton(new ServiceBusClient(serviceBus.FullyQualifiedNamespace, credential));
    builder.Services.AddHostedService<OutboxRelay>();
    builder.Services.AddHostedService<PatientSubmissionWorker>();
}

var app = builder.Build();

if (string.IsNullOrWhiteSpace(serviceBus.FullyQualifiedNamespace))
{
    app.Logger.LogWarning("ServiceBus:FullyQualifiedNamespace is not set: relay and worker are off; submissions stay Pending.");
}

// Learning shortcut: creates the database and table if missing. It cannot change an existing table; real projects use migrations.
using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<HealthFlowDbContext>().Database.EnsureCreated();
}

// Middleware pipeline, in request order: catch unhandled exceptions, then route to a controller method.
app.UseExceptionHandler();
app.MapControllers();

// Kestrel starts listening and waits for requests.
app.Run();

// ---------------------------------------------------------------------------------------------
// How this file works (summary)
//
// Program.cs is the composition root: the one place where dependencies are wired together.
// It runs once at startup. On each request, nothing here runs again; the setup is reused.
//
// Startup (once):
//   CreateBuilder(args)   Loads configuration: appsettings.json -> appsettings.{Environment}.json
//                         -> user secrets -> environment variables -> command-line args (later wins).
//                         args are command-line arguments, not the HTTP request.
//   AddControllers()      Registers controller support; controllers are discovered automatically.
//   AddDbContext(...)     Registers a SCOPED DbContext (one per request) + connection string.
//                         No connection opens here; it opens when a query runs (connection pool).
//   AddProblemDetails()   Standard error JSON (type, title, status).
//   AddExceptionHandler   Custom handler: SQL failure -> 503 "retry later".
//   Build()               Finishes registration, creates the app.
//   CreateScope + EnsureCreated
//                         DbContext is scoped, so startup needs a scope. Creates DB/table if missing
//                         (fail fast). Cannot alter an existing table; real projects use migrations.
//   UseExceptionHandler() First middleware, wraps everything after it: SQL -> 503, other -> 500,
//                         always ProblemDetails, never a stack trace to the caller.
//   MapControllers()      Routing: URL + HTTP verb -> controller method.
//   Run()                 Starts Kestrel on port 5080 and blocks until shutdown.
//
// Each request:
//   exception handler wraps it -> routing picks the controller -> DI creates a new DbContext
//   -> controller queries SQL -> DTO returned -> serialized to JSON.
//
// Service lifetimes: singleton (one per app), scoped (one per request), transient (new each time).
// In Azure, App Service settings arrive as environment variables, so the same code runs unchanged.
// ---------------------------------------------------------------------------------------------
