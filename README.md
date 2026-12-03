# HealthFlow

A local-first learning project: a centralized healthcare data processing platform that receives synthetic patient records from multiple hospitals. It is built one milestone at a time to practise senior, staff and principal system design.

**Synthetic data only. Never use real patient information.**

Requirements (functional, non-functional, estimates): [docs/requirements.md](docs/requirements.md). Architecture, request flows and class map: [docs/architecture.md](docs/architecture.md). Whiteboard and revision practice: [docs/interview-guide.md](docs/interview-guide.md).

## Prerequisites

| Tool | Version used |
|---|---|
| .NET SDK | 8.0.428 (pinned in `global.json`) |
| Node.js / npm | 26.13.0 / 11.20.0 |
| Git | 2.56.1 |
| SQL Server LocalDB | `(localdb)\MSSQLLocalDB` (installed with Visual Studio / SQL Server Express) |

If `registry.npmjs.org` is not reachable from your machine, put a local, git-ignored `HealthFlow.Web\.npmrc` with a reachable `registry=` mirror.

## Project structure

| Path | Purpose |
|---|---|
| `HealthFlow.sln` | Solution for the .NET projects |
| `global.json` | Pins the .NET 8 SDK |
| `HealthFlow.Api\` | ASP.NET Core .NET 8 Web API (controllers, EF Core) on `http://localhost:5080` |
| `HealthFlow.Api\Data\` | EF Core entities (`PatientRecord`, `Operation`, `OutboxMessage`) and `DbContext` (database `HealthFlowM2` on LocalDB, created at startup) |
| `HealthFlow.Api\Messaging\` | Outbox relay and Service Bus worker (background services in the API process) |
| `HealthFlow.Api\Processing\` | Slow processing: idempotency check, business rules, versioned upsert |
| `HealthFlow.Api\Contracts\` | Request/response DTOs |
| `HealthFlow.Web\` | React 18 + TypeScript UI served by Vite on `http://localhost:5173` |

## Azure Service Bus (for async processing)

Submissions are processed through a session-enabled Service Bus queue. Without it the API still accepts submissions (202), but they stay `Pending`.

1. For an approved cloud integration test, create a Service Bus namespace (Standard tier or higher, for sessions) and a queue `patient-submissions` with sessions enabled.
2. Give your Azure user the **Azure Service Bus Data Owner** role on the namespace (no keys are used).
3. Create a git-ignored `HealthFlow.Api\appsettings.Local.json`:

   ```json
   { "ServiceBus": { "FullyQualifiedNamespace": "<your-namespace>.servicebus.windows.net" } }
   ```

4. Sign in with `az login` in the terminal that starts the API (Development uses the Azure CLI credential).

### Lab cost controls

Run the UI, API and LocalDB locally. With no namespace configured you can practice intake, status and reads; new operations remain Pending. The current app uses Azure identity for Service Bus. A local Service Bus emulator needs Docker and an emulator-compatible client configuration, so treat it as a separate setup.

For a cloud session test, estimate spend first, use an approved personal subscription and dedicated resource group, and keep the namespace only for the test window. Standard is the lowest Azure Service Bus tier that supports sessions. Standard can charge while idle, and its base charge is assessed per subscription. Before cleanup, check for shared queues and required messages, save recreation settings and preserve any required data. Obtain explicit approval for deletion, then verify the namespace is gone and review actual charges after billing data refreshes. See [message sessions](https://learn.microsoft.com/en-us/azure/service-bus-messaging/message-sessions) and [Service Bus billing](https://learn.microsoft.com/en-us/azure/service-bus-messaging/service-bus-pricing-billing).

## Run

Terminal 1 (API):

```powershell
dotnet run --project HealthFlow.Api --launch-profile http
```

Terminal 2 (UI, first time run `npm ci`):

```powershell
cd HealthFlow.Web
npm run dev
```

Open `http://localhost:5173`. Use **Check backend connectivity**, or fill the patient form, click **Save (PUT)** (202 + operation id), then **Check status** until `Succeeded`, then **Load (GET)**. `HealthFlow.Api\HealthFlow.Api.http` has the same requests for use without the UI.

The UI calls `/api/...` on its own origin. The Vite dev server proxies `/api/*` to the API on port 5080, so the browser never makes a cross-origin call and no CORS configuration is needed in development.

## API

| Method and path | Result |
|---|---|
| `GET /api/health` | 200 |
| `PUT /api/hospitals/{hospitalId}/patients/{patientId}` | 202 accepted + operation id, 400 invalid, 503 database unavailable |
| `GET /api/operations/{operationId}` | 200 Pending / Succeeded / Failed (+ errors), 404 |
| `GET /api/hospitals/{hospitalId}/patients/{patientId}` | 200, 404, 503 |
| `GET /api/hospitals/{hospitalId}/patients` | 200 with an unpaginated array, 503 |

## Milestone history

| # | Milestone | Status |
|---|---|---|
| 0 | Frontend-to-API connectivity (`GET /api/health`) | Done |
| 1 | Synchronous UI → API → EF Core → SQL vertical slice for patient records | Done |
| 2 | Async processing: 202 + operation status, transactional outbox, relay, Service Bus sessions, idempotent worker, version check | Done (verified end to end against Azure Service Bus) |
