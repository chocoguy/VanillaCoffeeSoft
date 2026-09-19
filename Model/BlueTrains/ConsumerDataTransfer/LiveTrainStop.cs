namespace Model.BlueTrains.ConsumerDataTransfer;

public class LiveTrainStop
{
    public int StationId { get; set; }
    public string StationName { get; set; }

    //Dense 1..N over the whole run, matching TrainStop.StopNumber, so a client can line
    //these up with the schedule it already has. The GTFS sequence is non-contiguous.
    public int StopNumber { get; set; }

    public DateTime ScheduledTime { get; set; }

    //Never earlier than ScheduledTime: a commuter train does not leave an intermediate stop
    //before its published time, and showing "3 min early" leaves riders on the platform.
    //DelaySeconds keeps the raw signed measurement — 14% of observations run negative.
    public DateTime? PredictedTime { get; set; }
    public int? DelaySeconds { get; set; }

    public bool IsSkipped { get; set; }

    //True when this came from carrying a neighbouring stop's delay forward rather than from
    //a value the feed actually published for this stop.
    public bool IsEstimated { get; set; }
}
