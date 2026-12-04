namespace Vodia.Cti.Core.Connection;

/// <summary>
/// Exponential back-off with "equal jitter": delay = d/2 + random(0, d/2) where
/// d = min(max, initial * multiplier^attempt). Equal jitter keeps a lower bound so a flapping
/// PBX is never hammered, while still spreading reconnects of many clients after a PBX restart.
/// </summary>
public sealed class ReconnectPolicy
{
    private readonly Random _random;

    public ReconnectPolicy(TimeSpan initial, TimeSpan max, double multiplier = 2.0, Random? random = null)
    {
        if (initial <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(initial));
        if (max < initial) throw new ArgumentOutOfRangeException(nameof(max));
        if (multiplier < 1.0) throw new ArgumentOutOfRangeException(nameof(multiplier));
        Initial = initial;
        Max = max;
        Multiplier = multiplier;
        _random = random ?? Random.Shared;
    }

    public TimeSpan Initial { get; }
    public TimeSpan Max { get; }
    public double Multiplier { get; }

    /// <param name="attempt">0 for the first retry.</param>
    public TimeSpan NextDelay(int attempt)
    {
        if (attempt < 0) attempt = 0;
        var exp = Initial.TotalMilliseconds * Math.Pow(Multiplier, Math.Min(attempt, 30));
        var capped = Math.Min(exp, Max.TotalMilliseconds);
        double jitter;
        lock (_random) jitter = _random.NextDouble();
        return TimeSpan.FromMilliseconds(capped / 2 + jitter * capped / 2);
    }
}
