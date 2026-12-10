using System.Collections.Concurrent;

namespace ByggepladsSafety.Api.Services;

public sealed record ActiveBreachState(
    Guid IncidentId,
    string DeviceId,
    string BeaconId,
    Guid? WorkerId,
    string WorkerName,
    DateTimeOffset StartedAt,
    int? InitialRssi);

/// <summary>
/// Tracks live zone breaches in memory between BREACH_START and BREACH_END
/// so Incidents receives a single immutable INSERT on BREACH_END.
/// </summary>
public sealed class ActiveBreachTracker
{
    private readonly ConcurrentDictionary<string, ActiveBreachState> activeBreaches =
        new(StringComparer.OrdinalIgnoreCase);

    public ActiveBreachState Start(
        string deviceId,
        string beaconId,
        Guid? workerId,
        string workerName,
        DateTimeOffset startedAt,
        int? rssi)
    {
        var key = BuildKey(deviceId, beaconId);
        var state = activeBreaches.AddOrUpdate(
            key,
            _ => new ActiveBreachState(
                Guid.NewGuid(),
                deviceId,
                beaconId,
                workerId,
                workerName,
                startedAt,
                rssi),
            (_, existing) => existing);
        return state;
    }

    public bool TryComplete(string deviceId, string beaconId, out ActiveBreachState? state)
    {
        if (activeBreaches.TryRemove(BuildKey(deviceId, beaconId), out var removed))
        {
            state = removed;
            return true;
        }

        state = null;
        return false;
    }

    public bool TryCompleteLatestForDevice(string deviceId, out ActiveBreachState? state)
    {
        var prefix = $"{deviceId.Trim()}::";
        var latest = activeBreaches
            .Where(kvp => kvp.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(kvp => kvp.Value.StartedAt)
            .Select(kvp => kvp.Key)
            .FirstOrDefault();

        if (latest is not null && activeBreaches.TryRemove(latest, out var removed))
        {
            state = removed;
            return true;
        }

        state = null;
        return false;
    }

    private static string BuildKey(string deviceId, string beaconId) =>
        $"{deviceId.Trim()}::{beaconId.Trim()}";
}
