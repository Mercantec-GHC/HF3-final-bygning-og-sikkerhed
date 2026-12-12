using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace ByggepladsSafety.Api.Services;

public sealed record HelmetDefinition(string Name, string BleBeaconUuid);

public static class HelmetCatalog
{
    public static readonly IReadOnlyList<HelmetDefinition> All =
    [
        new("Hjelm 1", "f7826da6-4fa2-4e98-8024-bc5b71e0893e"),
        new("Hjelm 2", "f7826da6-4fa2-4e98-8024-bc5b71e0893f"),
        new("Hjelm 3", "f7826da6-4fa2-4e98-8024-bc5b71e08940")
    ];

    public static bool TryResolveUuid(string? input, out string bleBeaconUuid)
    {
        bleBeaconUuid = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var trimmed = input.Trim();
        if (Guid.TryParse(trimmed, out var parsedGuid))
        {
            bleBeaconUuid = parsedGuid.ToString("D");
            return true;
        }

        var normalized = trimmed.Replace("-", " ", StringComparison.Ordinal).Trim();
        foreach (var helmet in All)
        {
            if (string.Equals(helmet.Name, normalized, StringComparison.OrdinalIgnoreCase))
            {
                bleBeaconUuid = helmet.BleBeaconUuid;
                return true;
            }
        }

        if (normalized is "1" or "WORKER 01" or "WORKER 1" or "WORKERTAG")
        {
            bleBeaconUuid = All[0].BleBeaconUuid;
            return true;
        }
        if (normalized is "2" or "WORKER 02" or "WORKER 2")
        {
            bleBeaconUuid = All[1].BleBeaconUuid;
            return true;
        }
        if (normalized is "3" or "WORKER 03" or "WORKER 3")
        {
            bleBeaconUuid = All[2].BleBeaconUuid;
            return true;
        }

        return false;
    }

    public static string GetDisplayName(string? bleBeaconUuid)
    {
        if (string.IsNullOrWhiteSpace(bleBeaconUuid))
        {
            return "–";
        }

        var match = All.FirstOrDefault(item =>
            string.Equals(item.BleBeaconUuid, bleBeaconUuid.Trim(), StringComparison.OrdinalIgnoreCase));
        return match?.Name ?? bleBeaconUuid;
    }

    public static bool IsPlaceholderName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return true;
        }

        return All.Any(item => string.Equals(item.Name, fullName.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static async Task SeedAsync(AppDbContext db, CancellationToken cancellationToken = default)
    {
        var existingUuids = await db.Workers
            .Select(worker => worker.BleBeaconUuid.ToLower())
            .ToListAsync(cancellationToken);

        var added = false;
        foreach (var helmet in All)
        {
            if (!existingUuids.Contains(helmet.BleBeaconUuid.ToLowerInvariant()))
            {
                db.Workers.Add(new Worker
                {
                    Id = Guid.NewGuid(),
                    FullName = helmet.Name,
                    BleBeaconUuid = helmet.BleBeaconUuid
                });
                added = true;
            }
        }

        if (added)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }
}
