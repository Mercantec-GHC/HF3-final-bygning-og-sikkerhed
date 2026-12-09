using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ByggepladsSafety.Api.Controllers;

[ApiController]
[Route("api/devices")]
public sealed class DevicesController : ControllerBase
{
    private static readonly TimeSpan OfflineThreshold = TimeSpan.FromSeconds(15);
    private readonly AppDbContext db;

    public DevicesController(AppDbContext db)
    {
        this.db = db;
    }

    [Authorize(Policy = "Operator")]
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<DeviceStatusResponse>>> GetDevices(
        CancellationToken cancellationToken)
    {
        var devices = await db.DeviceStates
            .AsNoTracking()
            .OrderBy(state => state.DeviceId)
            .ToListAsync(cancellationToken);

        return Ok(devices.Select(ToResponse).ToList());
    }

    [HttpGet("{id}/state")]
    public async Task<ActionResult<DeviceStateResponse>> GetState(
        string id,
        CancellationToken cancellationToken)
    {
        var device = await db.DeviceStates.SingleOrDefaultAsync(
            state => state.DeviceId == id,
            cancellationToken);
        if (device is null)
        {
            return NotFound(new { message = "Device state has not been reported yet." });
        }

        var isOnline = DateTimeOffset.UtcNow - device.LastSeenAt <= OfflineThreshold;
        var command = device.PendingCommand;
        if (command == "CLEAR_ALARM")
        {
            device.PendingCommand = "NONE";
            await db.SaveChangesAsync(cancellationToken);
        }

        return Ok(new DeviceStateResponse(
            device.AlarmActive,
            device.ZoneState,
            command,
            isOnline,
            device.LastSeenAt));
    }

    private static DeviceStatusResponse ToResponse(DeviceState state)
    {
        var isOnline = DateTimeOffset.UtcNow - state.LastSeenAt <= OfflineThreshold;
        return new DeviceStatusResponse(
            state.DeviceId,
            state.ZoneState,
            state.AlarmActive,
            state.PendingCommand,
            state.LastTemperature,
            state.LastHumidity,
            state.LastSeenAt,
            isOnline);
    }
}

public sealed record DeviceStateResponse(
    bool AlarmActive,
    string ZoneState,
    string Command,
    bool IsOnline,
    DateTimeOffset LastSeenAt);

public sealed record DeviceStatusResponse(
    string DeviceId,
    string ZoneState,
    bool AlarmActive,
    string PendingCommand,
    double? LastTemperature,
    double? LastHumidity,
    DateTimeOffset LastSeenAt,
    bool IsOnline);
