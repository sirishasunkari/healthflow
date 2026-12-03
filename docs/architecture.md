# HealthFlow architecture

## Current high-level design (Milestone 2)

HealthFlow accepts and processes synthetic hospital patient records. The backend is a modular monolith with message-driven processing. API, relay and worker share one ASP.NET Core process and one LocalDB database. Azure Service Bus is the external broker used in the recorded integration test.

```mermaid
flowchart LR
    UI["React UI / HTTP client"]
    subgraph Backend["One ASP.NET Core process"]
        API["Intake, status and read API"]
        Relay["Outbox relay"]
        Worker["Session worker"]
        Processor["Patient processor"]
    end
    SQL[("SQL Server LocalDB<br/>Operations, OutboxMessages, PatientRecords")]
    Bus["Azure Service Bus<br/>patient-submissions queue"]
    UI -->|"PUT / GET via Vite proxy"| API
    API -->|"Commit intake / query status and records"| SQL
    SQL -->|"Unsent outbox rows"| Relay
    Relay -->|"Publish"| Bus
    Relay -->|"Mark sent"| SQL
    Bus -->|"Locked delivery within a session"| Worker
    Worker --> Processor
    Processor -->|"Commit result and status"| SQL
    Worker -->|"Complete or abandon"| Bus
```

- **Intake API** durably accepts a submission and gives the caller a status URL.
- **SQL** stores the acceptance ticket, pending publish work and latest patient state.
- **Relay** bridges the SQL transaction and broker. A publish can repeat.
- **Broker** buffers work and serializes handling within a patient session in broker enqueue order.
- **Worker and processor** settle broker deliveries and apply validation and version rules, respectively.
- **Read/status API** reads SQL independently of the broker. A patient read can return an earlier committed version while an update is pending.

## Execution flows

```mermaid
sequenceDiagram
    actor C as Client
    participant A as PatientsController
    participant S as SQL
    participant R as OutboxRelay
    participant Q as Service Bus
    participant W as Worker and processor
    C->>A: PUT hospital/patient with version and record
    A->>S: Save Pending operation and serialized outbox row together
    S-->>A: Commit
    A-->>C: 202 Accepted with operationId and Location
    R->>S: Read unsent rows
    R->>Q: Publish with MessageId and SessionId
    Q-->>R: Send acknowledged
    R->>S: Set SentAtUtc
    Q->>W: Deliver under session lock
    W->>S: Read operation; if Pending, process and commit result
    W->>Q: Complete after processor returns
```

1. **Submit.** ASP.NET Core validates the request shape before `PatientsController.Put` runs. A single `SaveChangesAsync` inserts the `Operation` and `OutboxMessage`. The HTTP request ends at 202. SQL must be available for intake.
2. **Publish.** The relay polls about once per second between passes, taking up to 50 unsent rows ordered by creation time. It uses the operation GUID as `MessageId` and `hospitalId:patientId` as `SessionId`. It marks each row sent after the broker acknowledges that send. The worker can receive a message before the sent marker is written.
3. **Process.** The worker allows up to eight concurrent sessions and one callback per session. The processor skips missing or terminal operations. For Pending operations it simulates work (five seconds in Development), checks the future-date-of-birth rule and opens a SQL transaction. It commits a valid record update and Succeeded status together, or records Failed and the business error. Equal or lower versions leave the record unchanged and still finish Succeeded. Broker order and source version order are distinct.
4. **Check status.** The UI's **Check status** button calls `GET /api/operations/{operationId}`. `OperationsController.Get` queries SQL by GUID and returns Pending, Succeeded or Failed with errors, or 404 for an unknown operation.
5. **Read data.** `PatientsController.Get` reads the latest committed patient record by hospital and patient ID, returning 200 or 404. `List` reads all records for the hospital and returns 200 with an array, including an empty array. The UI can call both. The list is unpaginated.
6. **Check reachability.** `HealthController.Get` returns the app name, health string and UTC time. This proves the HTTP handler responds and leaves SQL and broker readiness untested.

## HLD boxes to code

