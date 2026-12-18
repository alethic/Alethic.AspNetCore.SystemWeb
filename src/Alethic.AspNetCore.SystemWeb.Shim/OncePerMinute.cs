using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// Lets a line that may come again and again be logged at most once a minute, and counts the times it was not. Throws nothing,
/// and takes no lock, so that a thread with an interrupt still to come can ask too.
/// </summary>
sealed class OncePerMinute
{

    static readonly long Minute = Stopwatch.Frequency * 60;

    // when the line was last logged, by the Stopwatch; long.MinValue for never
    long last = long.MinValue;
    int unlogged;

    /// <summary>
    /// Whether the line is to be logged now: the first time, and once a minute has gone by since it last was. If it is,
    /// <paramref name="skipped"/> says how many times it was not since then; if not, this time is counted.
    /// </summary>
    public bool IsDue(out int skipped)
    {
        var now = Stopwatch.GetTimestamp();
        var then = Interlocked.Read(ref last);
        if ((then == long.MinValue || now - then >= Minute) && Interlocked.CompareExchange(ref last, now, then) == then)
        {
            skipped = Interlocked.Exchange(ref unlogged, 0);
            return true;
        }

        Interlocked.Increment(ref unlogged);
        skipped = 0;
        return false;
    }

    /// <summary>
    /// What a line ends with that says how many like it were not logged, if any were: nothing if none.
    /// </summary>
    public static string Since(int skipped) =>
        skipped == 0 ? "" : " " + skipped.ToString(CultureInfo.InvariantCulture) + " more since the last line like this.";

}
