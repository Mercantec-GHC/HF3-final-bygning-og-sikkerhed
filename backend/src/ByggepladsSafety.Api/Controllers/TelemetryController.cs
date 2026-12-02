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
            else if (string.Equals(response.EventType, "HEARTBEAT", StringComparison.OrdinalIgnoreCase))
            {
                var now = DateTimeOffset.UtcNow;
                var deviceState = await db.DeviceStates.SingleOrDefaultAsync(
                    state => state.DeviceId == response.DeviceId,
                    cancellationToken);
                var recovered = deviceState is null || !deviceState.IsOnline;
                if (deviceState is null)
                {
                    deviceState = new DeviceState { DeviceId = response.DeviceId };
                    db.DeviceStates.Add(deviceState);
                }

                deviceState.ZoneState = string.IsNullOrWhiteSpace(response.ZoneState)
                    ? deviceState.ZoneState
                    : response.ZoneState;
                deviceState.LastSeenAt = now;
                deviceState.IsOnline = true;
                await db.SaveChangesAsync(cancellationToken);

                if (recovered)
                {
                    await hubContext.Clients.Group(SafetyHub.SafetyGroup).SendAsync(
                        "DeviceStateChanged",
                        new DeviceHeartbeatNotification(response.DeviceId, deviceState.ZoneState, now, true),
                        cancellationToken);
                }
            }
            else if (string.Equals(response.EventType, "CLIMATE_DATA", StringComparison.OrdinalIgnoreCase))
            {
                var now = DateTimeOffset.UtcNow;
                var deviceState = await db.DeviceStates.SingleOrDefaultAsync(
                    state => state.DeviceId == response.DeviceId,
                    cancellationToken);
                var previousTemperature = deviceState?.LastTemperature;
                if (deviceState is null)
                {
                    deviceState = new DeviceState { DeviceId = response.DeviceId };
                    db.DeviceStates.Add(deviceState);
                }

                deviceState.LastTemperature = response.Temperature;
                deviceState.LastHumidity = response.Humidity;
                deviceState.LastSeenAt = now;
                deviceState.IsOnline = true;

                Incident? highTemperatureIncident = null;
                if (response.Temperature > 30 && (previousTemperature is null || previousTemperature <= 30))
                {
                    deviceState.AlarmActive = true;
                    deviceState.PendingCommand = "NONE";
                    deviceState.ZoneState = string.IsNullOrWhiteSpace(response.ZoneState)
                        ? "ACTIVE"
                        : response.ZoneState;
                    highTemperatureIncident = CreateIncident(response, "HIGH_TEMP", now);
                    db.Incidents.Add(highTemperatureIncident);
                }

                await db.SaveChangesAsync(cancellationToken);
                if (highTemperatureIncident is not null)
                {
                    await BroadcastAlarmAsync(highTemperatureIncident, response, cancellationToken);
                }
            }
            else if (IsAlarmEvent(response.EventType))
            {
                var now = DateTimeOffset.UtcNow;
                var incident = CreateIncident(response, response.EventType, now);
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

                await BroadcastAlarmAsync(incident, response, cancellationToken);
            }

            return Ok(response.EventType);
        }

        private static Incident CreateIncident(ArduinoResponse response, string eventType, DateTimeOffset createdAt)
        {
            return new Incident
            {
                Id = Guid.NewGuid(),
                DeviceId = response.DeviceId,
                BleUuid = response.BleUuid,
                EventType = eventType,
                RssiValue = response.Rssi,
                Temperature = response.Temperature,
                Humidity = response.Humidity,
                Status = "DETECTED",
                CreatedAt = createdAt
            };
        }

        private async Task BroadcastAlarmAsync(
            Incident incident,
            ArduinoResponse response,
            CancellationToken cancellationToken)
        {
            var notification = new AlarmNotification(
                incident.Id,
                incident.EventType,
                incident.DeviceId,
                incident.BleUuid,
                response.Rssi,
                response.Temperature,
                response.Humidity,
                incident.CreatedAt);

            await hubContext.Clients.Group(SafetyHub.SafetyGroup).SendAsync(
                "TriggerAlarm",
                notification,
                cancellationToken);
            await webPushNotificationService.SendAlarmAsync(notification, cancellationToken);
        }

        private static bool IsAlarmEvent(string eventType)
        {
            return eventType.Equals("CRANE_RADAR", StringComparison.OrdinalIgnoreCase)
                || eventType.Equals("SECURITY_TAMPER", StringComparison.OrdinalIgnoreCase)
                || eventType.Equals("HIGH_TEMP", StringComparison.OrdinalIgnoreCase);
        }
    }

    public sealed record DeviceHeartbeatNotification(
        string DeviceId,
        string ZoneState,
        DateTimeOffset LastSeenAt,
        bool IsOnline);
}
