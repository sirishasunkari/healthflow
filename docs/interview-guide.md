# HealthFlow interview guide

Read the [architecture and code map](architecture.md) once, then redraw it from memory. Use the [requirements and estimates](requirements.md) to practice making and defending assumptions.

## A 60-second opening

“HealthFlow accepts synthetic records from multiple hospitals. We identify a source record by hospital and hospital-local patient ID. Intake validates the request and commits a Pending operation and durable outbox row in one SQL transaction, then returns 202 and a status URL. The relay publishes to a Service Bus session keyed by patient. The worker commits the record and final operation status together, then completes the delivery. Reads query the last committed patient version. The API, relay and worker currently share a backend process and SQL database.”

## A 45–60 minute whiteboard run

| Time | Practice |
|---|---|
| 0–7 min | Clarify actors, hospital-local identity, full replacement and source versions, freshness, peak rate, permitted reads and tenant boundaries. Scope out cross-hospital matching and analytics. Agree which targets matter most. |
| 7–14 min | Sketch PatientRecord, Operation and OutboxMessage. Define PUT with 202 and Location, GET status, GET one patient and list. Explain what the caller does after a timeout. |
| 14–24 min | Draw UI/client, intake/read API, SQL, relay, broker and worker. Trace the submission, status and read paths. Mark both SQL transaction boundaries and the broker completion point. |
| 24–38 min | Walk through publish-before-mark and commit-before-complete. Explain at-least-once delivery, operation replay, stale versions, DLQ and Pending reconciliation. |
| 38–50 min | Revisit scale, auth and operations. At 350 writes/s and up to 30 s mean processing time, about 10,500 jobs may be in service at that arrival rate. The eight local session slots are a demo configuration. Discuss queue age, hot sessions, worker and SQL capacity, overload and cross-tenant access. |
| 50–60 min | Defend the current deployment and describe what evidence would trigger a worker split. Close with the largest remaining risk and a test or metric. In a 45-minute round, shorten earlier stages and keep time for deep dives. |

## Be ready for these follow-ups

- **Why SQL and an outbox?** One commit makes the acceptance ticket and publish intent durable together. A SQL queue is an option at small scale; Service Bus adds broker-managed buffering, sessions and delivery handling. The relay introduces polling and can repeat sends.
- **What does a session guarantee?** One callback at a time for that patient in this worker configuration and broker enqueue order within the session. Source versions independently prevent stale overwrites. A hot patient remains serialized even with more workers.
- **Is PUT idempotent?** Each retry creates a new operation. A terminal status guards delivery replay for the same operation ID. A source version guard protects the record from older or equal updates. Stable request identifiers and duplicate-submission semantics need design.
- **What if SQL or the broker is down?** SQL failure blocks durable intake; broker failure can delay publishing while intake continues on healthy SQL. After delivery exhaustion, explain how a production design would alert on the DLQ, reconcile Pending operations and handle safe replay.
- **What if callers can read across hospitals?** Bind hospital scope to authenticated caller claims and enforce it on record, list and operation routes. Specify audit events, safe logging, retention and tests for access across hospital boundaries.
- **Why split the worker?** Look for sustained queue age, API resource contention or a separate release/ownership need. Independent scaling can justify a worker deployment. Shared SQL introduces coupling, so address transaction ownership and migration before considering service-owned data.

## Evidence and readiness checks

- [ ] Restate requirements and assumptions aloud, then draw the HLD and three paths without notes.
- [ ] Follow the source from `App.tsx` through `PatientsController`, `OutboxRelay`, `PatientSubmissionWorker` and `PatientProcessor`. Explain each class's inputs, dependencies and output.
- [ ] Rehearse an outage and a duplicate, including what the client sees and where to look for proof. Propose outbox age, queue age, DLQ depth and operation completion latency as signals.
- [ ] Run one scored mock with a changed constraint and transfer the design to another problem, such as report generation or order fulfilment.
- [ ] Practice separate rounds for DSA, C#/.NET and behavioral stories, including a decision, failure and cross-team trade-off.

The recorded M2 smoke run supports the demo story (approx. 12 ms ack, 6 s completion, stale version and validation cases). Load percentiles, end-to-end failure drills, tenant security and production capacity remain open. Rehearse and record those results before citing them as evidence.
