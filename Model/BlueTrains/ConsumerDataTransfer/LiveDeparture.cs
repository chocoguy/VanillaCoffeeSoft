namespace Model.BlueTrains.ConsumerDataTransfer;

//One row of a station departure board: the schedule always, live values when the train is
//being tracked.
public class LiveDeparture
{
    public int TrainId { get; set; }
    public string TrainNumber { get; set; }
    public TrainLine? Line { get; set; }
    public string HeadSign { get; set; }

    public DateTime ScheduledTime { get; set; }
    public DateTime? PredictedTime { get; set; }
    public int? DelaySeconds { get; set; }

    public bool IsCancelled { get; set; }
    public bool IsSkipped { get; set; }
    public bool IsEstimated { get; set; }

    //False means the feed says nothing about this train — it has already served this stop,
    //or it is not being tracked. It does NOT mean "on time".
    public bool IsTracked { get; set; }
}
