using System.Globalization;
using System.Text.Json;
using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Hubs;
using ByggepladsSafety.Api.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace ByggepladsSafety.Api.Services;

public sealed class DmiWindMonitorService : BackgroundService
{
    private const double StrongWindThresholdMetersPerSecond = 15;
    private readonly IHttpClientFactory httpClientFactory;
    private readonly IServiceScopeFactory scopeFactory;
    private readonly IHubContext<SafetyHub> hubContext;
    private readonly ILogger<DmiWindMonitorService> logger;
    private readonly DmiWindMonitorOptions options;
    private bool strongWindActive;

    public DmiWindMonitorService(
        IHttpClientFactory httpClientFactory,
        IServiceScopeFactory scopeFactory,
        IHubContext<SafetyHub> hubContext,
        ILogger<DmiWindMonitorService> logger,
        IConfiguration configuration)
    {
        this.httpClientFactory = httpClientFactory;
        this.scopeFactory = scopeFactory;
        this.hubContext = hubContext;
        this.logger = logger;
        options = new DmiWindMonitorOptions();
        configuration.GetSection(DmiWindMonitorOptions.SectionName).Bind(options);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            logger.LogInformation("DMI wind monitoring is disabled.");
            return;
        }

        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrWhiteSpace(options.StationId)
            || string.IsNullOrWhiteSpace(options.ParameterId)
            || string.IsNullOrWhiteSpace(options.ApiKey)
            || string.IsNullOrWhiteSpace(options.ApiKeyHeaderName))
        {
            logger.LogError("DMI wind monitoring requires an HTTPS BaseUrl, StationId, ParameterId, API key, and API-key header name.");
            return;
        }

        var pollInterval = TimeSpan.FromSeconds(Math.Clamp(options.PollIntervalSeconds, 30, 3600));
        using var timer = new PeriodicTimer(pollInterval);
        do
        {
            await PollAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildRequestUri());
            request.Headers.TryAddWithoutValidation(options.ApiKeyHeaderName, options.ApiKey);
            using var response = await httpClientFactory.CreateClient("DmiWind").SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("DMI wind request failed with HTTP {StatusCode}.", (int)response.StatusCode);
                return;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!TryGetWindSpeed(document.RootElement, options.ParameterId, out var windSpeed))
            {
                logger.LogWarning("DMI response contained no usable {ParameterId} observation for station {StationId}.",
                    options.ParameterId, options.StationId);
                return;
            }

            await HandleWindSpeedAsync(windSpeed, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "DMI wind monitoring could not poll or process the weather response.");
        }
    }

    private async Task HandleWindSpeedAsync(double windSpeed, CancellationToken cancellationToken)
    {
        if (windSpeed <= StrongWindThresholdMetersPerSecond)
        {
            await ClearStrongWindAsync(cancellationToken);
            if (strongWindActive)
            {
                logger.LogInformation("Strong wind cleared at {WindSpeed} m/s.", windSpeed);
            }
            strongWindActive = false;
            return;
        }

        if (strongWindActive)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var existing = await db.Incidents.AnyAsync(
            incident => incident.EventType == "STRONG_WIND" && incident.Status != "ACKNOWLEDGED",
            cancellationToken);
        if (existing)
        {
            strongWindActive = true;
            return;
        }

        var incident = new Incident
        {
            Id = Guid.NewGuid(),
            DeviceId = "DMI-WIND",
            EventType = "STRONG_WIND",
            Status = "DETECTED",
            CreatedAt = now
        };
        db.Incidents.Add(incident);

        var deviceState = await db.DeviceStates.SingleOrDefaultAsync(
            state => state.DeviceId == incident.DeviceId,
            cancellationToken);
        if (deviceState is null)
        {
            deviceState = new DeviceState { DeviceId = incident.DeviceId };
            db.DeviceStates.Add(deviceState);
        }
        deviceState.AlarmActive = true;
        deviceState.PendingCommand = "NONE";
        deviceState.ZoneState = "ACTIVE";
        deviceState.LastSeenAt = now;
        deviceState.IsOnline = true;

        await db.SaveChangesAsync(cancellationToken);
        strongWindActive = true;

        var notification = new AlarmNotification(
            incident.Id,
            incident.EventType,
            incident.DeviceId,
            null,
            null,
            null,
            null,
            now);
        await hubContext.Clients.Group(SafetyHub.SafetyGroup).SendAsync(
            "TriggerAlarm",
            notification,
            cancellationToken);
        var webPushNotificationService = scope.ServiceProvider.GetRequiredService<WebPushNotificationService>();
        await webPushNotificationService.SendAlarmAsync(notification, cancellationToken);

        logger.LogWarning("Strong wind alarm created at {WindSpeed} m/s.", windSpeed);
    }

    private async Task ClearStrongWindAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var activeIncidents = await db.Incidents
            .Where(incident => incident.EventType == "STRONG_WIND" && incident.Status != "ACKNOWLEDGED")
            .ToListAsync(cancellationToken);

        var clearedAt = DateTimeOffset.UtcNow;
        foreach (var incident in activeIncidents)
        {
            incident.Status = "ACKNOWLEDGED";
            incident.AcknowledgedAt = clearedAt;
            incident.ReactionTimeSeconds = Math.Max(0, (int)(clearedAt - incident.CreatedAt).TotalSeconds);
            incident.AckSource = "SYSTEM_DMI";
        }

        var deviceState = await db.DeviceStates.SingleOrDefaultAsync(
            state => state.DeviceId == "DMI-WIND",
            cancellationToken);
        var deviceAlarmNeedsClearing = deviceState?.AlarmActive == true;
        if (deviceAlarmNeedsClearing)
        {
            deviceState!.AlarmActive = false;
            deviceState.PendingCommand = "CLEAR_ALARM";
            deviceState.LastSeenAt = clearedAt;
        }

        if (activeIncidents.Count == 0 && !deviceAlarmNeedsClearing)
        {
            return;
        }

        await db.SaveChangesAsync(cancellationToken);
        foreach (var incident in activeIncidents)
        {
            await hubContext.Clients.Group(SafetyHub.SafetyGroup).SendAsync(
                "ClearAlarm",
                new AlarmClearedNotification(incident.Id, "SYSTEM_DMI", clearedAt),
                cancellationToken);
        }
    }

    private Uri BuildRequestUri()
    {
        var uriBuilder = new UriBuilder(options.BaseUrl);
        var query = uriBuilder.Query.TrimStart('?');
        var requiredParameters = string.Join("&",
            $"parameterId={Uri.EscapeDataString(options.ParameterId)}",
            $"stationId={Uri.EscapeDataString(options.StationId)}",
            "limit=10");
        uriBuilder.Query = string.IsNullOrEmpty(query) ? requiredParameters : $"{query}&{requiredParameters}";
        return uriBuilder.Uri;
    }

    private static bool TryGetWindSpeed(JsonElement root, string parameterId, out double windSpeed)
    {
        windSpeed = 0;
        if (!root.TryGetProperty("features", out var features)
            || features.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        DateTimeOffset latestObserved = DateTimeOffset.MinValue;
        var found = false;
        foreach (var feature in features.EnumerateArray())
        {
            if (!feature.TryGetProperty("properties", out var properties)
                || properties.ValueKind != JsonValueKind.Object
                || !properties.TryGetProperty("parameterId", out var id)
                || id.ValueKind != JsonValueKind.String
                || !string.Equals(id.GetString(), parameterId, StringComparison.Ordinal)
                || !properties.TryGetProperty("value", out var valueElement)
                || !TryReadNumeric(valueElement, out var value))
            {
                continue;
            }

            var observed = DateTimeOffset.MinValue;
            if (properties.TryGetProperty("observed", out var observedElement)
                && observedElement.ValueKind == JsonValueKind.String)
            {
                DateTimeOffset.TryParse(
                    observedElement.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out observed);
            }

            if (!found || observed >= latestObserved)
            {
                windSpeed = value;
                latestObserved = observed;
                found = true;
            }
        }

        return found && double.IsFinite(windSpeed);
    }

    private static bool TryReadNumeric(JsonElement element, out double value)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }
}
