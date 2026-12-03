# HealthFlow requirements

Every requirement names its target, where it is enforced and how it is proven. **Verified** refers to a recorded check in the stated environment (see [status](#status)); **planned** items still require implementation or evidence. Targets are illustrative design targets, not production measurements.

## Problem

A central platform receives patient records from many hospitals, validates and processes them, supports registration and updates, and lets authorized applications read permitted data.

## Functional requirements

### Actors

| Actor | Role |
|---|---|
| Hospital system (EHR / integration engine) | Sends records, machine to machine |
| Hospital admin / reconciliation job | Reads its own hospital's records |
| Downstream app (clinician app, lab, insurer) | Reads permitted records |

### Use cases (priority order)

1. **Submit** a patient record (register or update). Identity = hospital ID + hospital patient ID.
2. **Validate and process** each submission; reject invalid ones with reasons.
3. **Check status** of a submission (processing takes 5–30 s).
4. **Read** a patient's permitted record; **list** a hospital's own patients.

### API

| Endpoint | Result | Status |
|---|---|---|
| `PUT /api/hospitals/{hospitalId}/patients/{patientId}` | 202 + operation ID and Location after SQL commit; 400 invalid shape, 503 handled SQL failure | Implemented M2; recorded 202 smoke check |
| `GET /api/operations/{operationId}` | 200 with Pending / Succeeded / Failed and optional errors; 404 unknown GUID | Implemented M2; recorded success and business failure |
| `GET /api/hospitals/{hospitalId}/patients/{patientId}` | Latest committed version: 200, 404, 503 | Implemented; baseline M1 checks and M2 version check |
| `GET /api/hospitals/{hospitalId}/patients` | 200 with unpaginated array, 503 on handled SQL failure | Implemented; M1 compile verified |
| `GET /api/health` | 200 with API reachability response | Implemented; SQL and broker readiness are separate |

### Data

| Entity | Key | Notes |
|---|---|---|
| PatientRecord | (HospitalId, HospitalPatientId), unique | Current version of one hospital's record |
| Submission / Operation | OperationId | Status of one submitted update (M2) |
| OutboxMessage | Same GUID as Operation | Serialized submission, session ID, send marker (M2) |
| Hospital | HospitalId | Tenant; owns its records (M5) |
| AuditEvent | Id | Who read or changed what, when (M5) |

### Business rules

- A hospital's record is identified only by hospital ID + hospital patient ID; records are never merged by name.
- An accepted record is never lost.
- An older update never overwrites a newer one for the same patient.
- A hospital sees only its own records.

### Edge cases

- Concurrent intake requests get distinct operation IDs. SQL enforces one row per hospital/patient; the version guard protects the current state.
- Repeated broker delivery of an already-terminal operation skips processing. Repeated HTTP submission creates a new operation.
- A lower or equal version completes Succeeded without overwriting the record.
- SQL unavailable means intake cannot accept durably. If only the broker is unavailable, healthy SQL can retain new Pending work in the outbox.

### Out of scope (v1)

Linking the same person across hospitals (master patient index), analytics, bulk export, partial updates (PATCH).

### Acceptance criteria (M2)

- A valid submission returns 202 and a status URL after recording both intake rows.
- A processed valid submission becomes Succeeded and GET returns the committed version. Submit v3 then v2 and verify GET retains v3.
- A future birth date passes shape validation, then ends Failed with a reason.
- Rehearse relay and worker interruption, duplicate delivery, DLQ exhaustion and database outage. See [architecture](architecture.md#failure-behavior-and-proof) for current evidence.

### Historical acceptance criteria (M1)

- Given no record H1/P1, when PUT H1/P1, then 201 and the record is readable.
- Given H1/P1 exists, when PUT H1/P1 with new data, then 200 and GET returns the new data.
- Given a body without lastName, when PUT, then 400 listing the missing fields.
- Given the database is offline, when GET, then 503 ProblemDetails.

## Scale assumptions and estimates

Assumptions: 500 hospitals, 10M updates/day, 3× peak, reads 5× writes, ~5 KB per record.

| Estimate | Calculation | Result |
|---|---|---|
| Average writes | 10M / ~86,400 s | ~115/s |
| Peak writes | 115 × 3 | ~350/s |
| Peak reads | 350 × 5 | ~1,750/s |
| Ingested per day | 10M × 5 KB | ~50 GB/day (~18 TB/year if every version is kept) |
| In-flight processing at peak | 350/s × up to 30 s (Little's law) | ~10,000 records at once → worker pool must scale out |

Current-state storage depends on the number of distinct patients, not updates; history is a separate retention decision.

## Non-functional requirements

| Category | Target | Enforced by | Proven by | Status |
|---|---|---|---|---|
| Ack latency | p99 < 200 ms | Validate and commit the intake transaction, then return 202 | Load test p99 | M2 smoke ~12 ms; percentile pending |
| Freshness | Readable within 60 s | Relay and worker, scale on queue age when justified | Measure accepted-to-committed latency at peak | M2 smoke ~6 s; load evidence pending |
| Read latency | p99 < 100 ms | Read by indexed key; replica or cache if needed | Load test p99 | Planned measurement |
| Throughput | ~350 writes/s, ~1,750 reads/s peak | Scale-out API and workers; queue absorbs bursts | Load test | Planned |
| Durability | Accepted work is recoverable | Atomic operation/outbox commit; worker commits before settlement | Kill relay/worker at boundaries; reconcile DLQ | Implemented path; failure drills pending |
| Consistency | Per-patient ordering; no stale overwrite; eventual reads within 60 s | Sessions in broker order; SQL version guard | Confirm v3 then v2, replay and race tests | v3 retained in M2 smoke; broader validation pending |
| Idempotency | Replay produces one effect | Operation-state guard and source version check | Replay and ambiguous HTTP timeout tests | Consumer guard implemented; HTTP deduplication pending |
| Concurrency | One record per hospital/patient | Unique index, session worker and version guard | Concurrent writes, including first insert | M1 single-row race evidence; M2 concurrency drill pending |
| Availability | 99.9% intake | SQL is on the intake path; broker outage can accumulate outbox work | Separate SQL and broker outage tests | SLO proof pending |
| Reliability | Surface outages and recover queued work | HTTP 503 for handled SQL errors; relay retries, worker abandons on exception | Offline DB, relay recovery, DLQ and Pending reconciliation tests | M1 503 verified; M2 drills and DLQ handling pending |
| Disaster recovery | RPO ≤ 5 min, RTO ≤ 1 h (design target) | Azure SQL geo-replication, Service Bus geo-DR | Design only | Planned (M6) |
| Authentication | Every caller authenticated | Entra ID: client credentials (hospitals), OIDC (users) | No token → 401 | Planned (M5) |
| Authorization | Hospital sees only its own data; apps by role/consent | Token claims + row filter by hospital | Other hospital's data → 403 | Planned (M5) |
| Data protection | TLS, encryption at rest, no secrets in git | Managed Identity, Key Vault | Secret scan | No secrets in git (M1); rest Planned |
| Privacy | Synthetic data only; no PII in logs; audit every read | Logging policy, AuditEvent | Log check | Synthetic data (M1); rest Planned |
| Observability | Trace one request end to end; alert on SLOs | OpenTelemetry → Application Insights | Follow one trace | Planned (M5) |
| Deployability | Repeatable, no manual steps | EF migrations, IaC | Deploy from scratch | Planned (M6) |
| Cost | Minimize recurring lab spend | Local development and temporary Standard Service Bus only when cloud sessions need proving | Estimate before use and reconcile actual costs afterward | Lab policy documented in the README |

## Priorities

1. Durability and security (losing or leaking health data is the worst outcome).
2. Correctness: ordering, no stale overwrite, tenant isolation.
3. Latency and freshness.
4. Cost.

## Status

See the [README milestone history](../README.md#milestone-history), the [M2 implementation and smoke record](https://github.com/sirishasunkari/healthflow/commit/310e3eab4ae32dd1164eff6fe1d55b9b279b65de), and the [architecture and failure behaviors](architecture.md).
