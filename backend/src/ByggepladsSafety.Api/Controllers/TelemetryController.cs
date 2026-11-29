using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Models;
using ByggepladsSafety.Api.Hubs;
using ByggepladsSafety.Api.Services;
using Microsoft.AspNetCore.SignalR;

namespace ByggepladsSafety.Api.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class TelemetryController : ControllerBase
    {
        private readonly IHubContext<SafetyHub> hubContext;
        private readonly AppDbContext db;
        private readonly WebPushNotificationService webPushNotificationService;

        public TelemetryController(
            IHubContext<SafetyHub> hubContext,
            AppDbContext db,
            WebPushNotificationService webPushNotificationService)
        {
            this.hubContext = hubContext;
            this.db = db;
            this.webPushNotificationService = webPushNotificationService;
        }

        [HttpPost("event")]
        public async Task<IActionResult> HandleEvent(
            ArduinoResponse response,
            [FromHeader(Name = "X-Device-Id")] string? headerDeviceId,
            CancellationToken cancellationToken)
        {
            response.DeviceId = string.IsNullOrWhiteSpace(headerDeviceId)
                ? response.DeviceId.Trim()
                : headerDeviceId.Trim();
            if (string.IsNullOrWhiteSpace(response.DeviceId))
            {
                return BadRequest(new { message = "X-Device-Id header is required." });
            }

            if (string.Equals(response.EventType, "LOCAL_ACK", StringComparison.OrdinalIgnoreCase))
            {
                var now = DateTimeOffset.UtcNow;
                var incident = await db.Incidents
                    .Where(item => item.DeviceId == response.DeviceId && item.Status != "ACKNOWLEDGED")
                    .OrderByDescending(item => item.CreatedAt)
                    .FirstOrDefaultAsync(cancellationToken);

                if (incident is not null)
                {
                    incident.Status = "ACKNOWLEDGED";
                    incident.AcknowledgedAt = now;
                    incident.ReactionTimeSeconds = Math.Max(0, (int)(now - incident.CreatedAt).TotalSeconds);
                    incident.AckSource = "LOCAL_ACK";
                }

                var deviceState = await db.DeviceStates.SingleOrDefaultAsync(
                    state => state.DeviceId == response.DeviceId,
                    cancellationToken);
                if (deviceState is not null)
                {
                    deviceState.AlarmActive = false;
                    deviceState.PendingCommand = "CLEAR_ALARM";
                    deviceState.LastSeenAt = now;
                    deviceState.IsOnline = true;
                }

                await db.SaveChangesAsync(cancellationToken);
                await hubContext.Clients.Group(SafetyHub.SafetyGroup).SendAsync(
                    "ClearAlarm",
                    new AlarmClearedNotification(incident?.Id, "LOCAL_ACK", now),
                    cancellationToken);
            }
            else if (IsAlarmEvent(response.EventType))
            {
                var now = DateTimeOffset.UtcNow;
                var incident = new Incident
                {
                    Id = Guid.NewGuid(),
                    DeviceId = response.DeviceId,
                    BleUuid = response.BleUuid,
                    EventType = response.EventType,
                    RssiValue = response.Rssi,
                    Temperature = response.Temperature,
                    Humidity = response.Humidity,
                    Status = "DETECTED",
                    CreatedAt = now
                };

                db.Incidents.Add(incident);
                var deviceState = await db.DeviceStates.SingleOrDefaultAsync(
                    state => state.DeviceId == response.DeviceId,
                    cancellationToken);
                if (deviceState is null)
                {
                    deviceState = new DeviceState { DeviceId = response.DeviceId };
                    db.DeviceStates.Add(deviceState);
                }

                deviceState.AlarmActive = true;
                deviceState.PendingCommand = "NONE";
                deviceState.ZoneState = string.IsNullOrWhiteSpace(response.ZoneState)
                    ? "ACTIVE"
                    : response.ZoneState;
                deviceState.LastTemperature = response.Temperature;
                deviceState.LastHumidity = response.Humidity;
                deviceState.LastSeenAt = now;
                deviceState.IsOnline = true;
                await db.SaveChangesAsync(cancellationToken);

                await hubContext.Clients.Group(SafetyHub.SafetyGroup).SendAsync(
                    "TriggerAlarm",
                    new AlarmNotification(
                        incident.Id,
                        response.EventType,
                        response.DeviceId,
                        response.BleUuid,
                        response.Rssi,
                        response.Temperature,
                        response.Humidity,
                        DateTimeOffset.UtcNow),
                    cancellationToken);

                await webPushNotificationService.SendAlarmAsync(
                    new AlarmNotification(
                        incident.Id,
                        response.EventType,
                        response.DeviceId,
                        response.BleUuid,
                        response.Rssi,
                        response.Temperature,
                        response.Humidity,
                        incident.CreatedAt),
                    cancellationToken);
            }

            return Ok(response.EventType);
        }

        private static bool IsAlarmEvent(string eventType)
        {
            return eventType.Equals("CRANE_RADAR", StringComparison.OrdinalIgnoreCase)
                || eventType.Equals("SECURITY_TAMPER", StringComparison.OrdinalIgnoreCase)
                || eventType.Equals("HIGH_TEMP", StringComparison.OrdinalIgnoreCase);
        }
    }
}
