using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Services;
using Lib.Net.Http.WebPush;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("SafetyDb")
    ?? throw new InvalidOperationException("Connection string 'SafetyDb' is not configured.");

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString));
builder.Services.Configure<WebPushOptions>(builder.Configuration.GetSection(WebPushOptions.SectionName));
builder.Services.AddSingleton<PushServiceClient>();
builder.Services.AddScoped<WebPushNotificationService>();
builder.Services.AddSingleton<TotpPinService>();
builder.Services.AddHostedService<HeartbeatMonitorService>();

builder.Services.AddControllers();
builder.Services.AddSignalR();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

// Apply pending migrations for the local validation run.
await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapControllers();
app.MapHub<ByggepladsSafety.Api.Hubs.SafetyHub>("/hubs/safety");

app.Run();

public partial class Program { }
