using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Hubs;
using ByggepladsSafety.Api.Models;
using ByggepladsSafety.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;

namespace ByggepladsSafety.Api.Controllers;

[ApiController]
[Route("api/alerts")]
public sealed class AlertsController : ControllerBase
{
    private const string EmergencyDeviceId = "DASHBOARD-EMERGENCY";
    private readonly AppDbContext db;
    private readonly IHubContext<SafetyHub> hubContext;
    private readonly WebPushNotificationService webPushNotificationService;

    public AlertsController(
        AppDbContext db,
        IHubContext<SafetyHub> hubContext,
        WebPushNotificationService webPushNotificationService)
    {
        this.db = db;
        this.hubContext = hubContext;
        this.webPushNotificationService = webPushNotificationService;
    }

    [Authorize(Policy = "Operator")]
    [HttpPost("broadcast")]
    public async Task<ActionResult<GlobalEmergencyResponse>> BroadcastEmergency(
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var incident = new Incident
        {
            Id = Guid.NewGuid(),
            DeviceId = EmergencyDeviceId,
            EventType = "EMERGENCY",
            Status = "DETECTED",
            CreatedAt = now
        };
        db.Incidents.Add(incident);
        await db.SaveChangesAsync(cancellationToken);

        var notification = new AlarmNotification(
            incident.Id,
            incident.EventType,
            incident.DeviceId,
            null,
            null,
            null,
            null,
            incident.CreatedAt);
        await hubContext.Clients.Group(SafetyHub.SafetyGroup).SendAsync(
            "TriggerAlarm",
            notification,
            cancellationToken);
        await webPushNotificationService.SendAlarmAsync(notification, cancellationToken);

        return Ok(new GlobalEmergencyResponse(incident.Id, incident.CreatedAt, incident.Status));
    }
}

public sealed record GlobalEmergencyResponse(Guid IncidentId, DateTimeOffset CreatedAt, string Status);
