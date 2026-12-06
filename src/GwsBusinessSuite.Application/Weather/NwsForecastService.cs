using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Application.Weather;

// Overwatch's weather-on-zoom panel. Free, no API key (same api.weather.gov origin and
// User-Agent requirement as NwsAlertsService - see its own comment for why this has to be
// server-side, not a client-side fetch()). NWS's own three-step lookup: a lat/lon resolves to a
// forecast office grid cell via /points, which hands back both a forecast URL and an
// observationStations URL - the latter is a ranked list of real weather stations near that
// point, whose nearest one's own /observations/latest gives real current conditions (the
// forecast endpoint alone only ever gives forecast periods, never "what it's doing right now").
public sealed class NwsForecastService(HttpClient httpClient, IMemoryCache cache, ILogger<NwsForecastService> logger) : INwsForecastService
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);

    public async Task<WeatherSnapshot?> GetSnapshotAsync(double latitude, double longitude, CancellationToken cancellationToken = default)
    {
        // NWS covers the US and its territories only; elsewhere it answers 404 (06-12-26: 746 warnings
        // for a map centred at 20,0).
        if (!InNwsCoverage(latitude, longitude)) return null;
        // Rounded to ~1km - weather doesn't vary meaningfully at finer resolution than this, and
        // it keeps a small pan/zoom from re-querying NWS on every single settle.
        var cacheKey = $"weather:nws:snapshot:{latitude.ToString("F2", CultureInfo.InvariantCulture)},{longitude.ToString("F2", CultureInfo.InvariantCulture)}";
        if (cache.TryGetValue(cacheKey, out WeatherSnapshot? cached))
        {
            return cached;
        }

        var snapshot = await FetchSnapshotAsync(latitude, longitude, cancellationToken);
        if (snapshot is not null)
        {
            cache.Set(cacheKey, snapshot, CacheDuration);
        }
        return snapshot;
    }

    public async Task<IReadOnlyList<HourlyForecastPeriod>> GetHourlyAsync(double latitude, double longitude, CancellationToken cancellationToken = default)
    {
        var cacheKey = $"weather:nws:hourly:{latitude.ToString("F2", CultureInfo.InvariantCulture)},{longitude.ToString("F2", CultureInfo.InvariantCulture)}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<HourlyForecastPeriod>? cached) && cached is not null)
        {
            return cached;
        }

        var hours = await FetchHourlyAsync(latitude, longitude, cancellationToken);
        if (hours.Count > 0)
        {
            // NWS issues hourly grids roughly hourly; half that keeps the scrubber current.
            cache.Set(cacheKey, hours, TimeSpan.FromMinutes(30));
        }
        return hours;
    }

    private async Task<IReadOnlyList<HourlyForecastPeriod>> FetchHourlyAsync(double latitude, double longitude, CancellationToken cancellationToken)
    {
        try
        {
            var lat = latitude.ToString(CultureInfo.InvariantCulture);
            var lon = longitude.ToString(CultureInfo.InvariantCulture);
            var pointResponse = await httpClient.GetAsync($"points/{lat},{lon}", cancellationToken);
            if (!pointResponse.IsSuccessStatusCode)
            {
                return []; // 404 outside NWS coverage is routine, not a failure worth a warning.
            }
            var pointRoot = JsonNode.Parse(await pointResponse.Content.ReadAsStringAsync(cancellationToken));
            var hourlyUrl = pointRoot?["properties"]?["forecastHourly"]?.GetValue<string>();
            if (hourlyUrl is null)
            {
                return [];
            }

            var hourlyResponse = await httpClient.GetAsync(hourlyUrl, cancellationToken);
            hourlyResponse.EnsureSuccessStatusCode();
            var hourlyRoot = JsonNode.Parse(await hourlyResponse.Content.ReadAsStringAsync(cancellationToken));
            var periods = hourlyRoot?["properties"]?["periods"]?.AsArray();
            if (periods is null)
            {
                return [];
            }

            var hours = new List<HourlyForecastPeriod>();
            foreach (var period in periods)
            {
                if (period is null
                    || !DateTimeOffset.TryParse(period["startTime"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
                    || !DateTimeOffset.TryParse(period["endTime"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
                    || period["temperature"]?.GetValue<double?>() is not { } temperature)
                {
                    continue;
                }

                hours.Add(new HourlyForecastPeriod(
                    start.ToUniversalTime(),
                    end.ToUniversalTime(),
                    temperature,
                    period["probabilityOfPrecipitation"]?["value"]?.GetValue<int?>(),
                    period["shortForecast"]?.GetValue<string>() ?? "",
                    period["windSpeed"]?.GetValue<string>() ?? "",
                    period["windDirection"]?.GetValue<string>() ?? ""));
            }
            return hours;
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning(ex, "NWS hourly forecast lookup failed for {Latitude},{Longitude}.", latitude, longitude);
            return [];
        }
    }

    private async Task<WeatherSnapshot?> FetchSnapshotAsync(double latitude, double longitude, CancellationToken cancellationToken)
    {
        try
        {
            var lat = latitude.ToString(CultureInfo.InvariantCulture);
            var lon = longitude.ToString(CultureInfo.InvariantCulture);
            var pointResponse = await httpClient.GetAsync($"points/{lat},{lon}", cancellationToken);
            // 404: outside NWS coverage (the US and its territories); not a failure, so no warning
            // (20-11-26: views over Africa or the open sea logged one per move).
            if (pointResponse.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            pointResponse.EnsureSuccessStatusCode();
            var pointRoot = JsonNode.Parse(await pointResponse.Content.ReadAsStringAsync(cancellationToken));
            var properties = pointRoot?["properties"];
            var forecastUrl = properties?["forecast"]?.GetValue<string>();
            var stationsUrl = properties?["observationStations"]?.GetValue<string>();
            if (forecastUrl is null)
            {
                return null;
            }

            var forecastResponse = await httpClient.GetAsync(forecastUrl, cancellationToken);
            forecastResponse.EnsureSuccessStatusCode();
            var forecastRoot = JsonNode.Parse(await forecastResponse.Content.ReadAsStringAsync(cancellationToken));
            var period = forecastRoot?["properties"]?["periods"]?.AsArray().FirstOrDefault();
            if (period is null)
            {
                return null;
            }

            var (currentTemperature, currentConditions) = stationsUrl is null
                ? (null, null)
                : await TryFetchCurrentConditionsAsync(stationsUrl, cancellationToken);

            return new WeatherSnapshot(
                CurrentTemperatureFahrenheit: currentTemperature,
                CurrentConditions: currentConditions,
                ForecastTemperatureFahrenheit: period["temperature"]!.GetValue<double>(),
                ShortForecast: period["shortForecast"]?.GetValue<string>() ?? "",
                DetailedForecast: period["detailedForecast"]?.GetValue<string>() ?? "",
                WindSpeed: period["windSpeed"]?.GetValue<string>() ?? "",
                WindDirection: period["windDirection"]?.GetValue<string>() ?? "",
                ChanceOfPrecipitationPercent: period["probabilityOfPrecipitation"]?["value"]?.GetValue<int?>());
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            logger.LogDebug(ex, "NWS has no forecast for {Latitude},{Longitude} (outside its grid).", latitude, longitude);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException)
        {
            logger.LogWarning(ex, "NWS forecast lookup failed for {Latitude},{Longitude}.", latitude, longitude);
            return null;
        }
    }

    // The lower 48, Alaska, Hawaii, Puerto Rico and the Virgin Islands, and Guam and the Marianas.
    public static bool InNwsCoverage(double latitude, double longitude) =>
        (latitude is >= 24 and <= 50 && longitude is >= -125.5 and <= -66)
        || (latitude is >= 51 and <= 72 && (longitude is >= -180 and <= -129 || longitude >= 172))
        || (latitude is >= 18.5 and <= 22.5 && longitude is >= -161 and <= -154)
        || (latitude is >= 17.5 and <= 18.7 && longitude is >= -68 and <= -64.5)
        || (latitude is >= 13 and <= 21 && longitude is >= 144 and <= 146.5);

    // A missing/stale observation station is routine (NWS stations do go offline) and should
    // never sink the whole snapshot - the forecast half is always far more reliably available.
    private async Task<(double? Temperature, string? Conditions)> TryFetchCurrentConditionsAsync(string stationsUrl, CancellationToken cancellationToken)
    {
        try
        {
            var stationsResponse = await httpClient.GetAsync(stationsUrl, cancellationToken);
            stationsResponse.EnsureSuccessStatusCode();
            var stationsRoot = JsonNode.Parse(await stationsResponse.Content.ReadAsStringAsync(cancellationToken));
            var stationId = stationsRoot?["features"]?.AsArray().FirstOrDefault()?["properties"]?["stationIdentifier"]?.GetValue<string>();
            if (stationId is null)
            {
                return (null, null);
            }

            var obsResponse = await httpClient.GetAsync($"stations/{stationId}/observations/latest", cancellationToken);
            obsResponse.EnsureSuccessStatusCode();
            var obsRoot = JsonNode.Parse(await obsResponse.Content.ReadAsStringAsync(cancellationToken));
            var obsProperties = obsRoot?["properties"];
            var celsius = obsProperties?["temperature"]?["value"]?.GetValue<double?>();
            var conditions = obsProperties?["textDescription"]?.GetValue<string>();
            var fahrenheit = celsius.HasValue ? celsius.Value * 9.0 / 5.0 + 32.0 : (double?)null;
            return (fahrenheit, conditions);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException)
        {
            logger.LogWarning(ex, "NWS current-observations lookup failed for station list {StationsUrl}.", stationsUrl);
            return (null, null);
        }
    }
}
