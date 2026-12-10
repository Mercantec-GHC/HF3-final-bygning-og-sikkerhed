using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Hubs;
using ByggepladsSafety.Api.Models;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ByggepladsSafety.Api.Services;

public sealed class WebPushNotificationService
{
    private static readonly JsonSerializerOptions SubscriptionJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions PayloadJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly AppDbContext db;
    private readonly PushServiceClient pushClient;
    private readonly WebPushOptions options;
    private readonly ILogger<WebPushNotificationService> logger;

    public WebPushNotificationService(
        AppDbContext db,
        PushServiceClient pushClient,
        IOptions<WebPushOptions> options,
        ILogger<WebPushNotificationService> logger)
    {
        this.db = db;
        this.pushClient = pushClient;
        this.options = options.Value;
        this.logger = logger;
    }

    public async Task SendAlarmAsync(AlarmNotification alarm, CancellationToken cancellationToken)
    {
        var workers = await db.Workers
            .Where(worker => worker.PushSubscriptionJson != null
                && worker.Shifts.Any(shift => shift.CheckOutTime == null))
            .ToListAsync(cancellationToken);

        await DeliverPushToWorkersAsync(workers, alarm, cancellationToken);
    }

    public async Task SendAlarmToWorkerAsync(
        Guid workerId,
        AlarmNotification alarm,
        CancellationToken cancellationToken)
    {
        var workers = await db.Workers
            .Where(worker => worker.Id == workerId
                && worker.PushSubscriptionJson != null
                && worker.Shifts.Any(shift => shift.CheckOutTime == null))
            .ToListAsync(cancellationToken);

        await DeliverPushToWorkersAsync(workers, alarm, cancellationToken);
    }

    private async Task DeliverPushToWorkersAsync(
        IReadOnlyList<Worker> workers,
        AlarmNotification alarm,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.PublicKey)
            || string.IsNullOrWhiteSpace(options.PrivateKey)
            || string.IsNullOrWhiteSpace(options.Subject))
        {
            logger.LogWarning("Web Push is not configured; incident {IncidentId} was not sent as a push notification.", alarm.IncidentId);
            return;
        }

        if (workers.Count == 0)
        {
            logger.LogInformation("No matching active worker has a Web Push subscription for incident {IncidentId}.", alarm.IncidentId);
            return;
        }

        using var vapidAuthentication = new VapidAuthentication(options.PublicKey, options.PrivateKey)
        {
            Subject = options.Subject
        };
        var body = alarm.EventType.Equals("STRONG_WIND", StringComparison.OrdinalIgnoreCase)
            ? "Advarsel: stærk vind over 15 m/s. Følg byggepladsens sikkerhedsinstrukser."
            : string.IsNullOrWhiteSpace(alarm.WorkerName)
                ? "Fare registreret. Forlad farezonen."
                : $"{alarm.WorkerName}: Fare registreret i zone ({alarm.BeaconId ?? alarm.DeviceId}). Forlad farezonen.";
        var payload = JsonSerializer.Serialize(new AlarmPushPayload(
            alarm.IncidentId,
            alarm.EventType,
            alarm.DeviceId,
            alarm.BleUuid,
            alarm.BeaconId,
            alarm.WorkerName,
            body,
            "/"), PayloadJsonOptions);
        var message = new PushMessage(payload)
        {
            TimeToLive = 60,
            Urgency = PushMessageUrgency.High
        };
        var invalidSubscriptionsFound = false;

        foreach (var worker in workers)
        {
            PushSubscription subscription;
            try
            {
                var savedSubscription = JsonSerializer.Deserialize<BrowserPushSubscription>(
                    worker.PushSubscriptionJson!,
                    SubscriptionJsonOptions);
                if (savedSubscription is null
                    || !Uri.TryCreate(savedSubscription.Endpoint, UriKind.Absolute, out var endpoint)
                    || endpoint.Scheme != Uri.UriSchemeHttps
                    || !IsAllowedPushEndpoint(endpoint)
                    || string.IsNullOrWhiteSpace(savedSubscription.Keys?.P256Dh)
                    || string.IsNullOrWhiteSpace(savedSubscription.Keys.Auth))
                {
                    throw new JsonException("Stored subscription is missing its endpoint or encryption keys.");
                }

                subscription = new PushSubscription
                {
                    Endpoint = endpoint.AbsoluteUri
                };
                subscription.SetKey(PushEncryptionKeyName.P256DH, savedSubscription.Keys.P256Dh);
                subscription.SetKey(PushEncryptionKeyName.Auth, savedSubscription.Keys.Auth);
            }
            catch (JsonException exception)
            {
                logger.LogError(exception, "Worker {WorkerId} has an invalid Web Push subscription; it will be removed.", worker.Id);
                worker.PushSubscriptionJson = null;
                invalidSubscriptionsFound = true;
                continue;
            }

            try
            {
                await pushClient.RequestPushMessageDeliveryAsync(
                    subscription,
                    message,
                    vapidAuthentication,
                    cancellationToken);
            }
            catch (PushServiceClientException exception) when (
                exception.StatusCode is HttpStatusCode.Gone or HttpStatusCode.NotFound)
            {
                logger.LogInformation("Removing expired Web Push subscription for worker {WorkerId}.", worker.Id);
                worker.PushSubscriptionJson = null;
                invalidSubscriptionsFound = true;
            }
            catch (PushServiceClientException exception)
            {
                logger.LogError(exception, "Web Push delivery failed for worker {WorkerId} and incident {IncidentId} (HTTP {StatusCode}).",
                    worker.Id, alarm.IncidentId, exception.StatusCode);
            }
            catch (HttpRequestException exception)
            {
                logger.LogError(exception, "Web Push service could not be reached for incident {IncidentId}.", alarm.IncidentId);
            }
        }

        if (invalidSubscriptionsFound)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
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

    private sealed record BrowserPushSubscription(
        string? Endpoint,
        BrowserPushKeys? Keys);

    private sealed record BrowserPushKeys(
        [property: JsonPropertyName("p256dh")] string? P256Dh,
        [property: JsonPropertyName("auth")] string? Auth);

    private sealed record AlarmPushPayload(
        Guid IncidentId,
        string EventType,
        string DeviceId,
        string? BleUuid,
        string? BeaconId,
        string? WorkerName,
        string Body,
        string Url);
}
