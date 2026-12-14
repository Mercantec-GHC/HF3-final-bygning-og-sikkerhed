using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Hubs;
using ByggepladsSafety.Api.Models;
using ByggepladsSafety.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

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

            Guid? activeWorkerId = null;
            string? activeWorkerName = null;
            DateTimeOffset? activeShiftCheckIn = null;

            if (string.Equals(response.EventType, "CRANE_RADAR", StringComparison.OrdinalIgnoreCase))
            {
                if (!HelmetCatalog.TryResolveUuid(response.BleUuid, out var resolvedUuid))
                {
                    return BadRequest(new { message = "CRANE_RADAR requires a valid BLE tag UUID or helmet name." });
                }

                response.BleUuid = resolvedUuid;
                var activeShift = await db.Shifts
                    .AsNoTracking()
                    .Include(shift => shift.Worker)
                    .Where(shift => shift.CheckOutTime == null
                        && shift.Worker.BleBeaconUuid.ToLower() == response.BleUuid.ToLower())
                    .OrderByDescending(shift => shift.CheckInTime)
                    .FirstOrDefaultAsync(cancellationToken);

                if (activeShift is null)
                {
                    var hasUnacknowledgedSpoof = await db.Incidents.AnyAsync(
                        incident => incident.DeviceId == response.DeviceId
                            && incident.BleUuid == response.BleUuid
                            && incident.EventType == "SECURITY_SPOOF"
                            && incident.Status != "ACKNOWLEDGED",
                        cancellationToken);
                    var now = DateTimeOffset.UtcNow;
                    Incident? spoofIncident = null;
                    if (!hasUnacknowledgedSpoof)
                    {
                        spoofIncident = CreateIncident(response, "SECURITY_SPOOF", now);
                        db.Incidents.Add(spoofIncident);
                    }

                    await UpsertDeviceStateAsync(
                        response.DeviceId,
                        deviceState =>
                        {
                            deviceState.AlarmActive = true;
                            deviceState.PendingCommand = "NONE";
                            deviceState.ZoneState = string.IsNullOrWhiteSpace(response.ZoneState)
                                ? "ACTIVE"
                                : response.ZoneState;
                            deviceState.LastSeenAt = now;
                            deviceState.IsOnline = true;
                        },
                        cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                    if (spoofIncident is not null)
                    {
                        await BroadcastAlarmAsync(spoofIncident, response, null, null, null, cancellationToken);
                    }

                    return Ok("SECURITY_SPOOF");
                }

                activeWorkerId = activeShift.WorkerId;
                activeWorkerName = activeShift.Worker.FullName;
                activeShiftCheckIn = activeShift.CheckInTime;
            }

            var isLocalAck = string.Equals(response.EventType, "LOCAL_ACK", StringComparison.OrdinalIgnoreCase);
            var isAutoClear = string.Equals(response.EventType, "AUTO_CLEAR", StringComparison.OrdinalIgnoreCase);
            if (isLocalAck || isAutoClear)
            {
                var now = DateTimeOffset.UtcNow;
                var ackSource = isAutoClear ? "AUTO_CLEAR" : "ARDUINO_BUTTON";
                var incident = await db.Incidents
                    .Where(item => item.DeviceId == response.DeviceId && item.Status != "ACKNOWLEDGED")
                    .OrderByDescending(item => item.CreatedAt)
                    .FirstOrDefaultAsync(cancellationToken);

                if (incident is not null)
                {
                    incident.Status = "ACKNOWLEDGED";
                    incident.AcknowledgedAt = now;
                    incident.ReactionTimeSeconds = Math.Max(0, (int)(now - incident.CreatedAt).TotalSeconds);
                    incident.AckSource = ackSource;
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
                    new AlarmClearedNotification(incident?.Id, ackSource, now, incident?.BleUuid),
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
                    await BroadcastAlarmAsync(highTemperatureIncident, response, null, null, null, cancellationToken);
                }
            }
            else if (IsAlarmEvent(response.EventType))
            {
                var now = DateTimeOffset.UtcNow;

                // Prevent duplicate rows if CRANE_RADAR is re-sent before the current alarm clears.
                Incident? existingActive = null;
                if (activeWorkerId is not null && string.Equals(response.EventType, "CRANE_RADAR", StringComparison.OrdinalIgnoreCase))
                {
                    existingActive = await db.Incidents
                        .Where(item => item.DeviceId == response.DeviceId
                            && item.WorkerId == activeWorkerId
                            && item.EventType == "CRANE_RADAR"
                            && item.Status != "ACKNOWLEDGED")
                        .OrderByDescending(item => item.CreatedAt)
                        .FirstOrDefaultAsync(cancellationToken);
                }

                var incident = existingActive ?? CreateIncident(response, response.EventType, now, activeWorkerId);
                if (existingActive is null)
                {
                    db.Incidents.Add(incident);
                }

                await UpsertDeviceStateAsync(
                    response.DeviceId,
                    deviceState =>
                    {
                        deviceState.AlarmActive = true;
                        deviceState.PendingCommand = "NONE";
                        deviceState.ZoneState = string.IsNullOrWhiteSpace(response.ZoneState)
                            ? "ACTIVE"
                            : response.ZoneState;
                        deviceState.LastTemperature = response.Temperature;
                        deviceState.LastHumidity = response.Humidity;
                        deviceState.LastSeenAt = now;
                        deviceState.IsOnline = true;
                    },
                    cancellationToken);
                await db.SaveChangesAsync(cancellationToken);

                int? shiftBreachCount = null;
                if (activeWorkerId is not null && activeShiftCheckIn is not null)
                {
                    shiftBreachCount = await db.Incidents.CountAsync(
                        item => item.WorkerId == activeWorkerId
                            && item.EventType == "CRANE_RADAR"
                            && item.CreatedAt >= activeShiftCheckIn.Value,
                        cancellationToken);
                }

                await BroadcastAlarmAsync(
                    incident,
                    response,
                    activeWorkerId,
                    activeWorkerName,
                    shiftBreachCount,
                    cancellationToken);
            }

            return Ok(response.EventType);
        }

        private async Task UpsertDeviceStateAsync(
            string deviceId,
            Action<DeviceState> update,
            CancellationToken cancellationToken)
        {
            var deviceState = await db.DeviceStates.SingleOrDefaultAsync(
                state => state.DeviceId == deviceId,
                cancellationToken);
            if (deviceState is null)
            {
                deviceState = new DeviceState { DeviceId = deviceId };
                db.DeviceStates.Add(deviceState);
            }

            update(deviceState);
        }

        private static Incident CreateIncident(
            ArduinoResponse response,
            string eventType,
            DateTimeOffset createdAt,
            Guid? workerId = null)
        {
            return new Incident
            {
                Id = Guid.NewGuid(),
                WorkerId = workerId,
                DeviceId = response.DeviceId,
                BleUuid = string.IsNullOrWhiteSpace(response.BleUuid) ? null : response.BleUuid,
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
            Guid? targetWorkerId,
            string? workerName,
            int? shiftBreachCount,
            CancellationToken cancellationToken)
        {
            var helmetName = string.IsNullOrWhiteSpace(incident.BleUuid)
                ? null
                : HelmetCatalog.GetDisplayName(incident.BleUuid);
            var notification = new AlarmNotification(
                incident.Id,
                incident.EventType,
                incident.DeviceId,
                incident.BleUuid,
                response.Rssi,
                response.Temperature,
                response.Humidity,
                incident.CreatedAt,
                workerName,
                helmetName,
                shiftBreachCount);

            await hubContext.Clients.Group(SafetyHub.SafetyGroup).SendAsync(
                "TriggerAlarm",
                notification,
                cancellationToken);

            if (targetWorkerId is not null)
            {
                await webPushNotificationService.SendAlarmToWorkerAsync(
                    targetWorkerId.Value,
                    notification,
                    cancellationToken);
            }
            else
            {
                await webPushNotificationService.SendAlarmAsync(notification, cancellationToken);
            }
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
