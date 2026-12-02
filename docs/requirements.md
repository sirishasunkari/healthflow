# HealthFlow requirements

Every requirement names its target, where it is enforced and how it is proven. **Proven** means measured locally (see [progress](#status)); **Planned** means designed, not built yet. Targets are illustrative design targets, not production measurements.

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
| `PUT /api/hospitals/{hospitalId}/patients/{patientId}` | 201 created, 200 updated, 400 invalid, 409 concurrent create, 503 database unavailable | Proven (M1, synchronous) |
| `GET /api/hospitals/{hospitalId}/patients/{patientId}` | 200, 404, 503 | Proven (M1) |
| `GET /api/hospitals/{hospitalId}/patients` | 200 with array (empty when none) | Built (M1) |
| `PUT` returns `202 Accepted` + operation ID | Fast ack, async processing | Planned (M2) |
| `GET /api/operations/{operationId}` | Pending / succeeded / failed + reasons | Planned (M2) |

### Data

| Entity | Key | Notes |
|---|---|---|
| PatientRecord | (HospitalId, HospitalPatientId), unique | Current version of one hospital's record |
| Submission / Operation | OperationId | Status of one submitted update (M2) |
| Hospital | HospitalId | Tenant; owns its records (M5) |
| AuditEvent | Id | Who read or changed what, when (M5) |

### Business rules

- A hospital's record is identified only by hospital ID + hospital patient ID; records are never merged by name.
- An accepted record is never lost.
- An older update never overwrites a newer one for the same patient.
- A hospital sees only its own records.

### Edge cases

- Two requests create the same new patient at the same time → one row, the other gets 409 or 200.
- The same update is sent twice → same result (idempotent PUT).
- Updates for one patient arrive out of order → newest wins (M3–4).
- The database is down → 503, retry later; with M2 the queue keeps accepting.

### Out of scope (v1)

Linking the same person across hospitals (master patient index), analytics, bulk export, partial updates (PATCH).

### Acceptance criteria (M1)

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
| Ack latency | p99 < 200 ms | M1: synchronous save; M2: validate, enqueue, return 202 | Load test p99 | M1 baseline; Planned (M2) |
| Freshness | Readable within 60 s | Worker pool sized by queue length (autoscale) | Queue age stays < 60 s at peak | Planned (M2) |
| Read latency | p99 < 100 ms | Read by indexed key; replica or cache if needed | Load test p99 | Planned measurement |
| Throughput | ~350 writes/s, ~1,750 reads/s peak | Scale-out API and workers; queue absorbs bursts | Load test | Planned |
| Durability | Accepted record never lost | M1: SQL transaction; M2: ack only after durable enqueue; DLQ | Kill worker mid-processing → redelivered | Partly proven (M1 restart test) |
| Consistency | Per-patient ordering; no stale overwrite; eventual reads within 60 s | Unique key (M1); session/partition by patient + version check (M3–4) | Race test; out-of-order test | Unique key proven (race 5×) |
| Idempotency | Same submission twice = one effect | PUT upsert (M1); idempotent consumer (M3) | Replay test | PUT proven |
| Concurrency | No duplicate patient rows | Unique index (HospitalId, HospitalPatientId) | 2 concurrent PUTs × 5 → always 1 row | Proven (M1) |
| Availability | 99.9% intake | Multiple instances, zones; queue decouples intake from processing | Stop DB → intake still accepts (M2) | Planned |
| Reliability | Degrade, do not crash | 503 ProblemDetails on SQL failure (M1); retries + backoff, DLQ (M3) | DB offline test | 503 proven (M1) |
| Disaster recovery | RPO ≤ 5 min, RTO ≤ 1 h (design target) | Azure SQL geo-replication, Service Bus geo-DR | Design only | Planned (M6) |
| Authentication | Every caller authenticated | Entra ID: client credentials (hospitals), OIDC (users) | No token → 401 | Planned (M5) |
| Authorization | Hospital sees only its own data; apps by role/consent | Token claims + row filter by hospital | Other hospital's data → 403 | Planned (M5) |
| Data protection | TLS, encryption at rest, no secrets in git | Managed Identity, Key Vault | Secret scan | No secrets in git (M1); rest Planned |
| Privacy | Synthetic data only; no PII in logs; audit every read | Logging policy, AuditEvent | Log check | Synthetic data (M1); rest Planned |
| Observability | Trace one request end to end; alert on SLOs | OpenTelemetry → Application Insights | Follow one trace | Planned (M5) |
| Deployability | Repeatable, no manual steps | EF migrations, IaC | Deploy from scratch | Planned (M6) |
| Cost | Smallest tiers, scale to zero where possible | Container Apps / Functions consumption | Cost estimate | Planned (M6) |

## Priorities

1. Durability and security (losing or leaking health data is the worst outcome).
2. Correctness: ordering, no stale overwrite, tenant isolation.
3. Latency and freshness.
4. Cost.

## Status

Milestone results are recorded in the project's progress notes and summarized in the [README](../README.md#milestone-history). Architecture: [architecture.md](architecture.md).
