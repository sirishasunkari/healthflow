# HealthFlow architecture

Living document. Updated at every checkpoint. **Implemented** means it runs today; **Planned** means it is the agreed next step and does not exist yet.

## 1. End-to-end picture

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

## 1a. Who calls HealthFlow

| Actor | Direction | Calls | Real-world example | Sign-in (Milestone 5) |
|---|---|---|---|---|
| Hospital system (EHR / integration engine) | **Sends** records | `PUT` patient | A hospital's EHR pushes a new or changed patient (often HL7/FHIR) | OAuth client credentials (machine) |
| Hospital admin / reconciliation job | Reads **its own** records | `GET` list, `GET` one | "Which of our patients does HealthFlow hold?" | Client credentials or OIDC; **only its own hospital** |
| Authorized downstream app | **Reads** permitted data | `GET` one | Clinician app, lab, insurer, care-coordination service | OIDC (users) or client credentials; scoped by role and consent |
| Analytics / research | Reads in bulk | Separate export, not this API | De-identified reporting | Separate pipeline |

Today the React page plays every actor. Locally there is no sign-in, so any caller can read any hospital; tenant isolation arrives with authentication.

## 2. Who turns what into what

| Step | Converts | Done by |
|---|---|---|
| Form → request | Typed values → JSON text | `App.tsx` (`JSON.stringify`) |
| Request → C# object | JSON text → DTO object | ASP.NET Core model binding (`System.Text.Json`) |
| C# object → SQL | Entity changes → `INSERT`/`UPDATE`/`SELECT` | EF Core |
| SQL rows → C# object | Rows → entity objects | EF Core |
| C# object → response | DTO object → JSON text | ASP.NET Core (`System.Text.Json`) |
| Response → page | JSON text → JS object → screen | `App.tsx` (`response.json()`, `setData`) |

EF Core never produces JSON. EF Core only speaks **C# objects ↔ SQL**. ASP.NET Core speaks **JSON ↔ C# objects**.

## 2a. How the components relate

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

### Controllers compared

| | HealthController | PatientsController |
|---|---|---|
| Purpose | Is the API alive? | Save and read patient records |
| URL | `GET /api/health` | `PUT`/`GET /api/hospitals/{hospitalId}/patients/{patientId}` |
| Input | None | Route values + JSON body |
| Database | No | Yes, `HealthFlowDbContext` via DI |
| Results | 200 | 200, 201, 400, 404, 409, 503 |

### DTO vs entity

| Class | Kind | Direction | Why it exists |
|---|---|---|---|
| `UpsertPatientRequest` | DTO | JSON in | Only the fields a client may send; validation rules (400 before the controller runs) |
| `PatientResponse` | DTO | JSON out | Stable JSON contract, independent of table columns |
| `PatientRecord` | Entity | C# ⇄ SQL row | Mirrors the table, including `Id` and `UpdatedAtUtc`, which clients must not set |

## 3. Request flows

### 3.1 Health check — Implemented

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

### 3.2 Save patient — Implemented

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

## 4. Parts

### 4.1 Vite dev server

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

### 4.2 ASP.NET Core API

Steps, with example:
1. `dotnet run` executes `Program.cs`: builds the app, registers services (DI), starts the Kestrel web server on port 5080 (`launchSettings.json`).
2. A request `GET /api/health` enters the **middleware pipeline**, reaches `MapControllers()` routing, and matches `HealthController.Get`.
3. The method returns a C# object; ASP.NET Core serializes it to JSON with status 200.

**What to say:** "The API is a thin HTTP layer: routing, validation, status codes and JSON. Business and storage work sit behind it, and dependencies are injected rather than created."

**Q&A**
- What is DI? The framework creates objects (for example the DbContext) and passes them to constructors, so classes do not build their own dependencies and tests can swap them.
- What does `[ApiController]` give you? Automatic 400 responses on invalid input and binding conventions.

### 4.3 EF Core and SQL — Implemented

Steps, with example:
1. `PatientsController` receives `HealthFlowDbContext` through its constructor (DI).
2. It queries `(H1, P1)`; EF Core generates a parameterized `SELECT`.
3. It adds or changes the entity and calls `SaveChangesAsync`; EF Core sends `INSERT` or `UPDATE` inside one transaction.
4. SQL enforces the unique key `(HospitalId, HospitalPatientId)`, so two racing requests cannot create two rows.

