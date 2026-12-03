import { useState } from "react";

const REQUEST_TIMEOUT_MS = 5000;

type ApiResult = { status: number; body: unknown };

/**
 * Calls the API with a timeout, returning the status and parsed JSON body.
 * Relative URLs (/api/...) go to the Vite dev server on 5173, which proxies them to the API on 5080.
 */
async function callApi(url: string, init?: RequestInit): Promise<ApiResult> {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), REQUEST_TIMEOUT_MS);
  try {
    const response = await fetch(url, { ...init, signal: controller.signal });
    const text = await response.text();
    return { status: response.status, body: text ? JSON.parse(text) : null };
  } catch (err) {
    if (err instanceof DOMException && err.name === "AbortError") {
      throw new Error(`No response within ${REQUEST_TIMEOUT_MS / 1000} seconds.`);
    }
    throw err instanceof Error ? err : new Error("Unknown error calling the backend.");
  } finally {
    clearTimeout(timer);
  }
}

/**
 * Single page: backend health check plus save (PUT), load (GET) and list of synthetic patient records.
 * Each useState value is screen state; changing it re-renders the page.
 */
export default function App() {
  const [hospitalId, setHospitalId] = useState("H1");
  const [patientId, setPatientId] = useState("P1");
  const [firstName, setFirstName] = useState("Test");
  const [lastName, setLastName] = useState("Patient");
  const [dateOfBirth, setDateOfBirth] = useState("1990-01-15");
  const [version, setVersion] = useState("1");
  const [operationId, setOperationId] = useState("");
  const [loading, setLoading] = useState(false);
  const [result, setResult] = useState<ApiResult | null>(null);
  const [error, setError] = useState<string | null>(null);

  // These URLs must match the [Route]/[HttpGet] templates in PatientsController.cs.
  const patientUrl = `/api/hospitals/${encodeURIComponent(hospitalId)}/patients/${encodeURIComponent(patientId)}`;
  const listUrl = `/api/hospitals/${encodeURIComponent(hospitalId)}/patients`;

  async function run(url: string, init?: RequestInit) {
    setLoading(true);
    setResult(null);
    setError(null);
    try {
      const apiResult = await callApi(url, init);
      setResult(apiResult);
      // PUT returns 202 with the operation ("ticket"); keep its id for "Check status".
      const body = apiResult.body as { operationId?: string } | null;
      if (apiResult.status === 202 && body?.operationId) {
        setOperationId(body.operationId);
      }
    } catch (err) {
      setError((err as Error).message);
    } finally {
      setLoading(false);
    }
  }

  const savePatient = () =>
    // The body keys must match UpsertPatientRequest (case-insensitive binding).
    run(patientUrl, {
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ version: Number(version), firstName, lastName, dateOfBirth }),
    });

  const field = (label: string, value: string, set: (v: string) => void, type = "text") => (
    <label style={{ display: "block", marginBottom: 8 }}>
      {label}{" "}
      <input type={type} value={value} onChange={(e) => set(e.target.value)} />
    </label>
  );

  return (
    <main style={{ fontFamily: "sans-serif", maxWidth: 600, margin: "40px auto" }}>
      <h1>HealthFlow</h1>
      <p style={{ color: "#555" }}>Synthetic data only.</p>

      <button onClick={() => run("/api/health")} disabled={loading}>
        Check backend connectivity
      </button>

      <h2>Patient record</h2>
      {field("Hospital ID", hospitalId, setHospitalId)}
      {field("Hospital patient ID", patientId, setPatientId)}
      {field("First name", firstName, setFirstName)}
      {field("Last name", lastName, setLastName)}
      {field("Date of birth", dateOfBirth, setDateOfBirth, "date")}
      {field("Version (higher = newer)", version, setVersion, "number")}

      <button onClick={savePatient} disabled={loading}>Save (PUT)</button>{" "}
      <button onClick={() => run(patientUrl)} disabled={loading}>Load (GET)</button>{" "}
      <button onClick={() => run(listUrl)} disabled={loading}>List hospital patients</button>

      <h2>Submission status</h2>
      {field("Operation ID", operationId, setOperationId)}
      <button onClick={() => run(`/api/operations/${encodeURIComponent(operationId)}`)} disabled={loading || !operationId}>
        Check status
      </button>

      {loading && <p>Working…</p>}

      {result && (
        <pre style={{ background: result.status < 400 ? "#eef7ee" : "#fdecec", padding: 12 }}>
          HTTP {result.status}
          {"\n"}
          {JSON.stringify(result.body, null, 2)}
        </pre>
      )}

      {error && <p style={{ color: "crimson" }}>Error: {error}</p>}
    </main>
  );
}
