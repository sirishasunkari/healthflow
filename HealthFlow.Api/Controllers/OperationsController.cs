using HealthFlow.Api.Contracts;
using HealthFlow.Api.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HealthFlow.Api.Controllers;

/// <summary>
/// The hospital's "ticket check": status of one submitted update.
/// </summary>
[ApiController]
[Route("api/operations/{operationId:guid}")]
public class OperationsController(HealthFlowDbContext db) : ControllerBase
{
    /// <summary>
    /// GET: 200 with Pending / Succeeded / Failed (+ errors), or 404 when the id is unknown.
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<OperationResponse>> Get(Guid operationId, CancellationToken cancellationToken)
    {
        var operation = await db.Operations
            .AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == operationId, cancellationToken);

        return operation is null ? NotFound() : OperationResponse.From(operation);
    }
}
