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
            .Select(worker => new AvailableBeacon(worker.FullName, worker.BleBeaconUuid))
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

        if (!Guid.TryParse(request.BleBeaconUuid, out var beaconId))
        {
            return BadRequest(new { message = "Select or enter a valid BLE tag UUID." });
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

        var beaconUuid = beaconId.ToString("D");
        var worker = await db.Workers
            .Include(item => item.Shifts)
            .SingleOrDefaultAsync(
                item => item.BleBeaconUuid.ToLower() == beaconUuid,
                cancellationToken);

        if (worker?.Shifts.Any(shift => shift.CheckOutTime is null) == true)
        {
            return Conflict(new { message = "This BLE tag is already checked in." });
        }

        if (worker is null)
        {
            worker = new Worker
            {
                Id = Guid.NewGuid(),
                BleBeaconUuid = beaconUuid
            };
            db.Workers.Add(worker);
        }

        worker.FullName = fullName;
        if (subscriptionJson is not null)
        {
            worker.PushSubscriptionJson = subscriptionJson;
        }

        var shift = new Shift
        {
            Id = Guid.NewGuid(),
            Worker = worker,
            CheckInTime = DateTimeOffset.UtcNow,
            LastHeartbeat = DateTimeOffset.UtcNow,
            IsOnline = true
        };
        db.Shifts.Add(shift);
        await db.SaveChangesAsync(cancellationToken);

        return Ok(new CheckInResponse(
            worker.Id,
            worker.FullName,
            shift.Id,
            shift.CheckInTime,
            worker.PushSubscriptionJson is not null));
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
    BrowserPushSubscriptionRequest? PushSubscription);

public sealed record BrowserPushSubscriptionRequest(
    string? Endpoint,
    BrowserPushSubscriptionKeysRequest? Keys);

public sealed record BrowserPushSubscriptionKeysRequest(
    [property: JsonPropertyName("p256dh")] string? P256Dh,
    [property: JsonPropertyName("auth")] string? Auth);

public sealed record AvailableBeacon(string FullName, string BleBeaconUuid);

public sealed record CheckInResponse(
    Guid WorkerId,
    string FullName,
    Guid ShiftId,
    DateTimeOffset CheckInTime,
    bool PushEnabled);
