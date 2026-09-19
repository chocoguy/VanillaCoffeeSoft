using Api.Helpers;
using Google.Protobuf;
using FeedMessage = TransitRealtime.FeedMessage;

namespace Api.WebDataService;

public interface IMetraWebData
{
    Task<bool> GetStaticScheduleZip(string destinationPath, CancellationToken ct = default);
    Task<DateTime?> GetStaticSchedulePublishTime(CancellationToken ct = default);
    Task<FeedMessage?> GetAlerts(CancellationToken ct = default);
    Task<FeedMessage?> GetTripUpdates(CancellationToken ct = default);
    Task<FeedMessage?> GetVehiclePositions(CancellationToken ct = default);
}


public class MetraWebData : IMetraWebData
{
    private readonly ILogger<MetraWebData> _logger;
    private readonly IHttpClientFactory _httpFactory;


    public MetraWebData(ILogger<MetraWebData> logger, IHttpClientFactory httpClientFactory)
    {
        _logger = logger;
        _httpFactory = httpClientFactory;
    }

    public async Task<bool> GetStaticScheduleZip(string destinationPath, CancellationToken ct = default)
    {
        try
        {
            var client = _httpFactory.CreateClient("MetraClientStatic");
            
            using var res = await client.GetAsync("schedule.zip", HttpCompletionOption.ResponseHeadersRead, ct);

            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("Metra schedule.zip returned {StatusCode}", res.StatusCode);
                return false;
            }

            await using var file = File.Create(destinationPath);
            await res.Content.CopyToAsync(file, ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, ex.Message);
            return false;
        }
    }

    public async Task<DateTime?> GetStaticSchedulePublishTime(CancellationToken ct = default)
    {
        try
        {
            var client = _httpFactory.CreateClient("MetraClientStatic");
            using var res = await client.GetAsync("published.txt", ct);

            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("Metra published.txt returned {StatusCode}", res.StatusCode);
                return null;
            }

            var body = await res.Content.ReadAsStringAsync(ct);
            var publishTime = GtfsDateTimeHelper.ParsePublishedTimestamp(body);

            if (publishTime == null)
                _logger.LogWarning("Metra published.txt was unparseable: '{Body}'", body.Trim());

            return publishTime;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, ex.Message);
            return null;
        }
    }

    public Task<FeedMessage?> GetAlerts(CancellationToken ct = default) =>
        GetRealtimeFeed("alerts", ct);

    public Task<FeedMessage?> GetTripUpdates(CancellationToken ct = default) =>
        GetRealtimeFeed("tripUpdates", ct);

    //Served on demand rather than polled: a position is worthless a minute later, so nothing
    //here is stored. MetraPositionFeedCache is what keeps one Metra call serving every phone.
    public Task<FeedMessage?> GetVehiclePositions(CancellationToken ct = default) =>
        GetRealtimeFeed("positions", ct);
    
    private async Task<FeedMessage?> GetRealtimeFeed(string path, CancellationToken ct)
    {
        try
        {
            var client = _httpFactory.CreateClient("MetraClientRealTime");
            using var res = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);

            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("Metra {Path} returned {StatusCode}", path, res.StatusCode);
                return null;
            }

            await using var body = await res.Content.ReadAsStreamAsync(ct);
            return FeedMessage.Parser.ParseFrom(body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidProtocolBufferException ex)
        {
            _logger.LogError(ex, "Metra {Path} returned a payload that is not a GTFS-realtime feed", path);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, ex.Message);
            return null;
        }
    }
}