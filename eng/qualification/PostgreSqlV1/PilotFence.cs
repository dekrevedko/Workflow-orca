using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using OrcaCore;

// The pilot runs on a single machine. Its two synchronous leased bodies have no
// external executor or detached tasks. All invocations, including redispatch,
// take the same cross-process mutex for their exact token. A durable marker
// excludes future entry after the controller has observed physical settlement.
internal static class PilotFence
{
    internal static StepResult Execute(string token, Func<StepResult> body) =>
        Locked(token, marker =>
        {
            if (File.Exists(marker)) throw new InvalidOperationException("Fenced pilot body cannot re-enter.");
            return body();
        });

    internal static bool IsSealed(string token) => Locked(token, File.Exists);

    internal static void Seal(string token) =>
        Locked(token, marker =>
        {
            using var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Flush(flushToDisk: true);
            return true;
        });

    // Negative controls use only a child launched for the drill and a fresh synthetic token.
    internal static async Task VerifyAsync(CancellationToken token)
    {
        foreach (var crash in new[] { false, true })
        {
            var key = Guid.NewGuid().ToString("N");
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                ArgumentList = { "--fence-child", key },
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
            };
            using var child = Process.Start(start)!;
            try
            {
                Pilot.Require(await child.StandardOutput.ReadLineAsync(token) == "INSIDE", "Fence probe did not enter.");
                using var gate = new Mutex(false, Name(key));
                if (gate.WaitOne(0))
                {
                    gate.ReleaseMutex();
                    throw new InvalidOperationException("The worker and controller did not share a fence.");
                }
                if (crash) child.Kill();
                else await child.StandardInput.WriteLineAsync("finish");
                await child.WaitForExitAsync(token);
                Pilot.Require(crash || child.ExitCode == 0, "Fence probe did not settle.");
                Seal(key);
                var rejected = false;
                try { Execute(key, () => new StepResult.Completed()); }
                catch (InvalidOperationException e) when (e.Message == "Fenced pilot body cannot re-enter.") { rejected = true; }
                Pilot.Require(rejected, "Fenced redispatch was accepted.");
            }
            finally { if (!child.HasExited) child.Kill(); }
        }
        Console.WriteLine("FENCE PASS");
    }

    private static string Name(string token) => "orca-pilot-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static T Locked<T>(string token, Func<string, T> action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var key = Name(token);
        using var gate = new Mutex(false, key);
        bool acquired = false;
        try
        {
            try { acquired = gate.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { acquired = true; } // Ownership passed to this thread.
            if (!acquired) throw new TimeoutException("Pilot body still active.");
            return action(Path.Combine(AppContext.BaseDirectory, key + ".stopped"));
        }
        finally { if (acquired) gate.ReleaseMutex(); }
    }
}