| Box | Source and owner | Responsibilities and dependencies |
|---|---|---|
| UI and dev routing | [App.tsx](../HealthFlow.Web/src/App.tsx), [vite.config.ts](../HealthFlow.Web/vite.config.ts) | `App` sends submits, status checks and reads through `callApi`. Vite forwards `/api` to the API in development. |
| Composition root | [Program.cs](../HealthFlow.Api/Program.cs) | Registers controllers, scoped context and processor, ProblemDetails, and the SQL exception handler. Starts both hosted services only when a Service Bus namespace is configured. Development uses Azure CLI credentials; other environments use managed identity. Runs `EnsureCreated` at startup; schema migrations remain future work. |
| Intake and reads | [PatientsController](../HealthFlow.Api/Controllers/PatientsController.cs) → `ControllerBase` | `Put` owns intake and 202; `Get` and `List` use no-tracking SQL queries through the scoped context. |
| Status and liveness | [OperationsController](../HealthFlow.Api/Controllers/OperationsController.cs), [HealthController](../HealthFlow.Api/Controllers/HealthController.cs) → `ControllerBase` | Status uses the scoped context; liveness has no database dependency. |
| Contracts | [PatientDtos.cs](../HealthFlow.Api/Contracts/PatientDtos.cs) | `UpsertPatientRequest` validates HTTP shape; `OperationResponse` and `PatientResponse` project entities to HTTP JSON; `PatientSubmission` is the durable message payload. |
| Data | [HealthFlowDbContext](../HealthFlow.Api/Data/HealthFlowDbContext.cs) → `DbContext` | Maps [PatientRecord](../HealthFlow.Api/Data/PatientRecord.cs) (unique hospital/patient pair), [Operation](../HealthFlow.Api/Data/Operation.cs) (GUID and status), and [OutboxMessage](../HealthFlow.Api/Data/OutboxMessage.cs) (same GUID, payload, send marker). Indexes unsent-row lookup. |
| Publishing | [OutboxRelay](../HealthFlow.Api/Messaging/OutboxRelay.cs) → `BackgroundService` | `ExecuteAsync` uses a new DI scope per pass for the context, plus shared `ServiceBusClient` and [ServiceBusSettings](../HealthFlow.Api/Messaging/ServiceBusSettings.cs). |
| Delivery | [PatientSubmissionWorker](../HealthFlow.Api/Messaging/PatientSubmissionWorker.cs) → `BackgroundService` | `ExecuteAsync` configures the session listener. `HandleMessageAsync` deserializes, resolves a scoped processor per message, and completes or abandons the delivery. |
| Business processing | [PatientProcessor](../HealthFlow.Api/Processing/PatientProcessor.cs) | `ProcessAsync` reads operation state and owns the final transaction. `Validate` checks business rules. `UpsertIfNewerAsync` conditionally updates via SQL or inserts the first version. |
| HTTP errors | [DatabaseUnavailableExceptionHandler](../HealthFlow.Api/DatabaseUnavailableExceptionHandler.cs) | Maps handled SQL exceptions to 503 ProblemDetails on the HTTP path. Background services handle their own failures. |

The worker depends on the processor through a per-message DI scope. The processor depends on the scoped context, configuration and logging. The relay uses the context directly in its own scope. The controllers share the context type with the hosted components, while each request or background scope gets its own instance. The API and the worker exchange a serialized contract through SQL and the broker.

## Failure behavior and proof

| Failure point | Behavior and remaining work |
|---|---|
| SQL write fails at intake | No accepted response for the failed write. The request error handler maps handled SQL failures to 503. |
| SQL commit succeeds but client misses 202 | Work can continue. A repeated PUT creates a new operation GUID. API-level request deduplication remains future work. |
| Broker unavailable or relay fails before publish | Outbox row remains unsent and a later pass retries. If no namespace is configured, relay and worker are off and new submissions stay Pending. |
| Relay sends then crashes before marking sent | It may publish again. Operation status guards against replay after a terminal commit. Broker duplicate detection depends on queue configuration. |
| Worker crashes before commit | A rolled-back update leaves the operation Pending. Lock expiry allows redelivery. |
| Worker commits but completion fails | Redelivery can find the terminal operation and skip the work. |
| Business rule fails | The processor commits Failed with a reason; the worker completes that delivery. |
| Worker throws | The worker attempts to abandon. Service Bus can dead-letter at the queue's delivery limit. Application-managed backoff, DLQ monitoring/replay and reconciliation of stranded Pending operations remain future work. |
| Extra application instances | Each instance starts a relay. The current relay has no row-claim protocol, so concurrent publishers may duplicate sends. Validate ordering, replay and locking before scaling. |

