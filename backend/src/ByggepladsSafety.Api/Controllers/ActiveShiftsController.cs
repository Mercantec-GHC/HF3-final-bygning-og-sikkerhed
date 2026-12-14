using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Services;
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
        [FromQuery] bool includeRecentEnded = true,
        CancellationToken cancellationToken = default)
    {
        var cutoff = DateTimeOffset.UtcNow.AddHours(-12);
        var shifts = await db.Shifts
            .AsNoTracking()
            .Include(shift => shift.Worker)
            .Where(shift => shift.CheckOutTime == null || (includeRecentEnded && shift.CheckInTime >= cutoff))
            .OrderByDescending(shift => shift.CheckOutTime == null)
            .ThenByDescending(shift => shift.CheckInTime)
            .Take(30)
            .Select(shift => new
            {
                shift.Id,
                shift.Worker.FullName,
                shift.Worker.BleBeaconUuid,
                shift.CheckInTime,
                shift.CheckOutTime,
                BreachCount = db.Incidents.Count(incident =>
                    incident.WorkerId == shift.WorkerId
                    && incident.EventType == "CRANE_RADAR"
                    && incident.CreatedAt >= shift.CheckInTime
                    && (shift.CheckOutTime == null || incident.CreatedAt <= shift.CheckOutTime))
            })
            .ToListAsync(cancellationToken);

        var response = shifts
            .Select(shift => new ActiveShiftResponse(
                shift.Id,
                shift.FullName,
                HelmetCatalog.GetDisplayName(shift.BleBeaconUuid),
                shift.BleBeaconUuid,
                shift.CheckInTime,
                shift.CheckOutTime,
                shift.BreachCount,
                shift.CheckOutTime == null))
            .ToList();

        return Ok(response);
    }
}

public sealed record ActiveShiftResponse(
    Guid ShiftId,
    string FullName,
    string HelmetName,
    string BleBeaconUuid,
    DateTimeOffset CheckInTime,
    DateTimeOffset? CheckOutTime,
    int BreachCount,
    bool IsActive);
