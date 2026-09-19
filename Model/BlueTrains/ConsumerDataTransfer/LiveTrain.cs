namespace Model.BlueTrains.ConsumerDataTransfer;

public class LiveTrain
{
    public int Id { get; set; }
    public string TrainNumber { get; set; }

    //A service day label ("2026-09-07"), not an instant — the day a run belongs to, which is
    //not the same as the calendar day its late-night stops fall on.
    public string ServiceDate { get; set; }

    public TrainLine? Line { get; set; }
    public string HeadSign { get; set; }
    public string VehicleId { get; set; }
    public bool IsCancelled { get; set; }

    //When the agency measured this, and whether we think it is still current. Stored
    //predictions have no natural expiry, so without these a dead poller looks healthy.
    public DateTime FeedTimestamp { get; set; }
    public bool IsStale { get; set; }

    //Stops the train has ALREADY SERVED are absent — the feed drops them, and inventing
    //rows for them would mean publishing delays never actually observed. Merge against
    //Train/{id} for the full timetable.
    public List<LiveTrainStop> Stops { get; set; } = new();
}
