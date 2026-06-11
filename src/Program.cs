using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

return await MemLogApp.RunAsync(args);

static class Ansi
{
    public const string Reset = "\x1b[0m";
    public const string Bold = "\x1b[1m";
    public const string Dim = "\x1b[2m";
    public const string Green = "\x1b[32m";
    public const string Yellow = "\x1b[33m";
    public const string Cyan = "\x1b[36m";
    public const string Red = "\x1b[31m";
}

record Sample(
    string Timestamp,
    int Pid,
    string Name,
    string Status,
    double RssMb,
    double VmsMb,
    double CpuPct)
{
    public const string CsvHeader = "timestamp,pid,name,status,rss_mb,vms_mb,cpu_pct";

    public string ToCsvRow() => string.Join(
        ',',
        EscapeCsv(Timestamp),
        Pid.ToString(CultureInfo.InvariantCulture),
        EscapeCsv(Name),
        EscapeCsv(Status),
        RssMb.ToString(CultureInfo.InvariantCulture),
        VmsMb.ToString(CultureInfo.InvariantCulture),
        CpuPct.ToString(CultureInfo.InvariantCulture));

    static string EscapeCsv(string value) =>
        value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;
}

static class MemLogApp
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintHelp();
            return 0;
        }

        var options = ParseOptions(args);
        if (!options.IsValid)
        {
            Console.Error.WriteLine($"{Ansi.Red}{options.Error}{Ansi.Reset}");
            Console.Error.WriteLine("Run 'memlog --help' for usage.");
            return 2;
        }

        string csvPath = options.OutputFile
            ?? $"memlog_{SanitizeFileName(options.ProcessName)}_{DateTime.Now:yyyyMMdd_HHmmss}.csv";

        var initialPids = FindPids(options.ProcessName);
        if (initialPids.Count == 0)
        {
            Console.Error.WriteLine($"{Ansi.Red}No processes found matching '{options.ProcessName}'{Ansi.Reset}");
            Console.Error.WriteLine(GetProcessLookupTip());
            return 1;
        }

        Console.WriteLine();
        Console.WriteLine($"{Ansi.Bold}memlog{Ansi.Reset} - monitoring {Ansi.Cyan}{options.ProcessName}{Ansi.Reset}");
        Console.WriteLine($"  Found {initialPids.Count} process(es): PIDs [{string.Join(", ", initialPids)}]");
        Console.WriteLine($"  Matches  : {GetProcessNameSummary(initialPids)}");
        Console.WriteLine($"  Interval : {FormatNumber(options.IntervalSec)}s");
        Console.WriteLine($"  Output   : {csvPath}");
        if (options.DurationSec.HasValue)
        {
            Console.WriteLine($"  Duration : {FormatNumber(options.DurationSec.Value)}s");
        }

        Console.WriteLine($"\n  {Ansi.Dim}Press Ctrl+C to stop{Ansi.Reset}\n");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var cpuTimes = new Dictionary<int, (TimeSpan Total, DateTime Wall)>();
        var allRows = new List<Sample>();
        double peakRss = 0.0;
        var startTime = DateTime.UtcNow;

        await using var sw = new StreamWriter(csvPath, append: false, Encoding.UTF8);
        if (!options.NoHeader)
        {
            await sw.WriteLineAsync(Sample.CsvHeader);
        }

        while (!cts.Token.IsCancellationRequested)
        {
            if (options.DurationSec.HasValue &&
                (DateTime.UtcNow - startTime).TotalSeconds >= options.DurationSec.Value)
            {
                break;
            }

            var pids = FindPids(options.ProcessName);
            if (pids.Count == 0)
            {
                Console.WriteLine($"\n{Ansi.Yellow}All '{options.ProcessName}' processes have exited.{Ansi.Reset}");
                break;
            }

            foreach (var pid in pids)
            {
                var sample = TrySample(pid, cpuTimes);
                if (sample is null)
                {
                    continue;
                }

                await sw.WriteLineAsync(sample.ToCsvRow());
                await sw.FlushAsync();
                allRows.Add(sample);
                peakRss = Math.Max(peakRss, sample.RssMb);
                PrintSample(sample, peakRss);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(options.IntervalSec), cts.Token);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }

        Console.WriteLine($"\n{Ansi.Green}Saved {allRows.Count} rows -> {csvPath}{Ansi.Reset}");

        if (options.ShowSummary && allRows.Count > 0)
        {
            PrintSummary(allRows);
        }

        return 0;
    }

    static Options ParseOptions(string[] args)
    {
        string processName = args[0];
        double intervalSec = 5.0;
        double? durationSec = null;
        string? outputFile = null;
        bool noHeader = false;
        bool showSummary = false;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-i" or "--interval":
                    if (!TryReadPositiveDouble(args, ref i, out intervalSec, out var intervalError))
                    {
                        return Options.Invalid(intervalError);
                    }
                    break;

                case "-d" or "--duration":
                    if (!TryReadPositiveDouble(args, ref i, out var duration, out var durationError))
                    {
                        return Options.Invalid(durationError);
                    }
                    durationSec = duration;
                    break;

                case "-o" or "--output":
                    if (i + 1 >= args.Length)
                    {
                        return Options.Invalid("Missing value for --output.");
                    }
                    outputFile = args[++i];
                    break;

                case "--no-header":
                    noHeader = true;
                    break;

                case "--summary":
                    showSummary = true;
                    break;

                default:
                    return Options.Invalid($"Unknown option '{args[i]}'.");
            }
        }

        return new Options(true, null, processName, intervalSec, durationSec, outputFile, noHeader, showSummary);
    }

    static bool TryReadPositiveDouble(string[] args, ref int index, out double value, out string error)
    {
        string option = args[index];
        value = 0;

        if (index + 1 >= args.Length)
        {
            error = $"Missing value for {option}.";
            return false;
        }

        string rawValue = args[++index];
        if (!double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
            double.IsNaN(value) ||
            double.IsInfinity(value) ||
            value <= 0)
        {
            error = $"{option} must be a positive number of seconds.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    static List<int> FindPids(string name)
    {
        var pids = new List<int>();

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.ProcessName.Contains(name, StringComparison.OrdinalIgnoreCase))
                    {
                        pids.Add(process.Id);
                    }
                }
                catch
                {
                }
            }
        }

        return pids;
    }

    static Sample? TrySample(int pid, Dictionary<int, (TimeSpan Total, DateTime Wall)> cpuTimes)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Refresh();

            double rss = Math.Round(process.WorkingSet64 / (1024.0 * 1024.0), 2);
            double vms = Math.Round(process.VirtualMemorySize64 / (1024.0 * 1024.0), 2);
            double cpu = GetCpuPercent(process, cpuTimes);
            string status = process.Responding ? "running" : "not-responding";

            return new Sample(
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                pid,
                process.ProcessName,
                status,
                rss,
                vms,
                cpu);
        }
        catch
        {
            return null;
        }
    }

    static string GetProcessNameSummary(List<int> pids)
    {
        var names = new List<string>();

        foreach (int pid in pids)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                names.Add(process.ProcessName);
            }
            catch
            {
            }
        }

        return string.Join(
            ", ",
            names.GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                .Select(group => $"{group.Key}={group.Count()}"));
    }

    static double GetCpuPercent(Process process, Dictionary<int, (TimeSpan Total, DateTime Wall)> cpuTimes)
    {
        try
        {
            var now = DateTime.UtcNow;
            var total = process.TotalProcessorTime;

            if (cpuTimes.TryGetValue(process.Id, out var prev))
            {
                double elapsedWall = (now - prev.Wall).TotalSeconds;
                double elapsedCpu = (total - prev.Total).TotalSeconds;
                cpuTimes[process.Id] = (total, now);

                if (elapsedWall > 0)
                {
                    double totalHostCpuPct = elapsedCpu / elapsedWall / Environment.ProcessorCount * 100.0;
                    return Math.Round(Math.Clamp(totalHostCpuPct, 0.0, 100.0), 1);
                }
            }
            else
            {
                cpuTimes[process.Id] = (total, now);
            }
        }
        catch
        {
        }

        return 0.0;
    }

    static string Bar(double value, double max, int width, string color)
    {
        int filled = max > 0 ? (int)Math.Min(value / max * width, width) : 0;
        return $"{color}{new string('#', filled).PadRight(width, '.')}{Ansi.Reset}";
    }

    static void PrintSample(Sample sample, double peakRss)
    {
        string time = sample.Timestamp.Split(' ')[1];
        string cpuColor = sample.CpuPct > 80 ? Ansi.Red : sample.CpuPct > 40 ? Ansi.Yellow : Ansi.Green;
        string memBar = Bar(sample.RssMb, Math.Max(peakRss, sample.RssMb), 20, Ansi.Cyan);
        string cpuBar = Bar(sample.CpuPct, 100, 10, cpuColor);

        Console.WriteLine(
            $"  {Ansi.Dim}{time}{Ansi.Reset}  " +
            $"{Ansi.Bold}{sample.Name}{Ansi.Reset}  " +
            $"PID {Ansi.Bold}{sample.Pid}{Ansi.Reset}  " +
            $"RAM {Ansi.Bold}{FormatNumber(sample.RssMb, "F1"),7} MB{Ansi.Reset} {memBar}  " +
            $"CPU {Ansi.Bold}{FormatNumber(sample.CpuPct, "F1"),5}%{Ansi.Reset} {cpuBar}");
    }

    static void PrintSummary(List<Sample> rows)
    {
        var rss = rows.Select(r => r.RssMb).ToList();
        var cpu = rows.Select(r => r.CpuPct).ToList();

        Console.WriteLine($"\n{Ansi.Bold}Summary{Ansi.Reset}");
        Console.WriteLine($"  Samples  : {rows.Count}");
        Console.WriteLine($"  Duration : {rows[0].Timestamp} -> {rows[^1].Timestamp}");
        Console.WriteLine($"\n  {Ansi.Bold}RAM (MB){Ansi.Reset}");
        Console.WriteLine($"    Min  : {FormatNumber(rss.Min(), "F1")}");
        Console.WriteLine($"    Max  : {FormatNumber(rss.Max(), "F1")}");
        Console.WriteLine($"    Avg  : {FormatNumber(rss.Average(), "F1")}");
        Console.WriteLine($"\n  {Ansi.Bold}CPU (% of host){Ansi.Reset}");
        Console.WriteLine($"    Min  : {FormatNumber(cpu.Min(), "F1")}");
        Console.WriteLine($"    Max  : {FormatNumber(cpu.Max(), "F1")}");
        Console.WriteLine($"    Avg  : {FormatNumber(cpu.Average(), "F1")}");
        Console.WriteLine();
    }

    static string FormatNumber(double value, string format = "G") =>
        value.ToString(format, CultureInfo.InvariantCulture);

    static string GetProcessLookupTip()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return "Tip: run 'Get-Process | Where-Object ProcessName -like \"*name*\"' in PowerShell.";
        }

        return "Tip: run 'ps aux | grep <name>' to check the exact process name.";
    }

    static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(value.Select(c => invalid.Contains(c) ? '_' : c));
    }

    static void PrintHelp() => Console.WriteLine("""
        memlog - Cross-platform process memory & CPU logger

        Usage:
            memlog <process_name> [options]

        Options:
            -i, --interval SECONDS   Polling interval, in seconds (default: 5)
            -o, --output FILE        Output CSV file (default: auto-named)
            -d, --duration SECONDS   Stop after N seconds
            --no-header              Skip CSV header row
            --summary                Print statistics summary on exit
            -h, --help               Show this help

        Notes:
            CPU is reported as percent of total host CPU capacity, normalized by processor count.
            Numeric values use invariant format, for example: 0.5, 2, 60.

        Examples:
            memlog chrome
            memlog notepad
            memlog dotnet -i 2 -d 60 --summary
            memlog nginx -o nginx_log.csv -i 10
        """);

    sealed record Options(
        bool IsValid,
        string? Error,
        string ProcessName,
        double IntervalSec,
        double? DurationSec,
        string? OutputFile,
        bool NoHeader,
        bool ShowSummary)
    {
        public static Options Invalid(string error) =>
            new(false, error, string.Empty, 0, null, null, false, false);
    }
}
