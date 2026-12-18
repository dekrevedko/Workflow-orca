using System.Diagnostics;

internal static class InvoiceLoad
{
    // A worker takes the next invoice as soon as its last result has been checked.
    // Stop on failure. Never count a partial stage as a successful measurement.
    internal static async Task<int> MeasureAsync(int batches, Func<int, CancellationToken, Task<object>> run,
        Func<int, CancellationToken, Task>? closePeriod)
    {
        int[] limits = [1, 1, 2, 4, 8, 16, 1];
        var first = 1;
        for (var index = 0; index < limits.Length; index++)
        {
            var period = index + 1;
            var phase = index == 0 ? "warmup" : index == limits.Length - 1 ? "recovery" : "ramp";
            var limit = limits[index];
            var count = index == 0 ? 4 : 4 * batches;
            var results = new object[count];
            var timings = new object[count];
            var options = new ParallelOptions { MaxDegreeOfParallelism = limit };
            Program.Record(new { stage = "opening", phase, period, first, count, limit });
            var clock = Stopwatch.StartNew();
            await Parallel.ForEachAsync(Enumerable.Range(0, count), options, async (offset, stop) =>
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TimeSpan.FromMinutes(3));
                var id = first + offset;
                var start = clock.Elapsed.Ticks;
                try
                {
                    results[offset] = await run(id, deadline.Token);
                    timings[offset] = new { id, start, end = clock.Elapsed.Ticks };
                }
                catch (Exception error)
                {
                    Program.Record(new { stage = "error", period, id, start, end = clock.Elapsed.Ticks,
                        exception = error.GetType().Name });
                    throw;
                }
            });
            clock.Stop();
            foreach (var result in results) Program.Record(result);
            Program.Record(new { stage = "timings", period, ticks = clock.Elapsed.Ticks, timings });
            if (closePeriod is not null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await closePeriod(period, timeout.Token);
            }
            Program.Record(new { stage = "closed", period, pid = Environment.ProcessId,
                signoffs = closePeriod is null ? 0 : 2 });
            first += count;
        }
        return limits.Length;
    }
}
