// Opt-in usage history: one CSV row a minute, and an HTML report built from those rows.
// Only raw readings are stored; watts and cost are worked out when the report is built,
// so correcting the wattage settings later also corrects the history.
// Portable .NET only (no WinForms), so it can be tested on its own.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

sealed class UsageLog
{
    const string Header = "time,seconds,cpu_pct,ram_pct,down_bytes,up_bytes,gpu_watts";
    const string TimeFormat = "yyyy-MM-ddTHH:mm:sszzz";
    const double GapSeconds = 300;               // shorter holes (a restart of TrayPal) are not worth listing
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Folder
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrayPal", "usage"); }
    }

    readonly string folder;
    readonly List<KeyValuePair<string, string>> pending = new List<KeyValuePair<string, string>>();   // file, line
    double seconds, cpuSum, cpuSeconds, ramSum, down, up;
    DateTimeOffset last;

    volatile string gpu = "";                    // last GPU reading in watts, "" = none
    volatile bool gpuBusy;

    public UsageLog() : this(Folder) { }
    public UsageLog(string folder) { this.folder = folder; }

    // Call once a second. dt is the time since the previous call; cpu is negative while unknown.
    public void Add(DateTimeOffset now, double dt, double cpu, double ram, double downBytes, double upBytes)
    {
        // A long pause means the PC slept: close the row so the sleep shows up as a gap, not as running time.
        if (dt > 10) { Flush(); dt = 1; }
        if (dt <= 0) return;
        last = now;
        seconds += dt;
        if (cpu >= 0) { cpuSum += cpu * dt; cpuSeconds += dt; }
        ramSum += ram * dt;
        down += downBytes;
        up += upBytes;
        if (seconds >= 60) Flush();
    }

    public void Flush()
    {
        if (seconds > 0)
        {
            string line = string.Join(",", new[]
            {
                last.ToString(TimeFormat, Inv),
                seconds.ToString("0", Inv),
                cpuSeconds > 0 ? (cpuSum / cpuSeconds).ToString("0.0", Inv) : "",
                (ramSum / seconds).ToString("0.0", Inv),
                down.ToString("0", Inv),
                up.ToString("0", Inv),
                gpu
            });
            pending.Add(new KeyValuePair<string, string>(Path.Combine(folder, "usage-" + last.ToString("yyyy-MM", Inv) + ".csv"), line));
            seconds = cpuSum = cpuSeconds = ramSum = down = up = 0;
            ReadGpu();
        }
        WritePending();
    }

    // A file held open by Excel fails the write; the rows wait here for the next minute.
    void WritePending()
    {
        try
        {
            while (pending.Count > 0)
            {
                string file = pending[0].Key;
                Directory.CreateDirectory(folder);
                if (!File.Exists(file)) File.WriteAllText(file, Header + Environment.NewLine);
                File.AppendAllText(file, pending[0].Value + Environment.NewLine);
                pending.RemoveAt(0);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        if (pending.Count > 10000) pending.RemoveRange(0, pending.Count - 10000);
    }

    // NVIDIA cards report their own power draw. Runs off the UI thread; the value goes into the next row.
    public void ReadGpu()
    {
        if (gpuBusy) return;
        // Full path only, so nothing else called nvidia-smi.exe can be picked up.
        string exe = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        if (!File.Exists(exe)) return;
        gpuBusy = true;
        System.Threading.ThreadPool.QueueUserWorkItem(delegate
        {
            string watts = "";
            try
            {
                var si = new ProcessStartInfo(exe, "--query-gpu=power.draw --format=csv,noheader,nounits")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                using (var p = Process.Start(si))
                {
                    if (!p.WaitForExit(5000)) p.Kill();
                    else watts = SumWatts(p.StandardOutput.ReadToEnd());
                }
            }
            catch { }
            gpu = watts;
            gpuBusy = false;
        });
    }

    // One line per card. "[N/A]" lines are skipped.
    public static string SumWatts(string output)
    {
        double total = 0, w;
        bool any = false;
        foreach (var line in output.Split('\n'))
            if (double.TryParse(line.Trim(), NumberStyles.Float, Inv, out w)) { total += w; any = true; }
        return any ? total.ToString("0.0", Inv) : "";
    }

    // ---------- report ----------
    public sealed class Row
    {
        public DateTimeOffset End;
        public double Seconds, Ram, Down, Up;
        public double? Cpu, Gpu;
    }

    public static List<Row> Load(string folder)
    {
        var rows = new List<Row>();
        if (!Directory.Exists(folder)) return rows;
        foreach (var file in Directory.GetFiles(folder, "usage-*.csv"))
        {
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(fs))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    var f = line.Split(',');
                    var r = new Row();
                    // The header and any half-written line (power cut) fail to parse and are skipped.
                    if (f.Length != 7
                        || !DateTimeOffset.TryParseExact(f[0], TimeFormat, Inv, DateTimeStyles.None, out r.End)
                        || !Num(f[1], out r.Seconds) || !Num(f[3], out r.Ram) || !Num(f[4], out r.Down) || !Num(f[5], out r.Up)) continue;
                    double v;
                    if (Num(f[2], out v)) r.Cpu = v;
                    if (Num(f[6], out v)) r.Gpu = v;
                    rows.Add(r);
                }
            }
        }
        return rows.OrderBy(r => r.End.UtcDateTime).ToList();
    }

    static bool Num(string s, out double v) { return double.TryParse(s, NumberStyles.Float, Inv, out v); }

    // Estimate: idle watts, plus CPU load's share of the idle-to-busy range,
    // plus whatever the GPU draws above its lowest recorded reading (idle GPU is already in the idle figure).
    public static double Watts(Row r, double idle, double busy, double gpuFloor)
    {
        double w = idle + Math.Max(0, busy - idle) * (r.Cpu ?? 0) / 100.0;
        if (r.Gpu.HasValue) w += Math.Max(0, r.Gpu.Value - gpuFloor);
        return w;
    }

    public static string Report(List<Row> rows, double idle, double busy, double centsPerKwh)
    {
        var sb = new StringBuilder();
        sb.Append("<!doctype html><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
            + "<title>TrayPal usage report</title><style>"
            + "body{font:15px/1.5 'Segoe UI',sans-serif;max-width:860px;margin:24px auto;padding:0 16px;color:#1b1b1b;background:#fff}"
            + "table{border-collapse:collapse;width:100%}th,td{padding:6px 8px;border-bottom:1px solid #ddd;text-align:right}"
            + "th:first-child,td:first-child{text-align:left}tfoot td{font-weight:600}.wrap{overflow-x:auto}.dim{color:#666}"
            + "@media(prefers-color-scheme:dark){body{color:#eee;background:#202020}th,td{border-color:#444}.dim{color:#aaa}}"
            + "</style><h1>Usage report</h1>");
        if (rows.Count == 0)
        {
            sb.Append("<p>Nothing recorded yet. Turn on Record usage in Settings, then wait a minute.</p>");
            return sb.ToString();
        }

        double floor = rows.Where(r => r.Gpu.HasValue).Select(r => r.Gpu.Value).DefaultIfEmpty(0).Min();
        sb.AppendFormat(Inv, "<p>Built {0:ddd d MMM yyyy, h:mm tt}. Last reading {1:ddd d MMM, h:mm tt}.</p>", DateTime.Now, rows[rows.Count - 1].End.DateTime);
        sb.Append("<div class=\"wrap\"><table><thead><tr><th>Day</th><th>Hours on</th><th>Avg CPU</th><th>Peak CPU</th><th>Avg RAM</th>"
            + "<th>Down GB</th><th>Up GB</th><th>Est. kWh</th><th>Est. cost</th></tr></thead><tbody>");

        Func<Row, double> kwh = r => Watts(r, idle, busy, floor) * r.Seconds / 3600000.0;
        foreach (var day in rows.GroupBy(r => r.End.Date).OrderByDescending(g => g.Key))
            AppendLine(sb, day.Key.ToString("ddd d MMM", Inv), day.ToList(), kwh, centsPerKwh);
        sb.Append("</tbody><tfoot>");
        AppendLine(sb, "Total", rows, kwh, centsPerKwh);
        sb.Append("</tfoot></table></div>");

        sb.Append("<h2>Times with no readings</h2>");
        var gaps = new List<string>();
        for (int i = 1; i < rows.Count; i++)
        {
            var from = rows[i - 1].End;
            var to = rows[i].End.AddSeconds(-rows[i].Seconds);
            if ((to - from).TotalSeconds > GapSeconds)
                gaps.Add(string.Format(Inv, "<li>{0:ddd d MMM h:mm tt} to {1:ddd d MMM h:mm tt} ({2:0.0} h)</li>", from.DateTime, to.DateTime, (to - from).TotalHours));
        }
        gaps.Reverse();
        sb.Append(gaps.Count == 0 ? "<p>None longer than 5 minutes.</p>" : "<ul>" + string.Join("", gaps.ToArray()) + "</ul>");
        sb.Append("<p class=\"dim\">A gap means the PC was off or asleep, or TrayPal was not running or not recording.</p>");

        sb.AppendFormat(Inv, "<p class=\"dim\">kWh and cost are estimates for the computer only, not monitors or other devices. "
            + "They assume {0:0} W idle and {1:0} W at full CPU{2}, at {3:0.#} c/kWh with no daily supply charge. "
            + "A plug-in energy meter gives measured figures.</p>",
            idle, busy, rows.Any(r => r.Gpu.HasValue) ? ", plus the extra power the NVIDIA card reports" : "", centsPerKwh);
        return sb.ToString();
    }

    static void AppendLine(StringBuilder sb, string label, List<Row> rows, Func<Row, double> kwh, double cents)
    {
        double secs = rows.Sum(r => r.Seconds);
        var cpu = rows.Where(r => r.Cpu.HasValue).ToList();
        double cpuSecs = cpu.Sum(r => r.Seconds);
        double energy = rows.Sum(kwh);
        sb.AppendFormat(Inv, "<tr><td>{0}</td><td>{1:0.0}</td><td>{2}</td><td>{3}</td><td>{4:0}%</td><td>{5:0.00}</td><td>{6:0.00}</td><td>{7:0.00}</td><td>${8:0.00}</td></tr>",
            label, secs / 3600,
            cpuSecs > 0 ? (cpu.Sum(r => r.Cpu.Value * r.Seconds) / cpuSecs).ToString("0", Inv) + "%" : "-",
            cpuSecs > 0 ? cpu.Max(r => r.Cpu.Value).ToString("0", Inv) + "%" : "-",
            secs > 0 ? rows.Sum(r => r.Ram * r.Seconds) / secs : 0,
            rows.Sum(r => r.Down) / 1073741824.0, rows.Sum(r => r.Up) / 1073741824.0,
            energy, energy * cents / 100);
    }
}
