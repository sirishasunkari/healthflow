# HealthFlow

A local-first learning project: a centralized healthcare data processing platform that receives synthetic patient records from multiple hospitals. It is built one milestone at a time to practise senior, staff and principal system design.

**Synthetic data only. Never use real patient information.**

Requirements (functional, non-functional, estimates): [docs/requirements.md](docs/requirements.md). Architecture, request flows and file map: [docs/architecture.md](docs/architecture.md).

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
| `HealthFlow.Api\Data\` | EF Core entity and `DbContext` (database `HealthFlowLearning` on LocalDB, created at startup) |
| `HealthFlow.Api\Contracts\` | Request/response DTOs |
| `HealthFlow.Web\` | React 18 + TypeScript UI served by Vite on `http://localhost:5173` |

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

Open `http://localhost:5173`. Use **Check backend connectivity**, or fill the patient form and click **Save (PUT)** / **Load (GET)**. `HealthFlow.Api\HealthFlow.Api.http` has the same requests for use without the UI.

The UI calls `/api/...` on its own origin. The Vite dev server proxies `/api/*` to the API on port 5080, so the browser never makes a cross-origin call and no CORS configuration is needed in development.

## API

| Method and path | Result |
|---|---|
| `GET /api/health` | 200 |
| `PUT /api/hospitals/{hospitalId}/patients/{patientId}` | 201 created, 200 updated, 400 invalid, 409 concurrent create, 503 database unavailable |
| `GET /api/hospitals/{hospitalId}/patients/{patientId}` | 200, 404, 503 |

## Milestone history

| # | Milestone | Status |
|---|---|---|
| 0 | Frontend-to-API connectivity (`GET /api/health`) | Done |
| 1 | Synchronous UI → API → EF Core → SQL vertical slice for patient records | Done |
