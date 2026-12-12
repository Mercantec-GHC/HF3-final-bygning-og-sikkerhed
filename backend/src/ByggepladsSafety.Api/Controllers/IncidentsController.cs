using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Hubs;
using ByggepladsSafety.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace ByggepladsSafety.Api.Controllers;

[ApiController]
[Route("api/incidents")]
public sealed class IncidentsController : ControllerBase
{
    private static readonly string[] AllowedAckSources = ["PHONE_PWA", "DASHBOARD", "ARDUINO_BUTTON", "AUTO_CLEAR"];
    private readonly AppDbContext db;
    private readonly IHubContext<SafetyHub> hubContext;

    public IncidentsController(AppDbContext db, IHubContext<SafetyHub> hubContext)
    {
        this.db = db;
        this.hubContext = hubContext;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<IncidentListItem>>> GetIncidents(
        [FromQuery] bool activeOnly = false,
        CancellationToken cancellationToken = default)
    {
        var query = db.Incidents.AsNoTracking();
        if (activeOnly)
        {
            query = query.Where(incident => incident.Status != "ACKNOWLEDGED");
        }

        var rows = await query
            .OrderByDescending(incident => incident.CreatedAt)
            .Take(100)
            .Select(incident => new
            {
                incident.Id,
                incident.EventType,
                incident.DeviceId,
                incident.BleUuid,
                WorkerName = incident.Worker != null ? incident.Worker.FullName : null,
                incident.Status,
                incident.CreatedAt,
                incident.AcknowledgedAt,
                incident.ReactionTimeSeconds,
                incident.AckSource
            })
            .ToListAsync(cancellationToken);

        var incidents = rows
            .Select(item => new IncidentListItem(
                item.Id,
                item.EventType,
                item.DeviceId,
                item.BleUuid,
                HelmetCatalog.GetDisplayName(item.BleUuid),
                item.WorkerName,
                item.Status,
                item.CreatedAt,
                item.AcknowledgedAt,
                item.ReactionTimeSeconds,
                item.AckSource))
            .ToList();

        return Ok(incidents);
    }

    [Authorize(Policy = "Operator")]
    [HttpGet("security")]
    public async Task<ActionResult<IReadOnlyList<IncidentListItem>>> GetSecurityAudit(
        CancellationToken cancellationToken = default)
    {
        var securityEventTypes = new[]
        {
            "SECURITY_SPOOF",
            "SECURITY_TAMPER",
            "SECURITY_HMAC_REJECTED",
            "STRONG_WIND",
            "HIGH_TEMP",
            "EMERGENCY"
        };

        var rows = await db.Incidents.AsNoTracking()
            .Where(incident => securityEventTypes.Contains(incident.EventType))
            .OrderByDescending(incident => incident.CreatedAt)
            .Take(100)
            .Select(incident => new
            {
                incident.Id,
                incident.EventType,
                incident.DeviceId,
                incident.BleUuid,
                WorkerName = incident.Worker != null ? incident.Worker.FullName : null,
                incident.Status,
                incident.CreatedAt,
                incident.AcknowledgedAt,
                incident.ReactionTimeSeconds,
                incident.AckSource
            })
            .ToListAsync(cancellationToken);

        var incidents = rows
            .Select(item => new IncidentListItem(
                item.Id,
                item.EventType,
                item.DeviceId,
                item.BleUuid,
                HelmetCatalog.GetDisplayName(item.BleUuid),
                item.WorkerName,
                item.Status,
                item.CreatedAt,
                item.AcknowledgedAt,
                item.ReactionTimeSeconds,
                item.AckSource))
            .ToList();

        return Ok(incidents);
    }

    [Authorize(Policy = "WorkerOrOperator")]
    [HttpPost("{id:guid}/ack")]
    public async Task<ActionResult<IncidentAckResult>> Acknowledge(
        Guid id,
        [FromBody] AcknowledgeIncidentRequest request,
        CancellationToken cancellationToken = default)
    {
        var ackSource = request.AckSource?.Trim().ToUpperInvariant();
        if (ackSource is null || !AllowedAckSources.Contains(ackSource, StringComparer.Ordinal))
        {
            return BadRequest(new { message = "ackSource must be PHONE_PWA, DASHBOARD, or ARDUINO_BUTTON." });
        }

        var incident = await db.Incidents.SingleOrDefaultAsync(
            item => item.Id == id,
            cancellationToken);
        if (incident is null)
        {
            return NotFound();
        }

        if (!string.Equals(incident.Status, "ACKNOWLEDGED", StringComparison.OrdinalIgnoreCase))
        {
            var acknowledgedAt = DateTimeOffset.UtcNow;
            incident.Status = "ACKNOWLEDGED";
            incident.AcknowledgedAt = acknowledgedAt;
            incident.ReactionTimeSeconds = Math.Max(
                0,
                (int)(acknowledgedAt - incident.CreatedAt).TotalSeconds);
            incident.AckSource = ackSource;

            var deviceState = await db.DeviceStates.SingleOrDefaultAsync(
                state => state.DeviceId == incident.DeviceId,
                cancellationToken);
            if (deviceState is not null)
            {
                deviceState.AlarmActive = false;
                deviceState.PendingCommand = "CLEAR_ALARM";
            }

            await db.SaveChangesAsync(cancellationToken);

            await hubContext.Clients.Group(SafetyHub.SafetyGroup).SendAsync(
                "ClearAlarm",
                new AlarmClearedNotification(incident.Id, ackSource, acknowledgedAt, incident.BleUuid),
                cancellationToken);
        }

        return Ok(new IncidentAckResult(
            incident.Id,
            incident.Status,
            incident.AcknowledgedAt,
            incident.ReactionTimeSeconds,
            incident.AckSource));
    }
}

public sealed record AcknowledgeIncidentRequest(string? AckSource);

public sealed record IncidentAckResult(
    Guid Id,
    string Status,
    DateTimeOffset? AcknowledgedAt,
    int? ReactionTimeSeconds,
    string? AckSource);

public sealed record IncidentListItem(
    Guid Id,
    string EventType,
    string DeviceId,
    string? BleUuid,
    string HelmetName,
    string? WorkerName,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? AcknowledgedAt,
    int? ReactionTimeSeconds,
    string? AckSource);
