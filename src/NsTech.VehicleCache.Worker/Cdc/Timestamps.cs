using System.Globalization;
using System.Text.RegularExpressions;

namespace NsTech.VehicleCache.Worker.Cdc;

/// <summary>Debezium timestamptz text to microseconds since the Unix epoch; comparing the text would be wrong (ADR-0002).</summary>
public static partial class Timestamps
{
    [GeneratedRegex(@"^([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})(?:\.([0-9]{1,6}))?Z$")]
    private static partial Regex Format();

    public static long ToUnixMicros(string iso)
    {
        var match = Format().Match(iso);
        if (!match.Success)
            throw new FormatException($"Timestamp '{iso}' is not yyyy-MM-ddTHH:mm:ss[.ffffff]Z.");

        var seconds = DateTime.ParseExact(match.Groups[1].Value, "yyyy-MM-dd'T'HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        var fraction = match.Groups[2].Success ? int.Parse(match.Groups[2].Value.PadRight(6, '0'), CultureInfo.InvariantCulture) : 0;
        return (seconds - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond + fraction;
    }
}
