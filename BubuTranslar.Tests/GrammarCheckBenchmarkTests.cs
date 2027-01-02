using System;
using System.Diagnostics;
using BubuTranslar.Services;
using Xunit;
using Xunit.Abstractions;

namespace BubuTranslar.Tests;

[CollectionDefinition("Benchmark", DisableParallelization = true)]
public class BenchmarkCollectionDefinition { }

[Collection("Benchmark")]
public class GrammarCheckBenchmarkTests(ITestOutputHelper output)
{
    // Captured baseline measurements (Release, .NET 10, unmodified GrammarCheckService.cs)
    private const double Baseline1000Ms = 3.01;
    private const long Baseline1000Bytes = 454_612;
    private const double Baseline5000Ms = 18.33;
    private const long Baseline5000Bytes = 4_986_073;

    [Fact]
    public void Benchmark1000And5000CharDocumentsMeetReductionTarget()
    {
        string doc1000 = GrammarCheckEquivalenceTests.BuildSampleDocument(1000);
        string doc5000 = GrammarCheckEquivalenceTests.BuildSampleDocument(5000);

        // Warmup static rule compilation and .NET Tier-1 JIT (threshold = 30 calls)
        for (int i = 0; i < 35; i++)
        {
            _ = GrammarCheckService.Analyze(doc1000, true, true);
        }
        for (int i = 0; i < 10; i++)
        {
            _ = GrammarCheckService.Analyze(doc5000, true, true);
        }

        var (ms1000, bytes1000) = Measure(doc1000, iterations: 20);
        var (ms5000, bytes5000) = Measure(doc5000, iterations: 15);

        double timeReduction1000 = (Baseline1000Ms - ms1000) / Baseline1000Ms * 100.0;
        double allocReduction1000 = (Baseline1000Bytes - bytes1000) / (double)Baseline1000Bytes * 100.0;
        double timeReduction5000 = (Baseline5000Ms - ms5000) / Baseline5000Ms * 100.0;
        double allocReduction5000 = (Baseline5000Bytes - bytes5000) / (double)Baseline5000Bytes * 100.0;

        output.WriteLine($"OPTIMIZED 1000-char: avg={ms1000:F2} ms ({timeReduction1000:F1}% faster vs {Baseline1000Ms:F2} ms), alloc={bytes1000:N0} bytes ({allocReduction1000:F1}% less vs {Baseline1000Bytes:N0} bytes)");
        output.WriteLine($"OPTIMIZED 5000-char: avg={ms5000:F2} ms ({timeReduction5000:F1}% faster vs {Baseline5000Ms:F2} ms), alloc={bytes5000:N0} bytes ({allocReduction5000:F1}% less vs {Baseline5000Bytes:N0} bytes)");

        Assert.True(timeReduction5000 >= 60.0, $"Expected >= 60% runtime reduction on 5000-char doc, got {timeReduction5000:F1}% ({ms5000:F2} ms vs {Baseline5000Ms:F2} ms)");
        Assert.True(allocReduction5000 >= 60.0, $"Expected >= 60% allocation reduction on 5000-char doc, got {allocReduction5000:F1}% ({bytes5000:N0} B vs {Baseline5000Bytes:N0} B)");
    }

    private static (double MedianMs, long AvgBytes) Measure(string doc, int iterations)
    {
        var samples = new double[iterations];
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            var sw = Stopwatch.StartNew();
            var res = GrammarCheckService.Analyze(doc, true, true);
            sw.Stop();
            Assert.True(res.HasChanges);
            samples[i] = sw.Elapsed.TotalMilliseconds;
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Array.Sort(samples);

        return (samples[iterations / 2], (allocAfter - allocBefore) / iterations);
    }
}
