using HealthFlow.Api;
using HealthFlow.Api.Data;
using Microsoft.EntityFrameworkCore;

// Startup: reads appsettings*.json and launchSettings.json (port 5080, Development environment).
var builder = WebApplication.CreateBuilder(args);

// DI registrations: the container creates these objects and hands them to constructors that ask for them.
builder.Services.AddControllers();
// One HealthFlowDbContext per HTTP request, connected to the database named in ConnectionStrings:HealthFlow.
builder.Services.AddDbContext<HealthFlowDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("HealthFlow")));
// Errors are returned as RFC 9110 ProblemDetails JSON; SQL failures become 503 instead of 500.
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<DatabaseUnavailableExceptionHandler>();

var app = builder.Build();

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
// How this file works (summary
)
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
