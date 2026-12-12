using System.Text.Json;
using System.Text.Json.Serialization;
using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Models;
using ByggepladsSafety.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace ByggepladsSafety.Api.Controllers;

[ApiController]
[Route("api/shifts")]
public sealed class ShiftsController : ControllerBase
{
    private static readonly JsonSerializerOptions SubscriptionJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly AppDbContext db;
    private readonly TotpPinService totpPinService;

    public ShiftsController(AppDbContext db, TotpPinService totpPinService)
    {
        this.db = db;
        this.totpPinService = totpPinService;
    }

    [HttpGet("beacons")]
    public async Task<ActionResult<IReadOnlyList<AvailableHelmet>>> GetAvailableBeacons(
        CancellationToken cancellationToken)
    {
        var workers = await db.Workers
            .AsNoTracking()
            .Include(worker => worker.Shifts)
            .ToListAsync(cancellationToken);

        var items = workers
            .Select(worker =>
            {
                var helmetName = HelmetCatalog.GetDisplayName(worker.BleBeaconUuid);
                var assignedName = HelmetCatalog.IsPlaceholderName(worker.FullName) ? null : worker.FullName;
                var activeShift = worker.Shifts.FirstOrDefault(shift => shift.CheckOutTime == null);
                return new AvailableHelmet(
                    helmetName,
                    assignedName ?? helmetName,
                    worker.BleBeaconUuid,
                    assignedName,
                    activeShift is not null);
            })
            .OrderBy(item => item.HelmetName)
            .ToList();

        return Ok(items);
    }

    [HttpPost("checkin")]
    [EnableRateLimiting("CheckIn")]
    public async Task<ActionResult<CheckInResponse>> CheckIn(
        [FromBody] CheckInRequest request,
        CancellationToken cancellationToken)
    {
        var fullName = request.FullName?.Trim();
        if (string.IsNullOrWhiteSpace(fullName) || fullName.Length > 200)
        {
            return BadRequest(new { message = "Indtast et navn på op til 200 tegn." });
        }

        if (!totpPinService.IsValid(request.Pin ?? string.Empty, DateTimeOffset.UtcNow))
        {
            return Unauthorized(new { message = "PIN-koden er ugyldig eller udløbet. Brug den aktuelle PIN på skærmen ved porten." });
        }

        var subscriptionJson = SerializeSubscription(request.PushSubscription);
        if (request.PushSubscription is not null && subscriptionJson is null)
        {
            return BadRequest(new { message = "Browserens push-abonnement er ugyldigt." });
        }

        var allWorkers = await db.Workers
            .Include(item => item.Shifts)
            .ToListAsync(cancellationToken);

        var rawHelmetChoice = string.IsNullOrWhiteSpace(request.HelmetName)
            ? request.BleBeaconUuid
            : request.HelmetName;

        string resolvedUuid;
        if (!string.IsNullOrWhiteSpace(rawHelmetChoice))
        {
            if (!HelmetCatalog.TryResolveUuid(rawHelmetChoice, out resolvedUuid))
            {
                return BadRequest(new { message = "Vælg en gyldig hjelm fra listen (Hjelm 1, Hjelm 2 eller Hjelm 3)." });
            }
        }
        else
        {
            // Auto-pick: 1) helmet previously used by this worker if available or theirs, else 2) first free helmet
            var matchingWorker = allWorkers.FirstOrDefault(w =>
                string.Equals(w.FullName, fullName, StringComparison.OrdinalIgnoreCase)
                && (!w.Shifts.Any(s => s.CheckOutTime == null)
                    || string.Equals(w.FullName, fullName, StringComparison.OrdinalIgnoreCase)));

            var firstFree = allWorkers
                .OrderBy(w => HelmetCatalog.GetDisplayName(w.BleBeaconUuid))
                .FirstOrDefault(w => !w.Shifts.Any(s => s.CheckOutTime == null));

            var chosen = matchingWorker ?? firstFree;
            if (chosen is null)
            {
                return Conflict(new { message = "Alle hjelme er i brug lige nu. Afslut en aktiv vagt først." });
            }

            resolvedUuid = chosen.BleBeaconUuid;
        }

        var worker = allWorkers.SingleOrDefault(item =>
            string.Equals(item.BleBeaconUuid, resolvedUuid, StringComparison.OrdinalIgnoreCase));

        var openShifts = worker?.Shifts.Where(shift => shift.CheckOutTime is null).ToList() ?? [];
        if (openShifts.Count > 0 && worker is not null)
        {
            if (!string.Equals(worker.FullName, fullName, StringComparison.OrdinalIgnoreCase))
            {
                var helmetLabel = HelmetCatalog.GetDisplayName(resolvedUuid);
                return Conflict(new { message = $"{helmetLabel} bruges allerede af {worker.FullName}. Vælg en ledig hjelm eller afslut vagten først." });
            }

            // Same worker re-logging in: reuse their active shift and refresh push subscription.
            var activeShift = openShifts.OrderByDescending(s => s.CheckInTime).First();
            activeShift.LastHeartbeat = DateTimeOffset.UtcNow;
            activeShift.IsOnline = true;
            if (subscriptionJson is not null)
            {
                worker.PushSubscriptionJson = subscriptionJson;
            }
            await db.SaveChangesAsync(cancellationToken);

            var existingBreaches = await db.Incidents.CountAsync(
                incident => incident.WorkerId == worker.Id
                    && incident.EventType == "CRANE_RADAR"
                    && incident.CreatedAt >= activeShift.CheckInTime,
                cancellationToken);

            return Ok(new CheckInResponse(
                worker.Id,
                worker.FullName,
                HelmetCatalog.GetDisplayName(worker.BleBeaconUuid),
                worker.BleBeaconUuid,
                activeShift.Id,
                activeShift.CheckInTime,
                worker.PushSubscriptionJson is not null,
                existingBreaches));
        }

        if (worker is null)
        {
            worker = new Worker
            {
                Id = Guid.NewGuid(),
                BleBeaconUuid = resolvedUuid
            };
            db.Workers.Add(worker);
        }

        worker.FullName = fullName;
        if (subscriptionJson is not null)
        {
            worker.PushSubscriptionJson = subscriptionJson;
        }

        var now = DateTimeOffset.UtcNow;
        var shift = new Shift
        {
            Id = Guid.NewGuid(),
            Worker = worker,
            CheckInTime = now,
            LastHeartbeat = now,
            IsOnline = true
        };
        db.Shifts.Add(shift);
        await db.SaveChangesAsync(cancellationToken);

        return Ok(new CheckInResponse(
            worker.Id,
            worker.FullName,
            HelmetCatalog.GetDisplayName(worker.BleBeaconUuid),
            worker.BleBeaconUuid,
            shift.Id,
            shift.CheckInTime,
            worker.PushSubscriptionJson is not null,
            0));
    }

