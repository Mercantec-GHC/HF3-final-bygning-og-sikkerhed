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
        private readonly ActiveBreachTracker breachTracker;

        public TelemetryController(
            IHubContext<SafetyHub> hubContext,
            AppDbContext db,
            WebPushNotificationService webPushNotificationService,
            ActiveBreachTracker breachTracker)
        {
            this.hubContext = hubContext;
            this.db = db;
            this.webPushNotificationService = webPushNotificationService;
            this.breachTracker = breachTracker;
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

            if (string.Equals(response.EventType, "BREACH_START", StringComparison.OrdinalIgnoreCase))
            {
                return await HandleBreachStartAsync(response, cancellationToken);
            }

            if (string.Equals(response.EventType, "BREACH_END", StringComparison.OrdinalIgnoreCase))
            {
                return await HandleBreachEndAsync(response, cancellationToken);
            }

            Guid? activeWorkerId = null;
            if (string.Equals(response.EventType, "CRANE_RADAR", StringComparison.OrdinalIgnoreCase))
            {
                if (!Guid.TryParse(response.BleUuid, out var beaconId))
                {
                    return BadRequest(new { message = "CRANE_RADAR requires a valid BLE tag UUID." });
                }

                response.BleUuid = beaconId.ToString("D");
                activeWorkerId = await db.Workers
                    .Where(worker => worker.BleBeaconUuid.ToLower() == response.BleUuid
                        && worker.Shifts.Any(shift => shift.CheckOutTime == null))
                    .Select(worker => (Guid?)worker.Id)
                    .SingleOrDefaultAsync(cancellationToken);

                if (activeWorkerId is null)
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
                        await BroadcastAlarmAsync(spoofIncident, response, cancellationToken);
                    }

                    return Ok("SECURITY_SPOOF");
                }
            }

            var isLocalAck = string.Equals(response.EventType, "LOCAL_ACK", StringComparison.OrdinalIgnoreCase);
            var isAutoClear = string.Equals(response.EventType, "AUTO_CLEAR", StringComparison.OrdinalIgnoreCase);
            if (isLocalAck || isAutoClear)
            {
                var now = DateTimeOffset.UtcNow;
                var ackSource = isAutoClear ? "AUTO_BEACON_LOST" : "ARDUINO_BUTTON";
                Guid? clearedIncidentId = null;
                string? clearedBeaconId = null;
                string? clearedWorkerName = null;
                int? clearedDuration = null;

                if (breachTracker.TryCompleteLatestForDevice(response.DeviceId, out var activeBreach)
                    && activeBreach is not null)
                {
                    var durationSeconds = Math.Max(0, (int)Math.Round((now - activeBreach.StartedAt).TotalSeconds));
                    var finalIncident = new Incident
                    {
                        Id = activeBreach.IncidentId,
                        WorkerId = activeBreach.WorkerId,
                        WorkerName = activeBreach.WorkerName,
                        DeviceId = response.DeviceId,
                        BeaconId = activeBreach.BeaconId,
                        BleUuid = activeBreach.BeaconId,
                        EventType = "BREACH",
                        RssiValue = activeBreach.InitialRssi,
                        Status = "ACKNOWLEDGED",
                        CreatedAt = activeBreach.StartedAt,
                        StartedAt = activeBreach.StartedAt,
                        EndedAt = now,
                        DurationSeconds = durationSeconds,
                        AcknowledgedAt = now,
                        ReactionTimeSeconds = durationSeconds,
                        AckSource = ackSource
                    };
                    db.Incidents.Add(finalIncident);
                    clearedIncidentId = finalIncident.Id;
                    clearedBeaconId = activeBreach.BeaconId;
                    clearedWorkerName = activeBreach.WorkerName;
                    clearedDuration = durationSeconds;
                }
                else
                {
                    // Non-breach alarms (SECURITY_TAMPER, HIGH_TEMP, legacy CRANE_RADAR): update only the
                    // acknowledgement fields, which AGENTS.md allows for the append-only audit role.
                    var openIncident = await db.Incidents
                        .Where(item => item.DeviceId == response.DeviceId
                            && item.Status != "ACKNOWLEDGED"
                            && item.Status != "RESOLVED")
                        .OrderByDescending(item => item.CreatedAt)
                        .FirstOrDefaultAsync(cancellationToken);
                    if (openIncident is not null)
                    {
                        openIncident.Status = "ACKNOWLEDGED";
                        openIncident.AcknowledgedAt = now;
                        openIncident.ReactionTimeSeconds = Math.Max(0, (int)(now - openIncident.CreatedAt).TotalSeconds);
                        openIncident.AckSource = ackSource;
                        clearedIncidentId = openIncident.Id;
                    }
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
                    new AlarmClearedNotification(
                        clearedIncidentId,
                        ackSource,
                        now,
                        response.DeviceId,
                        clearedBeaconId,
                        clearedWorkerName,
                        clearedDuration),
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
                var incident = CreateIncident(response, response.EventType, now, activeWorkerId);
                db.Incidents.Add(incident);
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

                await BroadcastAlarmAsync(incident, response, cancellationToken);
            }

            return Ok(response.EventType);
        }

        private async Task<IActionResult> HandleBreachStartAsync(
            ArduinoResponse response,
            CancellationToken cancellationToken)
        {
            var beaconId = ResolveBeaconId(response);
            if (string.IsNullOrWhiteSpace(beaconId))
            {
                return BadRequest(new { message = "BREACH_START requires beaconId or bleUuid." });
            }

            var now = DateTimeOffset.UtcNow;
            var activeShift = await FindActiveShiftByBeaconAsync(beaconId, cancellationToken);
            var workerId = activeShift?.WorkerId;
            var workerName = activeShift?.Worker.FullName ?? "Unknown / Unregistered";

            var breach = breachTracker.Start(
                response.DeviceId,
                beaconId,
                workerId,
                workerName,
                now,
                response.Rssi != 0 ? (int?)response.Rssi : null);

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

            var notification = new AlarmNotification(
                breach.IncidentId,
                "BREACH_START",
                response.DeviceId,
                beaconId,
                response.Rssi,
                null,
                null,
                breach.StartedAt,
                workerName,
                beaconId,
                "ACTIVE");

            await hubContext.Clients.Group(SafetyHub.SafetyGroup).SendAsync(
                "TriggerAlarm",
                notification,
                cancellationToken);

            if (workerId is not null)
            {
                await webPushNotificationService.SendAlarmToWorkerAsync(
                    workerId.Value,
                    notification,
                    cancellationToken);
            }

            return Ok(new
            {
                eventType = "BREACH_START",
                incidentId = breach.IncidentId,
                beaconId,
                workerName,
                status = "ACTIVE"
            });
        }

        private async Task<IActionResult> HandleBreachEndAsync(
            ArduinoResponse response,
            CancellationToken cancellationToken)
        {
            var beaconId = ResolveBeaconId(response);
            if (string.IsNullOrWhiteSpace(beaconId))
            {
                return BadRequest(new { message = "BREACH_END requires beaconId or bleUuid." });
            }

            var endedAt = DateTimeOffset.UtcNow;
            Guid incidentId;
            Guid? workerId;
            string workerName;
            DateTimeOffset startedAt;
            int? initialRssi;

            if (breachTracker.TryComplete(response.DeviceId, beaconId, out var breach) && breach is not null)
            {
                incidentId = breach.IncidentId;
                workerId = breach.WorkerId;
                workerName = breach.WorkerName;
                startedAt = breach.StartedAt;
                initialRssi = breach.InitialRssi;
            }
            else
            {
                var activeShift = await FindActiveShiftByBeaconAsync(beaconId, cancellationToken);
                incidentId = Guid.NewGuid();
                workerId = activeShift?.WorkerId;
                workerName = activeShift?.Worker.FullName ?? "Unknown / Unregistered";
                var fallbackDuration = Math.Max(0, response.DurationSeconds ?? 0);
                startedAt = endedAt.AddSeconds(-fallbackDuration);
                initialRssi = response.Rssi != 0 ? (int?)response.Rssi : null;
            }

            var durationSeconds = response.DurationSeconds is > 0
                ? response.DurationSeconds.Value
                : Math.Max(0, (int)Math.Round((endedAt - startedAt).TotalSeconds));

            // Append-only: insert a single final breach record when cooldown completes.
            db.Incidents.Add(new Incident
            {
                Id = incidentId,
                WorkerId = workerId,
                WorkerName = workerName,
                DeviceId = response.DeviceId,
                BeaconId = beaconId,
                BleUuid = beaconId,
                EventType = "BREACH",
                RssiValue = initialRssi,
                Status = "RESOLVED",
                CreatedAt = startedAt,
                StartedAt = startedAt,
                EndedAt = endedAt,
                DurationSeconds = durationSeconds,
                AckSource = "AUTO_COOLDOWN"
            });

            await UpsertDeviceStateAsync(
                response.DeviceId,
                deviceState =>
                {
                    deviceState.AlarmActive = false;
                    deviceState.PendingCommand = "NONE";
                    deviceState.ZoneState = string.IsNullOrWhiteSpace(response.ZoneState)
                        ? deviceState.ZoneState
                        : response.ZoneState;
                    deviceState.LastSeenAt = endedAt;
                    deviceState.IsOnline = true;
                },
                cancellationToken);
            await db.SaveChangesAsync(cancellationToken);

            await hubContext.Clients.Group(SafetyHub.SafetyGroup).SendAsync(
                "ClearAlarm",
                new AlarmClearedNotification(
                    incidentId,
                    "BREACH_END",
                    endedAt,
                    response.DeviceId,
                    beaconId,
                    workerName,
                    durationSeconds),
                cancellationToken);

            return Ok(new
            {
                eventType = "BREACH_END",
                incidentId,
                beaconId,
                workerName,
                startedAt,
                endedAt,
                durationSeconds
            });
        }

        private async Task<Shift?> FindActiveShiftByBeaconAsync(
            string beaconId,
            CancellationToken cancellationToken)
        {
            var normalized = beaconId.Trim().ToLower();
            return await db.Shifts
                .AsNoTracking()
                .Include(shift => shift.Worker)
                .Where(shift => shift.CheckOutTime == null
                    && ((shift.BeaconId != null && shift.BeaconId.ToLower() == normalized)
                        || (shift.Worker.BeaconId != null && shift.Worker.BeaconId.ToLower() == normalized)
                        || shift.Worker.BleBeaconUuid.ToLower() == normalized))
                .OrderByDescending(shift => shift.CheckInTime)
                .FirstOrDefaultAsync(cancellationToken);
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

        private static string ResolveBeaconId(ArduinoResponse response)
        {
            return (string.IsNullOrWhiteSpace(response.BeaconId) ? response.BleUuid : response.BeaconId).Trim();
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