The [Milestone 2 implementation commit](https://github.com/sirishasunkari/healthflow/commit/310e3eab4ae32dd1164eff6fe1d55b9b279b65de) records a Service Bus smoke run: about 12 ms acknowledgment and about 6 s to Succeeded, v3 retained after v2, future birth date ended Failed. These are individual observations. Failure injection, repeat-delivery testing, load percentiles and production SLOs still need evidence.

## Evolution

Keep the current backend for the learning slice. An independent worker deployment becomes useful if queue age, resource contention, release cadence or team ownership calls for it. First test the failure modes and measure the bottleneck. A worker split can initially share SQL; it adds deployment, monitoring and version coordination. Treat service-owned data and independent business boundaries as additional design decisions. See the [interview guide](interview-guide.md) for practice and [requirements](requirements.md) for production targets.

## Milestone 1 reference

The following walkthrough records the synchronous baseline for comparison and debugging practice. Its PUT responses, configuration and proposed milestones describe the earlier exercise.

<details>
<summary>Expand the Milestone 1 walkthrough</summary>

### 1. End-to-end picture

```mermaid
flowchart LR
    B["Browser<br/>React page (App.tsx)"] -->|"HTTP + JSON<br/>/api/..."| V["Vite dev server :5173<br/>(Node.js tool, dev only)"]
    V -->|"proxy /api"| K["ASP.NET Core API :5080<br/>(Kestrel web server)"]
    K -->|"routing"| C["Controller<br/>HealthController / PatientsController"]
    C -->|"C# objects"| E["EF Core DbContext"]
    E -->|"SQL"| D[("SQL LocalDB<br/>PatientRecords")]
```

| Restaurant | HealthFlow part | Technical term | Status |
|---|---|---|---|
| Customer at the table | React page in the browser | Frontend / single-page app (SPA) | Implemented |
| Waiter carrying orders | Vite dev server | Dev server + reverse proxy | Implemented |
| Kitchen order counter | ASP.NET Core on Kestrel | Web API / backend | Implemented |
| Person reading the order slip | Controller | MVC controller | Implemented |
| Order-slip format | Request/response classes | DTO + JSON serialization | Implemented |
| Store-room keeper | `HealthFlowDbContext` | ORM (EF Core) | Implemented |
| Store room | `PatientRecords` table | Relational database | Implemented |

### 1a. Who calls HealthFlow

| Actor | Direction | Calls | Real-world example | Sign-in (Milestone 5) |
|---|---|---|---|---|
| Hospital system (EHR / integration engine) | **Sends** records | `PUT` patient | A hospital's EHR pushes a new or changed patient (often HL7/FHIR) | OAuth client credentials (machine) |
| Hospital admin / reconciliation job | Reads **its own** records | `GET` list, `GET` one | "Which of our patients does HealthFlow hold?" | Client credentials or OIDC; **only its own hospital** |
| Authorized downstream app | **Reads** permitted data | `GET` one | Clinician app, lab, insurer, care-coordination service | OIDC (users) or client credentials; scoped by role and consent |
| Analytics / research | Reads in bulk | Separate export, not this API | De-identified reporting | Separate pipeline |

Today the React page plays every actor. Locally there is no sign-in, so any caller can read any hospital; tenant isolation arrives with authentication.

### 2. Who turns what into what

| Step | Converts | Done by |
|---|---|---|
| Form → request | Typed values → JSON text | `App.tsx` (`JSON.stringify`) |
| Request → C# object | JSON text → DTO object | ASP.NET Core model binding (`System.Text.Json`) |
| C# object → SQL | Entity changes → `INSERT`/`UPDATE`/`SELECT` | EF Core |
| SQL rows → C# object | Rows → entity objects | EF Core |
| C# object → response | DTO object → JSON text | ASP.NET Core (`System.Text.Json`) |
| Response → page | JSON text → JS object → screen | `App.tsx` (`response.json()`, `setData`) |

EF Core never produces JSON. EF Core only speaks **C# objects ↔ SQL**. ASP.NET Core speaks **JSON ↔ C# objects**.

### 2a. How the components relate

```mermaid
flowchart TB
    subgraph Browser
        APP["App.tsx<br/>callApi() / fetch"]
    end
    subgraph Dev["Vite (dev only)"]
        VC["vite.config.ts<br/>proxy /api → :5080"]
    end
    subgraph Api["HealthFlow.Api (ASP.NET Core, :5080)"]
        LS["launchSettings.json<br/>port + environment"]
        PG["Program.cs<br/>DI registrations, pipeline"]
        HC["HealthController<br/>GET /api/health"]
        PC["PatientsController<br/>PUT / GET patient"]
        REQ["UpsertPatientRequest<br/>(DTO in, validation)"]
        RES["PatientResponse<br/>(DTO out)"]
        EH["DatabaseUnavailableExceptionHandler<br/>SqlException → 503"]
        CTX["HealthFlowDbContext<br/>(EF Core)"]
        ENT["PatientRecord<br/>(entity = table row)"]
        CFG["appsettings.Development.json<br/>connection string"]
    end
    DB[("LocalDB<br/>HealthFlowLearning.PatientRecords")]

    APP -->|"HTTP /api/..."| VC
    VC -->|"forward"| PC
    VC -->|"forward"| HC
    LS -.->|"port 5080"| PG
    PG -.->|"MapControllers()"| PC
    PG -.->|"AddDbContext()"| CTX
    PG -.->|"AddExceptionHandler()"| EH
    CFG -.->|"ConnectionStrings:HealthFlow"| CTX
    REQ -->|"bound from JSON body"| PC
    PC -->|"returns"| RES
    PC -->|"injected via constructor"| CTX
    CTX -->|"maps"| ENT
    CTX -->|"SQL"| DB
    CTX -.->|"SqlException"| EH
```

Solid arrows happen on every request; dotted arrows are wiring set up once at startup.

| Connects | Glue (exact code) | File |
|---|---|---|
| Browser → Vite | Relative URL `/api/...` in `fetch` | `App.tsx` |
| Vite → API | `proxy: { "/api": "http://localhost:5080" }` | `vite.config.ts` |
| API listens | `applicationUrl: http://localhost:5080` | `launchSettings.json` |
| URL → method | `[Route("api/hospitals/{hospitalId}/patients/{patientId}")]` + `[HttpPut]`/`[HttpGet]` | `PatientsController.cs` |
| JSON → C# | `UpsertPatientRequest request` parameter | `PatientsController.cs` |
| Controller → data access | `AddDbContext<HealthFlowDbContext>` + constructor `(HealthFlowDbContext db)` | `Program.cs`, `PatientsController.cs` |
| Data access → database | `ConnectionStrings:HealthFlow` | `appsettings.Development.json` |
| Entity → table | `DbSet<PatientRecord>` + `OnModelCreating` (unique index) | `HealthFlowDbContext.cs` |
| C# → JSON | Return `PatientResponse` | `PatientsController.cs` |
| DB failure → 503 | `AddExceptionHandler` + `UseExceptionHandler()` | `Program.cs` |

#### Controllers compared

| | HealthController | PatientsController |
|---|---|---|
| Purpose | Is the API alive? | Save and read patient records |
| URL | `GET /api/health` | `PUT`/`GET /api/hospitals/{hospitalId}/patients/{patientId}` |
| Input | None | Route values + JSON body |
| Database | No | Yes, `HealthFlowDbContext` via DI |
| Results | 200 | 200, 201, 400, 404, 409, 503 |

#### DTO vs entity

| Class | Kind | Direction | Why it exists |
|---|---|---|---|
| `UpsertPatientRequest` | DTO | JSON in | Only the fields a client may send; validation rules (400 before the controller runs) |
| `PatientResponse` | DTO | JSON out | Stable JSON contract, independent of table columns |
| `PatientRecord` | Entity | C# ⇄ SQL row | Mirrors the table, including `Id` and `UpdatedAtUtc`, which clients must not set |

#### 3. Request flows

#### 3.1 Health check — Implemented

```mermaid
sequenceDiagram
    participant U as User
    participant R as React (App.tsx)
    participant V as Vite :5173
    participant A as ASP.NET Core :5080
    participant H as HealthController
    U->>R: click "Check backend connectivity"
    R->>V: GET /api/health
    V->>A: forward GET /api/health (proxy)
    A->>H: routing matches [Route("api/health")] + [HttpGet]
    H-->>A: HealthResponse object
    A-->>V: 200 + JSON
    V-->>R: 200 + JSON
    R-->>U: shows JSON (setData)
```

#### 3.2 Save patient — Implemented

```mermaid
sequenceDiagram
    participant R as React
    participant V as Vite
    participant A as ASP.NET Core
    participant P as PatientsController
    participant E as EF Core DbContext
    participant S as SQL LocalDB
    R->>V: PUT /api/hospitals/H1/patients/P1 {firstName,...}
    V->>A: forward (proxy)
    A->>A: route match, JSON → DTO, validate ([ApiController])
    alt invalid input
        A-->>R: 400 ProblemDetails
    end
    A->>P: Put(hospitalId, patientId, dto) with DbContext injected (DI)
    P->>E: find existing (H1, P1)
    E->>S: SELECT ... WHERE HospitalId=@p0 AND HospitalPatientId=@p1
    S-->>E: row or nothing
    P->>E: add new or change existing, SaveChangesAsync
    E->>S: INSERT or UPDATE (one transaction)
    S-->>E: ok / unique-key violation / unavailable
    P-->>A: 201 Created or 200 OK (DTO); 503 if SQL down
    A-->>R: JSON
```

#### 4. Parts

#### 4.1 Vite dev server

Steps, with example:
1. `npm run dev` starts Vite on `http://localhost:5173` (fixed by `strictPort` in `vite.config.ts`).
2. Browser asks for `/` → Vite returns `index.html`, then `/src/main.tsx`, compiling TypeScript/JSX to plain JavaScript on the fly.
3. Browser calls `/api/health` → path starts with `/api` → Vite forwards it to `http://localhost:5080/api/health`.
4. On a file save, Vite pushes the change to the open page (hot module replacement) without a full reload.

It is a Node.js tool from the JavaScript world, not part of .NET. It exists only in development; in production the React files are built once (`npm run build` → static files) and served by a web host or CDN, and a gateway or the same origin does the routing.

**What to say:** "In development the UI is served by Vite, which also proxies `/api` to the backend so the browser only ever talks to one origin. That avoids CORS in development. In production the UI is static files behind a CDN, and API routing moves to a gateway or the same host."

**Q&A**
- Why not call `http://localhost:5080` directly from the browser? Different port means different origin, so the browser blocks it unless the API sends CORS headers.
- Is the proxy in the production path? No. It is a development convenience.

#### 4.2 ASP.NET Core API

Steps, with example:
1. `dotnet run` executes `Program.cs`: builds the app, registers services (DI), starts the Kestrel web server on port 5080 (`launchSettings.json`).
2. A request `GET /api/health` enters the **middleware pipeline**, reaches `MapControllers()` routing, and matches `HealthController.Get`.
3. The method returns a C# object; ASP.NET Core serializes it to JSON with status 200.

**What to say:** "The API is a thin HTTP layer: routing, validation, status codes and JSON. Business and storage work sit behind it, and dependencies are injected rather than created."

**Q&A**
- What is DI? The framework creates objects (for example the DbContext) and passes them to constructors, so classes do not build their own dependencies and tests can swap them.
- What does `[ApiController]` give you? Automatic 400 responses on invalid input and binding conventions.

#### 4.3 EF Core and SQL — Implemented

Steps, with example:
1. `PatientsController` receives `HealthFlowDbContext` through its constructor (DI).
2. It queries `(H1, P1)`; EF Core generates a parameterized `SELECT`.
3. It adds or changes the entity and calls `SaveChangesAsync`; EF Core sends `INSERT` or `UPDATE` inside one transaction.
4. SQL enforces the unique key `(HospitalId, HospitalPatientId)`, so two racing requests cannot create two rows.

**What to say:** "Identity is hospital ID plus that hospital's patient ID. The database enforces uniqueness, because only the database can guarantee it under concurrency. Cross-hospital matching is a separate, deliberate design problem."

### 5. Trace one request

| Entry URL | Components passed | Breakpoints that hit |
|---|---|---|
| `http://localhost:5173` + click the button | React → Vite proxy → API → controller | Browser `fetch` and C# controller |
| `http://localhost:5173/api/health` | Vite proxy → API → controller | C# controller |
| `http://localhost:5080/api/health` | API → controller | C# controller |

Breakpoints:
1. Browser F12 → Sources → `App.tsx` → `const response = await fetch(...)`. Watch `loading`.
2. VS Code (debugger attached to `HealthFlow.Api`) → `HealthController.cs` → `var response = new HealthResponse(...)`. Read the Call Stack bottom to top: Kestrel → middleware → routing → controller.
3. Browser F12 → Network → `health` → Headers (URL stays on 5173: proxy, not redirect), Response (camelCase JSON), Timing (Waiting grows while paused in C#).

### 6. File map

| File | Layer | What it does | Status |
|---|---|---|---|
| `HealthFlow.Web/index.html` | Frontend | Empty page with `<div id="root">`; loads `main.tsx` | Implemented |
| `HealthFlow.Web/src/main.tsx` | Frontend | Starts React and draws `<App/>` into `root` | Implemented |
| `HealthFlow.Web/src/App.tsx` | Frontend | Page, state, API calls, result display | Implemented |
| `HealthFlow.Web/vite.config.ts` | Frontend tooling | Dev server port and `/api` proxy | Implemented |
| `HealthFlow.Web/package.json` | Frontend tooling | Libraries and `npm` scripts | Implemented |
| `HealthFlow.Api/Program.cs` | API | Startup, DI registration, routing | Implemented |
| `HealthFlow.Api/Controllers/HealthController.cs` | API | `GET /api/health` | Implemented |
| `HealthFlow.Api/Properties/launchSettings.json` | API config | Port 5080, Development environment | Implemented |
| `HealthFlow.Api/appsettings*.json` | API config | Logging; LocalDB connection string | Implemented |
| `HealthFlow.Api/HealthFlow.Api.http` | Dev tool | Ready-made HTTP requests | Implemented |
| `HealthFlow.Api/Controllers/PatientsController.cs` | API | `PUT`/`GET` patient | Implemented |
| `HealthFlow.Api/Contracts/PatientDtos.cs` | API | Request/response JSON shapes | Implemented |
| `HealthFlow.Api/Data/PatientRecord.cs` | Data | Entity → table columns | Implemented |
| `HealthFlow.Api/Data/HealthFlowDbContext.cs` | Data | EF Core context, unique key | Implemented |
| `HealthFlow.Api/DatabaseUnavailableExceptionHandler.cs` | API | SQL failure → 503 ProblemDetails | Implemented |

### 7. What later milestones replace

| Today (Milestone 1) | Replaced by | Milestone | Azure equivalent |
|---|---|---|---|
| PUT saves synchronously and returns 201/200 | 202 Accepted + queue + worker + status endpoint | 2 | Service Bus, Container Apps / Functions |
| Controller calls `DbContext` directly | Shared application service used by API and worker | 2 | — |
| SQL error → 503, no retry | Retries with backoff, dead-letter queue, idempotency | 3 | Service Bus DLQ, EF `EnableRetryOnFailure` |
| Last write wins on PUT | Version/ETag optimistic concurrency | 3–4 | — |
| `EnsureCreated()` | EF Core migrations | Before Azure | Azure SQL |
| LocalDB + Windows sign-in | Azure SQL + Managed Identity | 5–6 | Entra ID, Key Vault |
| No authentication | JWT: client credentials (hospitals), OIDC (users) | 5 | Entra ID |
| Console logs | Distributed tracing | 5 | Application Insights |
| Vite dev proxy | Static hosting + `/api` routing | 6 | Static Web Apps |

### 8. Program.cs explained

Program.cs runs once at startup. It has two moments that must not be mixed up:

| Moment | What happens | Lines |
|---|---|---|
| Startup (once) | Register recipes, build the app, create the database if missing, set up the pipeline, start listening | `Add...`, `Build()`, `EnsureCreated()`, `Use...`/`Map...`, `Run()` |
| Each request | Exception handler wraps it, routing picks the controller, DI creates a new DbContext, the controller works, the response is sent | No Program.cs line runs again; the startup setup is used |

| Line | Meaning | Used later by |
|---|---|---|
| `WebApplication.CreateBuilder(args)` | Loads configuration: `appsettings.json` → `appsettings.{Environment}.json` → user secrets → environment variables → command-line `args` (later sources win). `args` are command-line arguments, not the HTTP request | Connection string, port, environment |
| `AddControllers()` | Registers controller support; controllers (`ControllerBase` + `[ApiController]`) are discovered automatically | `MapControllers()` |
| `AddDbContext<HealthFlowDbContext>(...UseSqlServer(...))` | Registers a **scoped** DbContext (one per request) and its connection string. No connection opens here; it opens when a query runs and returns to the connection pool | `PatientsController` constructor (DI) |
| `AddProblemDetails()` | Standard error JSON (`type`, `title`, `status`) | All 400/404/409/503 responses |
| `AddExceptionHandler<DatabaseUnavailableExceptionHandler>()` | Custom handler: SQL failure → 503 "retry later" | `UseExceptionHandler()` |
| `Build()` | Finishes registration and creates the app | Everything below |
| `CreateScope()` + `EnsureCreated()` | DbContext is scoped, so startup needs a scope to get one; creates the database and table if missing (fail fast on a bad connection string). Cannot change an existing table; real projects use migrations | Startup only |
| `UseExceptionHandler()` | First middleware, so it wraps everything after it. SQL failure → 503; any other failure → 500 ProblemDetails; never a stack trace to the caller | Every request |
| `MapControllers()` | Routing: URL + HTTP verb → controller method, e.g. `PUT .../patients/P1` → `PatientsController.Put` | Every request |
| `Run()` | Starts Kestrel listening on port 5080 and blocks until shutdown | — |

Interview terms:

| Term | Meaning |
|---|---|
| Composition root | The one place where dependencies are wired together (Program.cs) |
| Service lifetimes | Singleton (one per app), scoped (one per request), transient (new each time). DbContext is scoped because it is not thread-safe |
| Middleware pipeline | Chain every request passes through; order matters |
| Configuration precedence | Later sources override earlier ones; Azure App Service settings arrive as environment variables, so no code change is needed |
| Environment | `ASPNETCORE_ENVIRONMENT` (from launchSettings locally) selects `appsettings.{Environment}.json` |
| Kestrel | ASP.NET Core's built-in web server |
| Fail fast | Configuration errors surface at startup, not on the first user request |

**What to say:** "Program.cs is the composition root. `CreateBuilder` loads configuration from appsettings, the environment-specific file, environment variables and command-line arguments. I register services in the DI container: controllers, a scoped EF Core DbContext with its connection string, ProblemDetails and a custom exception handler that maps SQL failures to 503. After `Build`, I create a scope to make sure the database exists. Then I configure the middleware pipeline, exception handler first so every failure becomes a clean ProblemDetails response without internal details, then routing to controllers. `Run` starts Kestrel listening."

</details>
