using System.Globalization;
using System.Threading.RateLimiting;
using ByggepladsSafety.Api.Authentication;
using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Middleware;
using ByggepladsSafety.Api.Services;
using Lib.Net.Http.WebPush;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("SafetyDb");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "ConnectionStrings:SafetyDb is not configured. Set it with user secrets, an environment variable, or appsettings.Local.json.");
}

if (args is ["--migrate"])
{
    await DatabaseSetup.MigrateAsync(connectionString, builder.Configuration);
    return;
}

var requireHmac = builder.Configuration.GetValue<bool?>("Security:RequireHmac")
    ?? !builder.Environment.IsDevelopment();
var operatorApiKey = builder.Configuration["Security:OperatorApiKey"];
if (!builder.Environment.IsDevelopment() && string.IsNullOrWhiteSpace(operatorApiKey))
{
    throw new InvalidOperationException(
        "Security:OperatorApiKey is not configured for the production environment.");
}
if (requireHmac && string.IsNullOrWhiteSpace(builder.Configuration["Security:HmacSharedSecret"]))
{
    throw new InvalidOperationException(
        "Security:RequireHmac is enabled, but Security:HmacSharedSecret is not configured.");
}

builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.Configure<WebPushOptions>(builder.Configuration.GetSection(WebPushOptions.SectionName));
builder.Services.AddSingleton<PushServiceClient>();
builder.Services.AddScoped<WebPushNotificationService>();
builder.Services.AddSingleton<TotpPinService>();
builder.Services.AddHostedService<HeartbeatMonitorService>();
builder.Services.Configure<DmiWindMonitorOptions>(builder.Configuration.GetSection(DmiWindMonitorOptions.SectionName));
builder.Services.AddHttpClient("DmiWind");
builder.Services.AddHostedService<DmiWindMonitorService>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("CheckIn", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.OnRejected = async (context, cancellationToken) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers["Retry-After"] =
                Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }

        await context.HttpContext.Response.WriteAsJsonAsync(
            new { message = "Too many check-in attempts. Try again later." },
            cancellationToken);
    };
});

builder.Services.AddAuthentication("OperatorKey")
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, OperatorKeyAuthenticationHandler>(
        "OperatorKey",
        _ => { });
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Operator", policy =>
    {
        policy.AddAuthenticationSchemes("OperatorKey");
        policy.RequireRole("Operator");
    });
    options.AddPolicy("WorkerOrOperator", policy =>
    {
        policy.AddAuthenticationSchemes("OperatorKey");
        policy.RequireRole("Operator", "Worker");
    });
});

builder.Services.AddControllers();
builder.Services.AddSignalR();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseMiddleware<HmacAuthenticationMiddleware>();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/healthz", async (AppDbContext db, CancellationToken cancellationToken) =>
    await db.Database.CanConnectAsync(cancellationToken)
        ? Results.Ok()
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
app.MapControllers();
app.MapHub<ByggepladsSafety.Api.Hubs.SafetyHub>("/hubs/safety");

app.Run();

public partial class Program { }
