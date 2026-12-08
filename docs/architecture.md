# HealthFlow architecture

[High-level design (HLD)](#high-level-design-hld) · [Low-level design (LLD)](#low-level-design-lld) · [Milestone 1 reference](#milestone-1-reference)

## High-level design (HLD)

### Current architecture (Milestone 2)

HealthFlow accepts and processes synthetic hospital patient records. One ASP.NET Core process hosts the HTTP API, outbox relay and session worker. SQL Server LocalDB and the Azure Service Bus queue sit outside that process. LocalDB is the development database, and the recorded integration run used Azure Service Bus.

```mermaid
flowchart TB
    UI["1. Hospitals / React UI<br/>Submit · Status · Retrieve"]
    subgraph Backend["One ASP.NET Core process"]
        API["2. ASP.NET Core Web API<br/>Accept and query"]
        Relay["4. Outbox relay<br/>Publish pending work"]
        Worker["6. Session worker<br/>Consume and settle messages"]
        Processor["7. Patient processor<br/>Validate and update"]
    end
    SQL[("3. SQL Server LocalDB")]
    Bus["5. Azure Service Bus<br/>patient-submissions queue"]
    UI -->|"PUT and GET (Vite proxy in development)"| API
    API -.->|"202 after intake commit"| UI
    API -->|"Save intake and query committed data"| SQL
    SQL -->|"Unsent outbox rows"| Relay
    Relay -.->|"Mark sent"| SQL
    Relay -->|"Publish"| Bus
    Bus -->|"Session-locked delivery"| Worker
    Worker --> Processor
    Processor -->|"Commit result and status"| SQL
    Worker -->|"Complete or abandon"| Bus
    classDef app fill:#1e3a5f,stroke:#7398d0,color:#fff
    classDef data fill:#1e4936,stroke:#64a581,color:#fff
    classDef broker fill:#6b361b,stroke:#d49a6a,color:#fff
    class API,Relay,Worker,Processor app
    class SQL data
    class Bus broker
```

Follow boxes 1–7 for a submission. Status checks and patient reads use boxes 1–3.

1. **Hospitals / React UI.** Submit a record, check operation status or read a patient record. [App.tsx](../HealthFlow.Web/src/App.tsx) · [Vite proxy](../HealthFlow.Web/vite.config.ts)
2. **ASP.NET Core Web API.** Validate the request and return 202 after SQL commits intake. Serve status and patient reads from SQL. The health route checks HTTP liveness. [PatientsController](../HealthFlow.Api/Controllers/PatientsController.cs) · [OperationsController](../HealthFlow.Api/Controllers/OperationsController.cs) · [HealthController](../HealthFlow.Api/Controllers/HealthController.cs)
3. **SQL Server LocalDB.** Store the operation ticket, outbox message and latest committed patient version. [HealthFlowDbContext](../HealthFlow.Api/Data/HealthFlowDbContext.cs)
4. **Outbox relay.** Read unsent rows from box 3, publish them to box 5 and mark each row sent after acknowledgement. [OutboxRelay](../HealthFlow.Api/Messaging/OutboxRelay.cs)
5. **Azure Service Bus.** Buffer messages and deliver them under a patient session lock. [ServiceBusSettings](../HealthFlow.Api/Messaging/ServiceBusSettings.cs)
6. **Session worker.** Receive one callback per session, with up to eight concurrent sessions. Call box 7 and complete or abandon the delivery. [PatientSubmissionWorker](../HealthFlow.Api/Messaging/PatientSubmissionWorker.cs)
7. **Patient processor.** Check operation status, validate the patient record and commit the result to box 3. [PatientProcessor](../HealthFlow.Api/Processing/PatientProcessor.cs)

### Worker deployment

Today `Program.cs` starts the relay and worker in the API host when the Service Bus namespace is configured. API and worker therefore share a release, process lifecycle and compute resources. The current HLD above shows this topology.

#### Proposed independent worker

```mermaid
flowchart LR
    Client["HTTP client"] --> API["API deployment"]
    subgraph WH["Independent worker deployment (proposed)"]
        Relay["Outbox relay"]
        Consumer["Session worker and patient processor"]
    end
    DB[("Shared SQL Server")]
    Bus["Azure Service Bus"]
    API -->|"Intake, status and reads"| DB
    Relay -->|"Read outbox and mark sent"| DB
    Relay -->|"Publish"| Bus
    Bus -->|"Deliver"| Consumer
    Consumer -->|"Settle"| Bus
    Consumer -->|"Commit result and status"| DB
```

This proposal places both background services in the worker deployment and initially shares SQL and the message contract with the API. One relay can run with the initial worker instance. Before adding replicas, define how relay ownership works so multiple instances do not publish the same rows concurrently. Use queue age, processing contention or a separate release cadence to decide whether the split is worth the added deployment and monitoring work.

## Low-level design (LLD)

### Execution flows

Each sequence has its own step numbers.

#### Submit a patient update

```mermaid
sequenceDiagram
    actor C as Client
    participant A as PatientsController
    participant S as SQL Server
    participant R as OutboxRelay
    participant Q as Service Bus
    participant W as Session worker
    participant P as PatientProcessor
    C->>A: 1. PUT /api/hospitals/{hospitalId}/patients/{patientId}
    Note over C,A: ASP.NET Core validates request shape before Put
    rect rgb(227, 240, 253)
        Note over A,S: 2. SQL transaction 1 — acceptance
        A->>S: SaveChangesAsync inserts Pending operation and outbox row
        S-->>A: Commit both rows
    end
    A-->>C: 3. 202 Accepted with operation body and Location
    R->>S: 4. Read unsent outbox rows
    R->>Q: Send JSON with operation MessageId and patient SessionId
    Q-->>R: Send acknowledged
    Note over R,W: After publish, delivery and the sent marker can race
    R->>S: Save SentAtUtc separately
    Q->>W: 5. Deliver with session lock
    W->>P: Deserialize payload and call scoped processor
    P->>S: Look up operation
    Note over S,P: 6. Process only if Pending
    alt Operation is Pending
        P->>P: Simulate work and validate date of birth
        rect rgb(227, 240, 253)
            Note over S,P: SQL transaction 2 — processing result
            P->>S: BeginTransactionAsync
            alt Business rule passes
                P->>S: Insert first version or update only if newer
                P->>S: Save Succeeded and CompletedAtUtc
            else Business rule fails
                P->>S: Save Failed, Errors and CompletedAtUtc
            end
            P->>S: CommitAsync
        end
    else Missing or terminal operation
        P->>P: Log and skip
    end
    P-->>W: Return
    W->>Q: 7. Complete delivery
```

1. **Validate.** ASP.NET Core returns 400 for invalid request shape before `Put` runs.
2. **Commit acceptance.** One SQL transaction saves both the Pending operation and the serialized outbox row. SQL must be available to accept work.
3. **Acknowledge.** The API returns 202 with the operation ID and `Location: /api/operations/{operationId}`. The relay can see the committed rows regardless of when the client receives the response.
4. **Publish.** The relay reads up to 50 rows ordered by `CreatedAtUtc` and waits about one second between passes. It sends the operation GUID as `MessageId` and `hospitalId:patientId` as `SessionId`, then saves `SentAtUtc` separately.
5. **Receive.** Service Bus delivers under a session lock. The worker deserializes the message and calls the processor in a new scope. Delivery can begin before the relay saves `SentAtUtc`.
6. **Commit processing.** The processor skips missing or terminal operations. For Pending operations, the simulated five-second delay in Development runs before the second SQL transaction. That transaction commits either the valid upsert and `Succeeded`, or `Failed` with a reason such as a future birth date. Valid equal or older versions complete `Succeeded` without changing the stored row.
7. **Settle.** The worker completes the message after the processor returns. On an exception it attempts to abandon the delivery.

#### Check operation status

```mermaid
sequenceDiagram
    actor C as Client
    participant A as OperationsController.Get
    participant S as SQL Server
    C->>A: 1. GET /api/operations/{operationId}
    A->>S: 2. Query Operations by GUID without tracking
    alt Ticket exists
        S-->>A: Operation row
        A-->>C: 3. Return 200 with operation status
    else Unknown operation
        S-->>A: No row
        A-->>C: 3. Return 404 Not Found
    end
```

1. **Request status.** The UI checks the operation URL on demand.
2. **Read the ticket.** The controller queries SQL by operation ID.
3. **Return the outcome.** A known ticket returns 200 with `Pending`, `Succeeded` or `Failed`, plus errors when present. An unknown ticket returns 404.

#### Read patient records

```mermaid
sequenceDiagram
    actor C as Client
    participant A as PatientsController
    participant S as SQL Server
    alt GET /api/hospitals/{hospitalId}/patients/{patientId}
        C->>A: 1. Request one patient
        A->>S: 2. Query by hospital and patient ID without tracking
        S-->>A: Committed row or no match
        A-->>C: 3. Return 200 with PatientResponse or 404
    else GET /api/hospitals/{hospitalId}/patients
        C->>A: 1. Request hospital records
        A->>S: 2. Query by hospital ID without tracking
        S-->>A: Committed rows
        A-->>C: 3. Return 200 with an array
    end
```

1. **Request records.** Choose the route for one patient or the hospital list.
2. **Read committed data.** SQL may still contain an earlier version while an update is pending.
3. **Return records.** A single read returns 200 or 404. A list always returns 200 when the query succeeds, with an unpaginated array that may be empty.

`GET /api/health` returns app name, health string and UTC time and exercises only the HTTP handler.

### SQL schema

The diagram shows the EF Core SQL Server model created for a fresh database by `EnsureCreated`. The three tables have independent primary keys. Intake assigns the same GUID to the operation and outbox row in code, and operations identify the patient by hospital and patient IDs. Those associations have no database foreign keys. [EF Core model](../HealthFlow.Api/Data/HealthFlowDbContext.cs)

```mermaid
erDiagram
    PatientRecords {
        int Id PK "identity"
        nvarchar(50) HospitalId
        nvarchar(50) HospitalPatientId
        nvarchar(100) FirstName
        nvarchar(100) LastName
        date DateOfBirth
        int Version
        datetime2 UpdatedAtUtc
    }
    Operations {
        uniqueidentifier Id PK
        nvarchar(50) HospitalId
        nvarchar(50) HospitalPatientId
        nvarchar(20) Status "enum stored as text"
        nvarchar(1000) Errors "nullable"
        datetime2 CreatedAtUtc
        datetime2 CompletedAtUtc "nullable"
    }
    OutboxMessages {
        uniqueidentifier Id PK
        nvarchar(101) SessionId
        nvarchar(max) Payload "serialized PatientSubmission"
        datetime2 CreatedAtUtc
        datetime2 SentAtUtc "nullable"
    }
```

- `PatientRecords` has a unique composite index on `(HospitalId, HospitalPatientId)`.
- `OutboxMessages` has a composite index on `(SentAtUtc, CreatedAtUtc)` for the relay's unsent-row query.

### Class dependencies and code mapping

```mermaid
classDiagram
    ControllerBase <|-- PatientsController
    ControllerBase <|-- OperationsController
    ControllerBase <|-- HealthController
    BackgroundService <|-- OutboxRelay
    BackgroundService <|-- PatientSubmissionWorker
    DbContext <|-- HealthFlowDbContext
    PatientsController --> HealthFlowDbContext
    OperationsController --> HealthFlowDbContext
    OutboxRelay ..> HealthFlowDbContext : resolves per pass
    OutboxRelay --> ServiceBusClient
    OutboxRelay --> ServiceBusSettings
    PatientSubmissionWorker --> ServiceBusClient
    PatientSubmissionWorker --> ServiceBusSettings
    PatientSubmissionWorker ..> PatientProcessor : resolves per delivery
    PatientsController ..> PatientSubmission : serializes
    PatientSubmissionWorker ..> PatientSubmission : deserializes
    PatientProcessor ..> PatientSubmission : processes
    PatientProcessor --> HealthFlowDbContext
    HealthFlowDbContext ..> PatientRecord : maps
    HealthFlowDbContext ..> Operation : maps
    HealthFlowDbContext ..> OutboxMessage : maps
```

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

## System design patterns

- **Transactional outbox.** One SQL commit makes the operation ticket and publish intent durable together. The relay bridges that transaction to Service Bus and may publish the same row again after a crash.
- **Asynchronous request-reply.** HTTP 202 acknowledges durable acceptance and `Location` gives the client a status endpoint. Patient GET serves the latest committed record while processing continues.
- **Queue-based load leveling and per-patient serialization.** The broker buffers work and groups deliveries by patient session. Other sessions can progress in parallel. A hot patient still uses one callback at a time.
- **Idempotent consumer with a version guard.** The processor skips terminal operation IDs on redelivery. The conditional SQL update also protects against stale updates submitted under different operation IDs.

## Synchronous and asynchronous intake

| Design decision | M1 synchronous baseline | M2 asynchronous intake |
|---|---|---|
| Meaning of successful PUT | 201 for create or 200 for update after the record write | 202 after the operation and outbox commit. The status URL tracks processing. |
| Where work happens | Inside the HTTP request | In a background worker after broker delivery |
| Read immediately after a successful PUT | The write has committed | The read may still see an earlier version or return 404 for a first submission |
| Failure and recovery | Write results are returned to the caller in the request path | Intake failures are returned over HTTP. Business failures appear on the operation ticket. Broker and worker failures can delay completion. |
| Operational dependencies | HTTP API and SQL | SQL for acceptance and reads, plus relay and Service Bus for processing |

## Failure behavior and proof

| Failure point | Behavior and remaining work |
|---|---|
| SQL write fails at intake | No accepted response for the failed write. The request error handler maps handled SQL failures to 503. |
| SQL commit succeeds but client misses 202 | Work can continue. A repeated PUT creates a new operation GUID. API-level request deduplication remains future work. |
| Broker unavailable or relay fails before publish | Outbox row remains unsent and a later pass retries. If no namespace is configured, relay and worker are off and new submissions stay Pending. |
| Relay sends then crashes before marking sent | It may publish again. Operation status guards against replay after a terminal commit. Broker duplicate detection depends on queue configuration. |
| Worker crashes before commit | If the result transaction did not commit, the operation remains Pending. Lock expiry allows redelivery. |
| Worker commits but completion fails | Redelivery can find the terminal operation and skip the work. |
| Business rule fails | The processor commits Failed with a reason; the worker completes that delivery. |
| Valid submission carries an equal or lower version | The operation completes Succeeded and the latest committed patient row stays as it was. |
| Worker throws, including malformed payloads | The worker attempts to abandon. Service Bus can dead-letter at the queue's delivery limit. Application-managed backoff, DLQ monitoring/replay and reconciliation of stranded Pending operations remain future work. |
| Extra application instances | Each instance starts a relay. The current relay has no row-claim protocol, so concurrent publishers may duplicate sends. Validate ordering, replay and locking before scaling. |

The [Milestone 2 implementation commit](https://github.com/sirishasunkari/healthflow/commit/310e3eab4ae32dd1164eff6fe1d55b9b279b65de) records a Service Bus smoke run: about 12 ms acknowledgment and about 6 s to Succeeded, v3 retained after v2, future birth date ended Failed. These are individual observations. Failure injection, repeat-delivery testing, load percentiles and production SLOs still need evidence.

## Implemented and pending

| Area | Implemented in M2 | Pending or still to verify |
|---|---|---|
| Intake and reads | SQL acceptance, 202 with status URL, operation lookup and hospital-scoped query filters | Request deduplication, pagination and tenant authorization |
| Persistence | EF Core mappings, transactional outbox, version-guarded upsert | Schema migrations and outbox retention |
| Messaging | Polling relay, session worker, explicit settlement and terminal-operation guard | Failure injection and replay verification, relay ownership for multiple replicas, dead-letter monitoring and reconciliation |
| Deployment | Single API process with conditional hosted services, LocalDB and recorded Service Bus smoke run | Independent worker deployment, shared SQL hosting choice and compatibility across releases |
| Operations | HTTP liveness and logs for relay, delivery and outcomes | Dependency readiness, queue age and latency telemetry, load percentiles and production SLO evidence |

See the [interview guide](interview-guide.md) for practice and [requirements](requirements.md) for production targets.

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
    P-->>A: 201 Created or 200 OK (DTO), or 503 if SQL is down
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
