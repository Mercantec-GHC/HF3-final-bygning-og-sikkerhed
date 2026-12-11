using System.Text.Json;
using System.Text.Json.Serialization;
using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Models;
using ByggepladsSafety.Api.Services;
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
    public async Task<ActionResult<IReadOnlyList<AvailableBeacon>>> GetAvailableBeacons(
        CancellationToken cancellationToken)
    {
        var beacons = await db.Workers
            .Where(worker => !worker.Shifts.Any(shift => shift.CheckOutTime == null))
            .OrderBy(worker => worker.FullName)
            .Select(worker => new AvailableBeacon(
                worker.FullName,
                worker.BleBeaconUuid,
                worker.BeaconId ?? worker.BleBeaconUuid))
            .ToListAsync(cancellationToken);

        return Ok(beacons);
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
            return BadRequest(new { message = "Enter a name of up to 200 characters." });
        }

        if (!totpPinService.IsValid(request.Pin ?? string.Empty, DateTimeOffset.UtcNow))
        {
            return Unauthorized(new { message = "The PIN is invalid or has expired. Use the current PIN shown at the gate." });
        }

        var subscriptionJson = SerializeSubscription(request.PushSubscription);
        if (request.PushSubscription is not null && subscriptionJson is null)
        {
            return BadRequest(new { message = "The browser push subscription is invalid." });
        }

        var requestedBeacon = string.IsNullOrWhiteSpace(request.BeaconId)
            ? request.BleBeaconUuid?.Trim()
            : request.BeaconId.Trim();

        if (!string.IsNullOrWhiteSpace(requestedBeacon) && requestedBeacon.Length > 100)
        {
            return BadRequest(new { message = "Beacon ID must be 100 characters or fewer." });
        }

        Worker? worker = null;
        if (!string.IsNullOrWhiteSpace(requestedBeacon))
        {
            var normalizedInput = Guid.TryParse(requestedBeacon, out var parsedGuid)
                ? parsedGuid.ToString("D")
                : requestedBeacon;
            var lowerInput = normalizedInput.ToLower();

            worker = await db.Workers
                .Include(item => item.Shifts)
                .FirstOrDefaultAsync(
                    item => (item.BeaconId != null && item.BeaconId.ToLower() == lowerInput)
                        || item.BleBeaconUuid.ToLower() == lowerInput,
                    cancellationToken);
        }
        else
        {
            var lowerName = fullName.ToLower();
            worker = await db.Workers
                .Include(item => item.Shifts)
                .FirstOrDefaultAsync(
                    item => item.FullName.ToLower() == lowerName,
                    cancellationToken);
        }

        var resolvedBeaconId = !string.IsNullOrWhiteSpace(requestedBeacon)
            ? (Guid.TryParse(requestedBeacon, out var reqGuid) ? reqGuid.ToString("D") : requestedBeacon)
            : worker?.BeaconId ?? worker?.BleBeaconUuid;

        if (string.IsNullOrWhiteSpace(resolvedBeaconId))
        {
            return BadRequest(new { message = "Select or enter a BLE Beacon ID (for example WORKER-01) or tag UUID." });
        }

        var resolvedLower = resolvedBeaconId.ToLower();
        // Copy to a plain local: EF cannot safely evaluate worker.Id when worker is null.
        var currentWorkerId = worker?.Id ?? Guid.Empty;
        var otherActiveShiftExists = await db.Shifts
            .AnyAsync(
                shift => shift.CheckOutTime == null
                    && shift.WorkerId != currentWorkerId
                    && ((shift.BeaconId != null && shift.BeaconId.ToLower() == resolvedLower)
                        || (shift.Worker.BeaconId != null && shift.Worker.BeaconId.ToLower() == resolvedLower)
                        || shift.Worker.BleBeaconUuid.ToLower() == resolvedLower),
                cancellationToken);

        if (otherActiveShiftExists)
        {
            return Conflict(new { message = "This BLE beacon is already checked in on another active shift." });
        }

        var now = DateTimeOffset.UtcNow;
        if (worker is not null)
        {
            var openShifts = worker.Shifts.Where(shift => shift.CheckOutTime is null).ToList();
            if (openShifts.Count > 0)
            {
                if (!string.Equals(worker.FullName, fullName, StringComparison.OrdinalIgnoreCase))
                {
                    return Conflict(new { message = "This BLE beacon is already checked in." });
                }

                // Close the worker's previous open shift when re-checking in from the same QR flow.
                foreach (var openShift in openShifts)
                {
                    openShift.CheckOutTime = now;
                    openShift.IsOnline = false;
                }
            }
        }
        else
        {
            worker = new Worker
            {
                Id = Guid.NewGuid(),
                BleBeaconUuid = resolvedBeaconId
            };
            db.Workers.Add(worker);
        }

        worker.FullName = fullName;
        worker.BeaconId = resolvedBeaconId;
        if (string.IsNullOrWhiteSpace(worker.BleBeaconUuid))
        {
            worker.BleBeaconUuid = resolvedBeaconId;
        }

        if (subscriptionJson is not null)
        {
            worker.PushSubscriptionJson = subscriptionJson;
        }

        var shift = new Shift
        {
            Id = Guid.NewGuid(),
            Worker = worker,
            BeaconId = resolvedBeaconId,
            CheckInTime = now,
            LastHeartbeat = now,
            IsOnline = true
        };
        db.Shifts.Add(shift);
        await db.SaveChangesAsync(cancellationToken);

        return Ok(new CheckInResponse(
            worker.Id,
            worker.FullName,
            shift.Id,
            shift.BeaconId,
            worker.BleBeaconUuid,
            shift.CheckInTime,
            worker.PushSubscriptionJson is not null));
    }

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
    string? BeaconId,
    BrowserPushSubscriptionRequest? PushSubscription);

public sealed record BrowserPushSubscriptionRequest(
    string? Endpoint,
    BrowserPushSubscriptionKeysRequest? Keys);

public sealed record BrowserPushSubscriptionKeysRequest(
    [property: JsonPropertyName("p256dh")] string? P256Dh,
    [property: JsonPropertyName("auth")] string? Auth);

public sealed record AvailableBeacon(string FullName, string BleBeaconUuid, string? BeaconId);

public sealed record CheckInResponse(
    Guid WorkerId,
    string FullName,
    Guid ShiftId,
    string? BeaconId,
    string BleBeaconUuid,
    DateTimeOffset CheckInTime,
    bool PushEnabled);
