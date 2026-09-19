namespace Model.BlueTrains.ConsumerDataTransfer;

public class LiveStatus
{
    public List<LiveFeedStatus> Feeds { get; set; } = new();
}

public class LiveFeedStatus
{
    public string Feed { get; set; }

    public DateTime? LastSuccess { get; set; }
    public DateTime? FeedTimestamp { get; set; }

    //Seconds since the agency's own header timestamp — the honest measure of how old the
    //data is, as opposed to how recently we asked for it.
    public long? AgeSeconds { get; set; }

    public int? EntityCount { get; set; }
    public int? UnresolvedCount { get; set; }
    public int ConsecutiveFailures { get; set; }

    //Two-sided: our polling stopped, or the agency's feed froze. A quiet overnight feed
    //carries zero trips while its header timestamp keeps advancing, and that is NOT stale.
    public bool IsStale { get; set; }
}