    [Authorize(Policy = "WorkerOrOperator")]
    [HttpPost("{shiftId:guid}/checkout")]
    public async Task<IActionResult> CheckOut(
        Guid shiftId,
        CancellationToken cancellationToken)
    {
        var shift = await db.Shifts.SingleOrDefaultAsync(item => item.Id == shiftId, cancellationToken);
        if (shift is null)
        {
            return NotFound();
        }

        if (shift.CheckOutTime is null)
        {
            shift.CheckOutTime = DateTimeOffset.UtcNow;
            shift.IsOnline = false;
            await db.SaveChangesAsync(cancellationToken);
        }

        return Ok(new { shift.Id, shift.CheckOutTime });
    }

    private static string? SerializeSubscription(BrowserPushSubscriptionRequest? subscription)
    {
        if (subscription is null)
        {
            return null;
        }

        if (!Uri.TryCreate(subscription.Endpoint, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttps
            || !IsAllowedPushEndpoint(endpoint)
            || string.IsNullOrWhiteSpace(subscription.Keys?.P256Dh)
            || string.IsNullOrWhiteSpace(subscription.Keys.Auth)
            || !IsBase64Url(subscription.Keys.P256Dh, 65)
            || !IsBase64Url(subscription.Keys.Auth, 16))
        {
            return null;
        }

        return JsonSerializer.Serialize(subscription, SubscriptionJsonOptions);
    }

    private static bool IsAllowedPushEndpoint(Uri endpoint)
    {
        var host = endpoint.Host.ToLowerInvariant();
        return host.EndsWith(".googleapis.com", StringComparison.Ordinal)
            || host.Equals("fcm.googleapis.com", StringComparison.Ordinal)
            || host.Equals("updates.push.services.mozilla.com", StringComparison.Ordinal)
            || host.Equals("push.services.mozilla.com", StringComparison.Ordinal)
            || host.EndsWith(".notify.windows.com", StringComparison.Ordinal)
            || host.Equals("web.push.apple.com", StringComparison.Ordinal);
    }

    private static bool IsBase64Url(string value, int expectedByteLength)
    {
        if (value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
        {
            return false;
        }

        try
        {
            var base64 = value.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=');
            return Convert.FromBase64String(base64).Length == expectedByteLength;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

public sealed record CheckInRequest(
    string? FullName,
    string? Pin,
    string? BleBeaconUuid,
    string? HelmetName,
    BrowserPushSubscriptionRequest? PushSubscription);

public sealed record BrowserPushSubscriptionRequest(
    string? Endpoint,
    BrowserPushSubscriptionKeysRequest? Keys);

public sealed record BrowserPushSubscriptionKeysRequest(
    [property: JsonPropertyName("p256dh")] string? P256Dh,
    [property: JsonPropertyName("auth")] string? Auth);

public sealed record AvailableHelmet(
    string HelmetName,
    string FullName,
    string BleBeaconUuid,
    string? AssignedWorkerName,
    bool IsOccupied);

public sealed record CheckInResponse(
    Guid WorkerId,
    string FullName,
    string HelmetName,
    string BleBeaconUuid,
    Guid ShiftId,
    DateTimeOffset CheckInTime,
    bool PushEnabled,
    int ShiftBreachCount);