**What to say:** "Identity is hospital ID plus that hospital's patient ID. The database enforces uniqueness, because only the database can guarantee it under concurrency. Cross-hospital matching is a separate, deliberate design problem."

## 5. Trace one request

| Entry URL | Components passed | Breakpoints that hit |
|---|---|---|
| `http://localhost:5173` + click the button | React → Vite proxy → API → controller | Browser `fetch` and C# controller |
| `http://localhost:5173/api/health` | Vite proxy → API → controller | C# controller |
| `http://localhost:5080/api/health` | API → controller | C# controller |

Breakpoints:
1. Browser F12 → Sources → `App.tsx` → `const response = await fetch(...)`. Watch `loading`.
2. VS Code (debugger attached to `HealthFlow.Api`) → `HealthController.cs` → `var response = new HealthResponse(...)`. Read the Call Stack bottom to top: Kestrel → middleware → routing → controller.
3. Browser F12 → Network → `health` → Headers (URL stays on 5173: proxy, not redirect), Response (camelCase JSON), Timing (Waiting grows while paused in C#).

## 6. File map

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

## 7. What later milestones replace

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

## 8. Program.cs explained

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

## 9. Milestone 2 design — async processing with a durable queue (Planned)

Problem: processing takes 5–30 s, but the ack must be under 200 ms, an accepted record must never be lost, and at ~350 writes/s × 30 s about 10,000 requests would be held open. Recognition cue: work takes longer than the caller can wait → decouple with a queue.

```mermaid
sequenceDiagram
    participant H as Hospital
    participant A as API
    participant S as SQL
    participant Q as Queue (Service Bus)
    participant W as Worker
    H->>A: PUT /api/hospitals/H1/patients/P1
    A->>S: insert Operation (Pending)
    A->>Q: send message (operationId)
    A-->>H: 202 Accepted + Location /api/operations/{id}
    Q->>W: deliver message
    W->>W: process 5–30 s
    alt success
        W->>S: upsert PatientRecord + Operation Succeeded
    else business rule failure
        W->>S: Operation Failed + reasons (no retry)
    else transient failure
        W->>Q: abandon → retry with backoff → DLQ after N tries
    end
    H->>A: GET /api/operations/{id}
    A-->>H: Pending / Succeeded / Failed
```

| Part | Milestone 1 | Milestone 2 |
|---|---|---|
| `PUT` | 201/200 after saving | 202 Accepted + `Location: /api/operations/{id}` |
| Status | — | `GET /api/operations/{operationId}` |
| Entity | — | Operation: OperationId, HospitalId, PatientId, Status, Errors, CreatedAt, CompletedAt |
| Processing | In the request | .NET Worker Service reading the queue |
| Shared logic | Controller | Application service used by API and worker |
| Azure | — | Service Bus queue; worker on Container Apps or Functions |

| Alternative | Verdict |
|---|---|
| Stay synchronous, scale the API | Does not fix the 30 s wait |
| In-process background task | Loses accepted records on restart (demonstrated on purpose) |
| Database table as queue | Fine small; polling and lock contention at scale |
| Service Bus | Chosen: durable, retries, DLQ, sessions for ordering |
| Event Hubs / Kafka | For streams and replay; overkill for per-record commands |
| Storage Queues | Cheaper; no sessions, weaker DLQ |

| Gain | Cost |
|---|---|
| Ack in ~20 ms | Client polls for status (or webhook) |
| Intake survives DB/worker outages | Eventual consistency (seconds) |
| Workers autoscale on queue length | At-least-once delivery → idempotent worker needed (M3) |
| Failures isolated in DLQ | DLQ depth and queue age must be monitored |

| Failure | Expected behaviour |
|---|---|
| Worker crashes mid-record | Lock expires, message redelivered, no loss |
| Duplicate delivery | Worker skips when the operation already succeeded (M3) |
| Invalid record | Operation Failed with reasons, not retried |
| Transient error | Retry with backoff, then DLQ + alert |
| API crashes between DB write and send | Dual-write problem → outbox pattern (M3) |

**What to say:** "Processing takes up to 30 seconds but the ack must be under 200 ms, so I decouple intake from processing. The API validates the shape, records an operation as pending, puts a message on a durable Service Bus queue and returns 202 with a status URL. Workers process at their own pace and autoscale on queue length. Failures retry with backoff and land in a dead-letter queue. Delivery is at-least-once, so the worker must be idempotent, and I use the outbox pattern to avoid losing a message between the database write and the send."

Follow-ups: the queue goes down, what happens to intake? Two updates for one patient processed out of order? Alternatives to polling (webhooks, SignalR, long polling)? Transfer: video upload → transcoding, order → fulfilment, report generation.

## 10. Durability: transactional outbox (Planned, M2–M3)

Dual-write problem: the API would write to SQL and send to Service Bus, which cannot share a transaction. A crash between them leaves an orphan Pending operation (never processed) or a message with no operation. Fix: the API writes only to SQL, in one transaction; a relay moves outbox rows to the queue.

```mermaid
sequenceDiagram
    autonumber
    participant H as Hospital
    participant A as API
    participant S as SQL (one database)
    participant R as Outbox relay
    participant Q as Service Bus queue
    participant W as Worker

    H->>A: PUT /hospitals/H1/patients/P1 { record JSON }
    A->>A: check shape (400 if bad)
    A->>S: ONE transaction: INSERT Operation (Pending) + INSERT OutboxMessage (payload)
    S-->>A: committed
    A-->>H: 202 Accepted { operationId }

    loop every second
        R->>S: SELECT OutboxMessage WHERE SentAt IS NULL
        S-->>R: unsent rows
        R->>Q: send message (MessageId = operationId, body = payload)
        Q-->>R: ack (stored durably)
        R->>S: UPDATE OutboxMessage SET SentAt = now
    end

    Q->>W: deliver message (locked to this worker)
    W->>S: read Operation, is it still Pending?
    alt already done (duplicate)
        W->>Q: complete (skip)
    else Pending
        W->>W: validate + process (5–30 s)
        W->>S: ONE transaction: upsert PatientRecord (version check) + Operation = Succeeded or Failed
        W->>Q: complete (remove message)
    end

    H->>A: GET /operations/{operationId}
    A->>S: read Operation
    S-->>A: Status + reasons
    A-->>H: 200 { status: Succeeded }
```

| # | From → To | Sends | Receiver does |
|---|---|---|---|
| 1 | Hospital → API | `PUT …/patients/P1` + record JSON | Checks the shape; 400 if invalid |
| 2 | API → SQL | One transaction: Operation (Pending) + OutboxMessage (payload) | Saves both or neither |
| 3 | API → Hospital | 202 + operationId | Hospital keeps the ticket |
| 4 | Relay → SQL | Read unsent outbox rows | Returns rows with no SentAt |
| 5 | Relay → Queue | Message (MessageId = operationId) | Stores durably, acks |
| 6 | Relay → SQL | Mark row sent | Crash before this → resent (duplicate) |
| 7 | Queue → Worker | Message, locked to the worker | Worker crash → lock expires → redelivered |
| 8 | Worker → SQL | Is the operation still Pending? | Not Pending → skip (idempotent) |
| 9 | Worker | — | Validates and processes (5–30 s) |
| 10 | Worker → SQL | One transaction: upsert record (version check) + Operation Succeeded/Failed | Record and status change together |
| 11 | Worker → Queue | Complete | Message removed |
| 12 | Hospital → API → SQL | `GET /operations/{id}` | Pending / Succeeded / Failed + reasons |

| Crash point | Outcome |
|---|---|
| Before the PUT transaction commits | Nothing saved, no 202; hospital retries (PUT is idempotent) |
| After commit, before 202 | Both rows exist; relay sends; hospital retry is harmless |
| Relay crashes before sending | Row still unsent; sent next loop |
| Relay crashes after send, before marking | Sent twice; worker skips the duplicate; Service Bus duplicate detection also drops it within its window |
| Worker crashes mid-processing | Lock expires; message redelivered |

Housekeeping: delete or archive sent outbox rows so the table stays small.
