using System.Net;

namespace Api.Services;

public sealed class UpstreamGateOptions
{
    public required string Name { get; init; }
    public TimeSpan MinInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    public int MaxPerWindow { get; init; }
    public TimeSpan Window { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan Cooldown { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan MaxWindowWait { get; init; } = TimeSpan.FromSeconds(10);
}

public interface IUpstreamRequestGate
{
    string Name { get; }
    bool IsCoolingDown { get; }
    Task<HttpResponseMessage?> SendAsync(HttpClient client, Func<HttpRequestMessage> requestFactory, CancellationToken ct);

    /// Convenience for the common GET-a-relative-url case.
    Task<HttpResponseMessage?> SendAsync(HttpClient client, string relativeUrl, CancellationToken ct);
}

public sealed class UpstreamRequestGate : IUpstreamRequestGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<DateTime> _windowStarts = new();
    private readonly UpstreamGateOptions _options;
    private readonly ILogger<UpstreamRequestGate> _logger;

    private DateTime _lastRequestUtc = DateTime.MinValue;
    private DateTime _cooldownUntilUtc = DateTime.MinValue;

    public UpstreamRequestGate(UpstreamGateOptions options, ILogger<UpstreamRequestGate> logger)
    {
        _options = options;
        _logger = logger;
    }

    public string Name => _options.Name;

    public bool IsCoolingDown => DateTime.UtcNow < _cooldownUntilUtc;

    public Task<HttpResponseMessage?> SendAsync(HttpClient client, string relativeUrl, CancellationToken ct) =>
        SendAsync(client, () => new HttpRequestMessage(HttpMethod.Get, relativeUrl), ct);

    public async Task<HttpResponseMessage?> SendAsync(HttpClient client, Func<HttpRequestMessage> requestFactory, CancellationToken ct)
    {
        if (IsCoolingDown)
        {
            _logger.LogWarning("{Upstream} request skipped: cooling down until {Until:u}", Name, _cooldownUntilUtc);
            return null;
        }

        await _gate.WaitAsync(ct);

        try
        {
            if (IsCoolingDown)
            {
                _logger.LogWarning("{Upstream} request skipped: cooling down until {Until:u}", Name, _cooldownUntilUtc);
                return null;
            }

            if (!await WaitForWindowRoomAsync(ct))
                return null;

            var sinceLast = DateTime.UtcNow - _lastRequestUtc;
            if (sinceLast < _options.MinInterval)
                await Task.Delay(_options.MinInterval - sinceLast, ct);

            var startedAt = DateTime.UtcNow;
            _lastRequestUtc = startedAt;

            if (_options.MaxPerWindow > 0)
                _windowStarts.Enqueue(startedAt);

            using var request = requestFactory();
            var response = await client.SendAsync(request, ct);
            
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                StartCooldown($"{Name} returned 429", RetryAfterOf(response));
            }
            else if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                StartCooldown($"{Name} returned 403 (throttling, or the API key is wrong)", null);
            }

            return response;
        }
        finally
        {
            _gate.Release();
        }
    }

    //Assumes the gate is held.
    private async Task<bool> WaitForWindowRoomAsync(CancellationToken ct)
    {
        if (_options.MaxPerWindow <= 0)
            return true;
        var slack = TimeSpan.FromMilliseconds(15);
        var deadline = DateTime.UtcNow + _options.MaxWindowWait;
        
        while (true)
        {
            var now = DateTime.UtcNow;
            EvictExpired(now);

            if (_windowStarts.Count < _options.MaxPerWindow)
                return true;

            var readyAt = _windowStarts.Peek() + _options.Window + slack;

            if (readyAt > deadline)
            {
                _logger.LogWarning(
                    "{Upstream} request refused: {Count}/{Max} used in the last {Window}, and room is {Wait} away",
                    Name, _windowStarts.Count, _options.MaxPerWindow, _options.Window, readyAt - now);
                return false;
            }

            var wait = readyAt - now;

            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
        }
    }

    private void EvictExpired(DateTime utcNow)
    {
        var cutoff = utcNow - _options.Window;

        while (_windowStarts.Count > 0 && _windowStarts.Peek() <= cutoff)
            _windowStarts.Dequeue();
    }

    private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
    {
        var delta = response.Headers.RetryAfter?.Delta;

        if (delta.HasValue)
            return delta;

        var date = response.Headers.RetryAfter?.Date;
        return date.HasValue ? date.Value.UtcDateTime - DateTime.UtcNow : null;
    }

    private void StartCooldown(string reason, TimeSpan? retryAfter)
    {
        var cooldown = retryAfter is { } r && r > TimeSpan.Zero ? r : _options.Cooldown;

        _cooldownUntilUtc = DateTime.UtcNow + cooldown;
        _logger.LogWarning("{Reason}; pausing {Upstream} requests until {Until:u}", reason, Name, _cooldownUntilUtc);
    }
}
