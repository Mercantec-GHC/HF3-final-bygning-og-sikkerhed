using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ByggepladsSafety.Api.Services;

public sealed class HeartbeatMonitorService : BackgroundService
{
    private static readonly TimeSpan OfflineThreshold = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);
    private readonly IServiceScopeFactory scopeFactory;
    private readonly IHubContext<SafetyHub> hubContext;
    private readonly ILogger<HeartbeatMonitorService> logger;

    public HeartbeatMonitorService(
        IServiceScopeFactory scopeFactory,
        IHubContext<SafetyHub> hubContext,
        ILogger<HeartbeatMonitorService> logger)
    {
        this.scopeFactory = scopeFactory;
        this.hubContext = hubContext;
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await MarkOfflineDevicesAsync(stoppingToken);
            }
            catch (NpgsqlException exception)
            {
                logger.LogError(exception, "Heartbeat monitor could not reach PostgreSQL; it will retry in {RetrySeconds} seconds.",
                    CheckInterval.TotalSeconds);
            }
            catch (InvalidOperationException exception) when (exception.InnerException is NpgsqlException)
            {
                logger.LogError(exception, "Heartbeat monitor database operation failed; it will retry in {RetrySeconds} seconds.",
                    CheckInterval.TotalSeconds);
            }
        }
    }

    private async Task MarkOfflineDevicesAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var offlineBefore = now - OfflineThreshold;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var staleDevices = await db.DeviceStates
            .Where(state => state.IsOnline && state.LastSeenAt < offlineBefore)
            .ToListAsync(cancellationToken);

        if (staleDevices.Count == 0)
        {
            return;
        }

        foreach (var device in staleDevices)
        {
            device.IsOnline = false;
        }

        await db.SaveChangesAsync(cancellationToken);

        foreach (var device in staleDevices)
        {
            logger.LogWarning("Device {DeviceId} is offline; its heartbeat is older than {OfflineSeconds} seconds.",
                device.DeviceId, OfflineThreshold.TotalSeconds);
            await hubContext.Clients.Group(SafetyHub.SafetyGroup).SendAsync(
                "DeviceStateChanged",
                new DeviceOfflineNotification(device.DeviceId, device.LastSeenAt, now),
                cancellationToken);
        }
    }
}

public sealed record DeviceOfflineNotification(
    string DeviceId,
    DateTimeOffset LastSeenAt,
    DateTimeOffset DetectedAt);
