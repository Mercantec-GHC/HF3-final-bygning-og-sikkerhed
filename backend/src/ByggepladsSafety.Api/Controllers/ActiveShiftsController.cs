using ByggepladsSafety.Api.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ByggepladsSafety.Api.Controllers;

[ApiController]
[Route("api/shifts")]
public sealed class ActiveShiftsController : ControllerBase
{
    private readonly AppDbContext db;

    public ActiveShiftsController(AppDbContext db)
    {
        this.db = db;
    }

    [Authorize(Policy = "Operator")]
    [HttpGet("active")]
    public async Task<ActionResult<IReadOnlyList<ActiveShiftResponse>>> GetActiveShifts(
        CancellationToken cancellationToken)
    {
        var activeShifts = await db.Shifts
            .AsNoTracking()
            .Where(shift => shift.CheckOutTime == null)
            .OrderBy(shift => shift.Worker.FullName)
            .Select(shift => new ActiveShiftResponse(
                shift.Id,
                shift.Worker.FullName,
                shift.Worker.BleBeaconUuid,
                shift.BeaconId ?? shift.Worker.BeaconId ?? shift.Worker.BleBeaconUuid,
                shift.CheckInTime,
                true))
            .ToListAsync(cancellationToken);

        return Ok(activeShifts);
    }
}

public sealed record ActiveShiftResponse(
    Guid ShiftId,
    string FullName,
    string BleBeaconUuid,
    string? BeaconId,
    DateTimeOffset CheckInTime,
    bool IsActive);
