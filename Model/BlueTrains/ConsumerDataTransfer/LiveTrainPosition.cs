namespace Model.BlueTrains.ConsumerDataTransfer;

//Where a train is RIGHT NOW. Unlike LiveTrain this is never stored: the positions feed is
//fetched on demand and answered straight out, because a position is worthless a minute later.
public class LiveTrainPosition
{
    //Run.RunId, so a client can pair a map pin with Train/{id} and Train/{id}/Live.
    public int TrainId { get; set; }

    //TEXT, never an int: the feed carries 'MX01', 'UNRAV01' and 'BV..' alongside '702'.
    public string TrainNumber { get; set; }

    //A service day label ("2026-09-07"), not an instant. Empty when the feed omits
    //start_date, which it may — unlike trip updates, nothing here needs it to compute a delay.
    public string ServiceDate { get; set; }

    public TrainLine? Line { get; set; }
    public string HeadSign { get; set; }
    public string VehicleId { get; set; }

    public double Lat { get; set; }
    public double Lon { get; set; }

    //Both optional in the feed, and both float there — never narrow these to int.
    //Speed is metres per second when Metra publishes it at all.
    public double? Bearing { get; set; }
    public double? SpeedMetersPerSecond { get; set; }

    //The stop the train will make next. Metra's positions feed carries no
    //current_stop_sequence, current_status or stop_id at all, so this comes from the
    //trip-update predictions the poller already stores: that feed drops stops a train has
    //already served, which makes the lowest remaining one exactly "next".
    //
    //Null at the end of a run, and null when the trip-update feed is not tracking this train
    //— the two realtime feeds do not always carry the same set of trains.
    public int? NextStationId { get; set; }
    public string? NextStationName { get; set; }

    //Dense 1..N over the whole run, matching TrainStop.StopNumber and LiveTrainStop.StopNumber.
    public int? NextStopNumber { get; set; }

    //When the agency measured this position, and whether we still believe it. There is no
    //FeedState row behind this route to consult after the fact, so staleness is derived from
    //the feed's own timestamp.
    public DateTime MeasuredAt { get; set; }
    public bool IsStale { get; set; }
}
