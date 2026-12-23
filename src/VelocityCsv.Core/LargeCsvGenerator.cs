using System.Text;

namespace VelocityCsv.Core;

/// <summary>
/// High-speed synthetic CSV generator for stress-testing and benchmarking multi-million-row files.
/// </summary>
public static class LargeCsvGenerator
{
    private static readonly string[] FirstNames = ["Alice", "Bob", "Carlos", "Diana", "Ethan", "Fatima", "George", "Hannah", "Ivan", "Julia", "Kenji", "Layla"];
    private static readonly string[] LastNames = ["Smith", "Johnson", "Chen", "Patel", "Garcia", "Kim", "Muller", "Silva", "Okafor", "Lindqvist"];
    private static readonly string[] Regions = ["US-East", "US-West", "EU-Central", "AP-South", "SA-East", "CA-Central"];
    private static readonly string[] Statuses = ["COMPLETED", "PENDING", "FAILED_RETRY", "REFUNDED", "PROCESSING"];
    private static readonly string[] Notes =
    [
        "Standard fulfillment",
        "\"Priority shipment, fragile\"",
        "\"Customer note: leave at \"\"side\"\" gate\"",
        "Automated batch settlement",
        "Verified via 3DS2"
    ];

    public static Task GenerateAsync(
        string outputPath,
        long rowCount,
        IProgress<(long RowsWritten, long TotalRows)>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            string fullPath = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? Path.GetTempPath());

            using var fs = new FileStream(
                fullPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 512 * 1024,
                FileOptions.SequentialScan);

            using var writer = new StreamWriter(fs, new UTF8Encoding(false), bufferSize: 256 * 1024);
            writer.NewLine = "\r\n";
            writer.WriteLine("transaction_id,timestamp,customer_name,email,region,amount_usd,status,notes");

            var sb = new StringBuilder(256);
            for (long i = 1; i <= rowCount; i++)
            {
                ct.ThrowIfCancellationRequested();

                string first = FirstNames[i % FirstNames.Length];
                string last = LastNames[(i / 3) % LastNames.Length];
                string region = Regions[i % Regions.Length];
                string status = Statuses[(i / 7) % Statuses.Length];
                string note = Notes[i % Notes.Length];

                int month = (int)((i % 12) + 1);
                int day = (int)((i % 28) + 1);
                int hour = (int)(i % 24);
                int minute = (int)(i % 60);
                long cents = ((i * 7919) % 250_000) + 99;

                sb.Clear();
                sb.Append("TXN-").Append(i.ToString("D9")).Append(',');
                sb.Append("2026-").Append(month.ToString("D2")).Append('-').Append(day.ToString("D2"))
                  .Append('T').Append(hour.ToString("D2")).Append(':').Append(minute.ToString("D2")).Append(":00Z,");
                sb.Append(first).Append(' ').Append(last).Append(',');
                sb.Append(first.ToLowerInvariant()).Append('.').Append(last.ToLowerInvariant()).Append(i % 1000).Append("@example.com,");
                sb.Append(region).Append(',');
                sb.Append(cents / 100).Append('.').Append((cents % 100).ToString("D2")).Append(',');
                sb.Append(status).Append(',');
                sb.Append(note);

                writer.WriteLine(sb);

                if ((i & 65535) == 0)
                {
                    progress?.Report((i, rowCount));
                }
            }

            writer.Flush();
            progress?.Report((rowCount, rowCount));
        }, ct);
    }
}
