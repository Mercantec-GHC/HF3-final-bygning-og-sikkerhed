using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;

namespace ByggepladsSafety.Api.Middleware;

public sealed class HmacAuthenticationMiddleware
{
    private const int AllowedTimestampSkewSeconds = 5;
    private const int MaximumBodyBytes = 64 * 1024;
    private const string DeviceIdHeader = "X-Device-Id";
    private const string TimestampHeader = "X-Timestamp";
    private const string SignatureHeader = "X-Signature";
    private readonly RequestDelegate next;
    private readonly bool requireHmac;
    private readonly byte[]? sharedSecret;
    private readonly ILogger<HmacAuthenticationMiddleware> logger;

    public HmacAuthenticationMiddleware(
        RequestDelegate next,
        IConfiguration configuration,
        IHostEnvironment environment,
        ILogger<HmacAuthenticationMiddleware> logger)
    {
        this.next = next;
        this.logger = logger;
        requireHmac = configuration.GetValue<bool?>("Security:RequireHmac")
            ?? !environment.IsDevelopment();

        var secret = configuration["Security:HmacSharedSecret"];
        if (requireHmac && string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException(
                "Security:RequireHmac is enabled, but Security:HmacSharedSecret is not configured.");
        }

        sharedSecret = string.IsNullOrWhiteSpace(secret) ? null : Encoding.UTF8.GetBytes(secret);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!requireHmac || !IsProtectedArduinoRequest(context.Request))
        {
            await next(context);
            return;
        }

        if (!TryGetSingleHeader(context.Request, DeviceIdHeader, out var deviceId)
            || string.IsNullOrWhiteSpace(deviceId)
            || !string.Equals(deviceId, deviceId.Trim(), StringComparison.Ordinal))
        {
            await RejectUnauthorizedAsync(context, "Missing or invalid device identifier.");
            return;
        }

        if (!TryGetSingleHeader(context.Request, TimestampHeader, out var timestampText)
            || !long.TryParse(timestampText, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp)
            || timestamp < 0)
        {
            await RejectUnauthorizedAsync(context, "Missing or invalid request timestamp.");
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (timestamp < now - AllowedTimestampSkewSeconds || timestamp > now + AllowedTimestampSkewSeconds)
        {
            await RejectUnauthorizedAsync(context, "Request timestamp is outside the allowed 5-second window.");
            return;
        }

        if (IsDeviceStateRequest(context.Request)
            && !string.Equals(GetDeviceIdFromStatePath(context.Request), deviceId, StringComparison.OrdinalIgnoreCase))
        {
            await RejectUnauthorizedAsync(context, "Device identifier does not match the requested device state.");
            return;
        }

        if (!TryGetSingleHeader(context.Request, SignatureHeader, out var signatureText)
            || !TryDecodeSignature(signatureText, out var suppliedSignature))
        {
            await RejectUnauthorizedAsync(context, "Missing or invalid request signature.");
            return;
        }

        byte[] body;
        try
        {
            body = await ReadBodyAsync(context.Request, context.RequestAborted);
        }
        catch (BodyTooLargeException)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            await context.Response.WriteAsJsonAsync(
                new { message = "Signed request body exceeds the 64 KiB limit." },
                context.RequestAborted);
            return;
        }

        var canonical = Encoding.UTF8.GetBytes($"{deviceId}:{timestampText}:");
        var canonicalBytes = new byte[canonical.Length + body.Length];
        canonical.CopyTo(canonicalBytes, 0);
        body.CopyTo(canonicalBytes, canonical.Length);
        var expectedSignature = HMACSHA256.HashData(sharedSecret!, canonicalBytes);

        if (!CryptographicOperations.FixedTimeEquals(expectedSignature, suppliedSignature))
        {
            await RejectUnauthorizedAsync(context, "Request signature is invalid.");
            return;
        }

        await next(context);
    }

    private static bool IsProtectedArduinoRequest(HttpRequest request)
    {
        return (request.Method.Equals(HttpMethods.Post, StringComparison.OrdinalIgnoreCase)
                && string.Equals(request.Path.Value, "/api/telemetry/event", StringComparison.OrdinalIgnoreCase))
            || IsDeviceStateRequest(request);
    }

    private static bool IsDeviceStateRequest(HttpRequest request)
    {
        if (!request.Method.Equals(HttpMethods.Get, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments is { Length: 4 }
            && segments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
            && segments[1].Equals("devices", StringComparison.OrdinalIgnoreCase)
            && segments[2].Length > 0
            && segments[3].Equals("state", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetDeviceIdFromStatePath(HttpRequest request)
    {
        var segments = request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments is { Length: 4 } ? segments[2] : null;
    }

    private static bool TryGetSingleHeader(HttpRequest request, string headerName, out string value)
    {
        value = string.Empty;
        StringValues values = request.Headers[headerName];
        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
        {
            return false;
        }

        value = values[0]!;
        return true;
    }

    private static bool TryDecodeSignature(string signature, out byte[] decoded)
    {
        decoded = Array.Empty<byte>();
        if (signature.Length != 64)
        {
            return false;
        }

        try
        {
            decoded = Convert.FromHexString(signature);
            return decoded.Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static async Task<byte[]> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > MaximumBodyBytes)
        {
            throw new BodyTooLargeException();
        }

        request.EnableBuffering();
        request.Body.Position = 0;
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int bytesRead;
        while ((bytesRead = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + bytesRead > MaximumBodyBytes)
            {
                throw new BodyTooLargeException();
            }

            await buffer.WriteAsync(chunk.AsMemory(0, bytesRead), cancellationToken);
        }

        request.Body.Position = 0;
        return buffer.ToArray();
    }

    private async Task RejectUnauthorizedAsync(HttpContext context, string reason)
    {
        logger.LogWarning("Rejected unsigned or invalid HMAC request for {Path}: {Reason}",
            context.Request.Path, reason);

        var deviceId = context.Request.Headers[DeviceIdHeader].FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            deviceId = "UNKNOWN-DEVICE";
        }

        try
        {
            var db = context.RequestServices.GetRequiredService<AppDbContext>();
            db.Incidents.Add(new Incident
            {
                Id = Guid.NewGuid(),
                DeviceId = deviceId.Length <= 100 ? deviceId : deviceId[..100],
                EventType = "SECURITY_HMAC_REJECTED",
                Status = "DETECTED",
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(context.RequestAborted);
        }
        catch (DbUpdateException exception)
        {
            logger.LogError(exception, "Could not persist rejected HMAC audit event for {DeviceId}.", deviceId);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { message = reason }, context.RequestAborted);
    }

    private sealed class BodyTooLargeException : Exception;
}
