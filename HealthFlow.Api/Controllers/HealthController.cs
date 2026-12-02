using Microsoft.AspNetCore.Mvc;

namespace HealthFlow.Api.Controllers;

/// <summary>
/// Lets the UI (and a person with curl) confirm the API process is up and reachable.
/// </summary>
[ApiController]
[Route("api/health")]
public class HealthController : ControllerBase
{
    /// <summary>
    /// GET /api/health. Returns the application name, status and current UTC time.
    /// </summary>
    [HttpGet]
    public ActionResult<HealthResponse> Get()
    {
        var response = new HealthResponse("HealthFlow.Api", "Healthy", DateTime.UtcNow);
        return Ok(response);
    }
}

/// <summary>
/// JSON body returned by GET /api/health.
/// </summary>
public record HealthResponse(string Application, string Status, DateTime TimestampUtc);
