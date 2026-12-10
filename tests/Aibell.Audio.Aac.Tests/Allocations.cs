namespace Aibell.Audio.Aac.Tests;

/// <summary>Measures what a piece of steady-state work allocates on the calling thread.</summary>
internal static class Allocations
{
    /// <summary>
    /// The fewest bytes <paramref name="body"/> allocates in up to <paramref name="attempts"/> runs (stopping at a run that allocates nothing).
    /// The runtime now and then allocates on the thread while it promotes or patches code that is running (seen as a stray 1.5 KB in loops
    /// that allocate nothing themselves); a real per-call allocation shows in every run.
    /// </summary>
    public static long Least(Action body, int attempts = 3)
    {
        long least = long.MaxValue;
        for (int i = 0; i < attempts && least > 0; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            body();
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return least;
    }
}
