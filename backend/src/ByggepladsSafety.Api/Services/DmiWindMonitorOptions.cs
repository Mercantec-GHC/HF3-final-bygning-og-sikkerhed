namespace ByggepladsSafety.Api.Services;

public sealed class DmiWindMonitorOptions
{
    public const string SectionName = "DmiWind";

    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "https://dmigw.govcloud.dk/v2/metObs/collections/observation/items";
    public string StationId { get; set; } = string.Empty;
    public string ParameterId { get; set; } = "wind_speed";
    public string ApiKey { get; set; } = string.Empty;
    public string ApiKeyHeaderName { get; set; } = "X-Gravitee-Api-Key";
    public int PollIntervalSeconds { get; set; } = 300;
}
