using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NexDesk.Stream.Tests;

/// <summary>
/// Collects measured benchmark figures into a flat text file next to the test assembly
/// (stream-metrics.txt) so numbers are visible regardless of xUnit console verbosity.
/// </summary>
internal static class Metrics
{
    private static readonly object Gate = new();
    private static readonly SortedDictionary<string, string> Values = new(StringComparer.Ordinal);

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "stream-metrics.txt");

    public static void Record(string key, string value)
    {
        lock (Gate)
        {
            Values[key] = value;
            var sb = new StringBuilder();
            foreach (KeyValuePair<string, string> kv in Values)
                sb.Append(kv.Key).Append(" = ").Append(kv.Value).Append('\n');
            try
            {
                File.WriteAllText(FilePath, sb.ToString());
            }
            catch (IOException)
            {
                // Metrics output must never fail a test run.
            }
        }
    }
}
