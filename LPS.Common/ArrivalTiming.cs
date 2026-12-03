namespace LPS.UI.Common;

public static class ArrivalTiming
{
    public static int CalculateArrivalDelay(decimal durationSeconds, int numberOfClients)
    {
        if (durationSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(durationSeconds), "Ramp duration must be positive.");
        if (numberOfClients <= 0)
            throw new ArgumentOutOfRangeException(nameof(numberOfClients), "Number of clients must be positive.");
        var secondsPerClient = durationSeconds / numberOfClients;
        if (secondsPerClient > int.MaxValue / 1000m)
            throw new ArgumentOutOfRangeException(nameof(durationSeconds), "The calculated arrival delay exceeds the supported range.");
        var delayMs = decimal.Round(secondsPerClient * 1000m, 0, MidpointRounding.AwayFromZero);
        if (delayMs > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(durationSeconds), "The calculated arrival delay exceeds the supported range.");
        return (int)delayMs;
    }
}
