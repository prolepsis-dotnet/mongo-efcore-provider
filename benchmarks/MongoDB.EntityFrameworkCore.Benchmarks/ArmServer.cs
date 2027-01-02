using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace MongoDB.EntityFrameworkCore.Benchmarks;

internal sealed record Arm(Func<int> Run, Func<string?> Hash);

// Used by this program and by MongoDB.Driver.Benchmarks, so that both measure in the same way. ../compare-with-official-driver.py writes one
// command on a line, and gets one line of JSON back. Only one of the programs works at a time.
//   hash <shape> <arm>                          a hash of the data that the arm returns
//   measure <shape> <arm> <batches> <batch ms>  for each batch: microseconds, CPU microseconds and allocated bytes of an operation
internal static class ArmServer
{
    private static readonly HashSet<Arm> WarmedUp = [];

    public static int Run(Dictionary<(string Shape, string Arm), Arm> arms, Assembly driver, Dictionary<string, string>? notes = null)
    {
        Answer(new
        {
            driver = driver.GetName().Name + " " + driver.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            runtime = Environment.Version.ToString(),
            arms = arms.Keys.Select(k => new[] { k.Shape, k.Arm }),
            notes = notes ?? []
        });

        while (Console.ReadLine() is { Length: > 0 } line)
        {
            try
            {
                var words = line.Split(' ');
                var arm = arms[(words[1], words[2])];
                Answer(words[0] switch
                {
                    "hash" => new { hash = arm.Hash() },
                    "measure" => Measure(arm, int.Parse(words[3]), int.Parse(words[4])),
                    _ => throw new ArgumentException("unknown command")
                });
            }
            catch (Exception exception)
            {
                Answer(new { error = $"{line}: {exception.GetType().Name}: {exception.Message}" });
            }
        }

        return 0;
    }

    private static void Answer(object answer) => Console.WriteLine(JsonSerializer.Serialize(answer));

    private static object Measure(Arm arm, int batches, int batchMs)
    {
        var run = arm.Run;
        var expected = run();

        // The first time, warm up for two batches' time and at least 40 operations. After that the code is compiled, and only the caches are cold.
        // Slow operations stop at the time limit: they read thousands of rows each, so the code that matters is compiled after one or two.
        var (warmUpMs, warmUpOperations) = WarmedUp.Add(arm) ? (2 * batchMs, 40) : (batchMs / 4, 5);
        var warmUpLimitMs = 3 * warmUpMs;
        var warmUp = Stopwatch.StartNew();
        var done = 0;
        while (warmUp.ElapsedMilliseconds < warmUpMs || (done < warmUpOperations && warmUp.ElapsedMilliseconds < warmUpLimitMs))
        {
            run();
            done++;
        }

        var operations = Math.Clamp((int)(done * (double)batchMs / warmUp.Elapsed.TotalMilliseconds), 2, 5000);
        var (us, cpuUs, bytes) = (new double[batches], new double[batches], new double[batches]);
        var process = Process.GetCurrentProcess();
        for (var batch = 0; batch < batches; batch++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            process.Refresh();
            var cpuBefore = process.TotalProcessorTime;
            var bytesBefore = GC.GetTotalAllocatedBytes(true);
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < operations; i++)
            {
                if (run() != expected)
                {
                    throw new InvalidOperationException("The result changed while it was measured.");
                }
            }

            clock.Stop();
            bytes[batch] = (GC.GetTotalAllocatedBytes(true) - bytesBefore) / (double)operations;
            process.Refresh();
            cpuUs[batch] = (process.TotalProcessorTime - cpuBefore).TotalMicroseconds / operations;
            us[batch] = clock.Elapsed.TotalMicroseconds / operations;
        }

        return new { operations, us, cpuUs, bytes };
    }
}
