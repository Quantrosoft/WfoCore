// MIT License
//
// Copyright (c) 2025 Quantrosoft Pte. Ltd.
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace WfoCore
{
    // Engine-agnostic walk-forward optimization over `optimize` and `backtest`.
    // This is ONE orchestrator for every platform's command-line backtester:
    // each host supplies only its
    // platform specifics through IWfoHost (which executable to spawn, how the
    // strategy/config are named, the base parameter values). The geometry, child
    // spawning, report reading, walk-forward efficiency and summary are identical.
    //
    // Window geometry - one of two modes over the whole range --start..--end
    // (inclusive days). A <span> is a whole number with an optional unit: d = days
    // (default), w = weeks, m = calendar months, y = calendar years.
    //
    // Window mode (NinjaTrader 8 Strategy Analyzer "Walk Forward Optimization"):
    //   --wfo-is=<span>   = its "Optimization period (days)": the in-sample segment
    //   --wfo-oos=<span>  = its "Test period (days)": the out-of-sample segment after it
    //   --wfo-step=<span> = how far both segments move per window (default: the test period)
    //   --wfo-anchored    = the IS start stays at --start, the IS grows by one step per window
    //   --wfo-final       = a last window without test, the IS span ending at --end
    //
    // Cycle mode (a number of equal cycles over the range, each split into a training and a test part):
    //   --wfo-cycles=N    = number of cycles: N >= 2 rolling, N <= -2 anchored
    //   --wfo-period=<span> = length of one cycle, alternative to --wfo-cycles
    //   --wfo-split=S     = training share of one cycle in percent (default 85)
    //
    // --wfo-plan prints the windows and exits 0 without any child run.
    // Optimizer settings (--optimizer, --parallel, --population, --max-iterations,
    // --stagnation, --stop-at-max-iterations, --criteria, --top) are passed to every IS optimization.
    //
    // Per window with a test segment the command runs child processes of the host
    // executable (measured commands only):
    //   1. optimize  over IS with the --opt ranges                    -> wNN_is_opt.json
    //   2. optimize  over IS with the base parameters only (one pass) -> wNN_is_base.json
    //   3. backtest  over the test segment with the IS winner         -> wNN_oos_best.json
    //   4. backtest  over the test segment with the base parameters   -> wNN_oos_base.json
    // The final (live) window runs 1. and 2. only. Fail loud: a child exit code != 0,
    // an empty optimization, a missing report or a parameter that did not reach the
    // test run stops the command with exit code 3; usage errors exit 2.
    // --wfo-concurrent (06.10.2026): 1. and 2. run side by side, then 3. and
    // 4. side by side - the same four children with the same reports, only the wall time per
    // window drops from IS + IS + test + test to IS + test (an IS pass of a multi-symbol tick bot
    // takes about an hour per 12 months; without the switch a 20-window run spent half its time
    // in the serial base pass and the serial second test). Without the switch the order is as
    // before, so earlier runs are unchanged. Both children of a pair write to the same
    // console, so their lines interleave; the files do not.
    // --wfo-resume (07.10.2026): a child whose report file already exists in the run folder is skipped and
    // its report is read as it is, so a stopped run continues where it ended (since 19.10.2026 the run
    // folder <wfo-out>\run_<stamp>_<pid> is passed as --wfo-out to continue it). With the backtest engine this holds for each pass of an
    // in-sample optimization too (01.11.2026): a finished pass whose report carries the pass's parameters is read, not run again, and --parallel may
    // differ from the stopped run's. A child that exits 0 WITHOUT writing its report is run once more before the command
    // stops (06.10.2026: a test child ended without a report right after its threads had been
    // re-pinned by an external CPU limiter;
    // the same child run again alone produced its report).
    // A child that exits with a code != 0 may still have written a full-looking report: measured
    // 07.10.2026 (the IS optimize child of window 13 of a run, exit 90 after a data file
    // could not be read) - its report counted 9/9 passes, so a
    // resume would have taken it as complete. Before the command stops, every file of that child's
    // report set (<report stem>.*: .json, .csv, .json.bot.log, .json.print.log) is moved into
    // <wfo-out>\_failed_<report stem>_exit<code>_<yyyyMMdd_HHmmss>\ with their SHA-256 in moved.txt
    // (nothing is deleted), so a resume runs that child again.
    // Run folder (19.10.2026): every run works in its own <wfo-out>\run_<yyyyMMdd_HHmmss>_<pid>\ (marker wfo_run.json
    // inside), so any number of wfo runs may share one --wfo-out at the same time (no locking, the CLI and every wfo
    // stay multi-instance capable; two runs on one folder had run every pass twice into the same report and print-log
    // files). --wfo-resume continues a run by passing THAT run folder as --wfo-out; the base folder plus --wfo-resume
    // is a usage error once it holds run folders (which one?), and simply a new run while it holds none.
    // --wfo-dynamic (30.10.2026): no time grid - after every finished trade a new optimization over the last --wfo-is-bars bars,
    // then one trade; WfoEngine.Dynamic.cs.
    public static partial class WfoEngine
    {
        private sealed class Options
        {
            public DateTime Start;
            public DateTime End;          // inclusive day
            public string Mode = "";      // "window" | "cycles"
            public Span Is;               // window mode
            public Span Oos;              // window mode
            public Span Step;             // window mode, default = Oos
            public bool Anchored;
            public bool Final;            // a last window without test, trained until --end
            public int Cycles;            // cycle mode: number of cycles
            public Span? Period;          // cycle mode: length of one cycle when given
            public int SplitPercent;      // cycle mode: training share in percent
            public int TrainDays;         // cycle mode: resulting training days of cycles 1..N-1
            public int TestDays;          // cycle mode: resulting test days
            public bool Plan;
            public bool Concurrent;       // --wfo-concurrent: IS optimize + IS base side by side, then the two tests
            public bool Resume;           // --wfo-resume: skip a child whose report already exists in --wfo-out
            // --opt-engine: which in-sample optimizer the IS pass uses.
            //   "native"   = the platform's own optimizer: through the host's IWfoOptimizeTranslator when it has one,
            //                otherwise the host executable's `optimize` child. Can honour --criteria=fitness.
            //   "backtest" = WfoCore's ParamOptimizer evaluates each combination with a real `backtest` child
            //                (host-agnostic, auditable); metric --criteria only (no custom GetFitness).
            // Both write the same isOpt passes[] report; the whole WFO geometry/outputs are identical.
            // Engine default "native" (spawn the host's own optimize child); a host may pass another default
            // when the user gives none. The better default is decided
            // empirically per project (build both, compare).
            public string OptEngine = "native";
            public string OutDir = "";
            // [WAVE-GATE 02.11.2026] --wave-gate=<command>: the caller's admission control, run before EVERY wave of child
            // processes the engine starts ({n} = the wave size); null = no gate. See WaveGate below.
            public string? WaveGate;
            public bool Dynamic;          // --wfo-dynamic, WfoEngine.Dynamic.cs
            public int IsBars;            // --wfo-is-bars: in-sample bars of a dynamic step
            public int MaxSteps;          // --wfo-max-steps: 0 = until the end of the range
            public bool KeepPasses;       // --wfo-keep-passes: keep the per-pass reports of the dynamic steps
            public int Seed = 12345;      // --wfo-seed: genetic optimizer and --optimizer=random of the dynamic steps
            public string OptSpec = "";
            public List<string> OptimizeOnly = new List<string>();
            public List<string> Common = new List<string>();
            public string[] OptNames = Array.Empty<string>();
            public WfoHostContext Ctx = null!;  // resolved host context
            // What the base configuration has seen (Provenance.Load of the base config at the start of a run): a window
            // whose test overlaps one of these intervals does not run the base over its test (see BaseTestOverlap).
            public ConfigProvenance? BaseProvenance;
            // [TRIAL-LEDGER 12.11.2026] the host's trial ledger when it implements IWfoTrialLedger (null = none), the
            // procedure text every trial row carries, and the overfitting block the host returned for the stitched path
            // (null with a note when it could not be computed) - see ReportTrial / StitchedOverfit.
            public IWfoTrialLedger? Ledger;
            // [DAILY-SOURCE] the host's daily equity P&L for a report that carries none (IWfoDailySeriesSource; null = none)
            public IWfoDailySeriesSource? DailySource;
            public string ProcedureText = "";
            public Dictionary<string, object?>? Overfit;
            public string? OverfitNote;
        }

        private sealed class Window
        {
            public int Index;
            public DateTime IsStart, IsEnd;          // inclusive days
            public bool HasTest;
            public DateTime OosStart, OosEnd;        // inclusive days, only with HasTest
            // [WFO-DYNAMIC] an in-sample window that is not whole days: the host's window tokens and its length; the passes
            // of such a window may all be unranked (a window with few trades), the dynamic step decides what follows
            public IReadOnlyList<string>? ExactIsArgs;
            public int? ExactIsTradingDays;
        }

        // A window length: N days, weeks, calendar months or calendar years.
        private readonly struct Span
        {
            public readonly int N;
            public readonly char Unit;

            public Span(int n, char unit)
            {
                N = n;
                Unit = unit;
            }

            public int Months => Unit == 'm' ? N : (Unit == 'y' ? 12 * N : 0);

            public int Days => Unit == 'd' ? N : (Unit == 'w' ? 7 * N : 0);

            public override string ToString()
            {
                return N.ToString(CultureInfo.InvariantCulture) + Unit;
            }
        }

        // Every window boundary is ONE offset from --start: AddMonths keeps the day
        // of month and clamps it to the month's last day, so chained additions drift
        // (31/01 + 1m + 1m = 28/03, but 31/01 + 2m = 31/03); one AddMonths per
        // boundary keeps month-based segments contiguous.
        private static DateTime At(DateTime origin, int months, int days)
        {
            return origin.AddMonths(months).AddDays(days);
        }

        // the optimize command's own options: given to the IS optimizations only, never to the backtest children (their
        // validator refuses them). "stop-at-max-iterations" is for a host whose own `optimize` child knows it (there it
        // makes --max-iterations a real cap of a genetic optimizer that otherwise stops on stagnation only); the engine's
        // own optimizer never runs more than --max-iterations generations and does not read it.
        private static readonly string[] OptimizeOnlyKeys = { "opt", "optimizer", "parallel", "population", "max-iterations", "stagnation", "stop-at-max-iterations", "criteria", "top" };

        private static readonly string[] ForbiddenKeys = { "opt-report", "report", "report-json", "start-at", "stop-at", "stop-after-trades" };

        private static readonly string[] WfoKeys = { "start", "end", "wfo-is", "wfo-oos", "wfo-step", "wfo-anchored", "wfo-final", "wfo-cycles", "wfo-period", "wfo-split", "wfo-plan", "wfo-out", "wfo-concurrent", "wfo-resume", "opt-engine", "wfo-dynamic", "wfo-is-bars", "wfo-max-steps", "wfo-keep-passes", "wfo-seed", "wave-gate" };

        public static bool IsWfo(string[] args)
        {
            return args.Length > 0 && string.Equals(args[0], "wfo", StringComparison.OrdinalIgnoreCase);
        }

        public static int Run(string[] args, IWfoHost host)
        {
            if (host == null) throw new ArgumentNullException(nameof(host));
            Options o;
            List<Window> windows;
            try
            {
                o = Parse(args, host);
                if (o.Dynamic)
                {
                    return RunDynamic(o, host, args);
                }
                windows = BuildWindows(o);
                RefuseTestWindowsWithoutTradingDay(windows, host);
            }
            catch (WfoUsageException ex)
            {
                Console.WriteLine("[WFO] usage error: " + ex.Message);
                Console.WriteLine(host.Usage);
                return 2;
            }
            IReadOnlyDictionary<string, string> baseValues = o.Ctx.BaseParameters;
            foreach (string name in o.OptNames)
            {
                if (!baseValues.ContainsKey(name))
                {
                    Console.WriteLine("[WFO] usage error: the base configuration has no value for the optimized parameter '" + name + "' (" + o.Ctx.BaseConfigField + ")");
                    return 2;
                }
            }
            if (!double.TryParse(baseValues[o.OptNames[0]], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                Console.WriteLine("[WFO] usage error: the first --opt parameter (" + o.OptNames[0] + ") must be numeric - its base value '" + baseValues[o.OptNames[0]] + "' is not (the one-pass base optimization fixes it as min = max)");
                return 2;
            }
            // [GOAL-CRITERION 21.10.2026] --criteria=goal is checked here, before the first child runs. Measured
            // 21.10.2026 (a cBot on XAUUSD m1 ticks, 2 windows): "--criteria=goal,NetProfit:max" ran w01's two
            // IS passes (44 s + 46 s) before BacktestEvaluator refused the combination (STOP, exit 3); goal with
            // --opt-engine=native was refused by GuardNativeCriteria only after the run folder existed. A refusal that
            // can be decided from the command line is a usage error like every check above: exit 2, nothing run. The
            // checks in the evaluators stay as the second line.
            string? criteriaError = CriteriaUsageError(o);
            if (criteriaError != null)
            {
                Console.WriteLine("[WFO] usage error: " + criteriaError);
                return 2;
            }
            Console.WriteLine("[WFO] " + DescribeMode(o) + " | range " + D(o.Start) + ".." + D(o.End) + " | " + windows.Count + " window(s)");
            Console.WriteLine("[WFO] optimized: " + string.Join(", ", o.OptNames) + " | base: " + o.Ctx.BaseConfigField + " | out: " + o.OutDir);
            foreach (Window w in windows)
            {
                Console.WriteLine($"[WFO]   w{w.Index:D2}  IS {D(w.IsStart)}..{D(w.IsEnd)} ({Days(w.IsStart, w.IsEnd)} d)  "
                    + (w.HasTest ? $"test {D(w.OosStart)}..{D(w.OosEnd)} ({Days(w.OosStart, w.OosEnd)} d)" : "no test - parameter set for live trading"));
            }
            string? layout = TestLayout(windows);
            if (layout != null)
            {
                Console.WriteLine("[WFO] note: test segments " + layout + " - the test totals in the summary " + (layout == "overlap" ? "count overlapping days more than once" : "leave the gap days out"));
            }
            if (o.Plan)
            {
                Console.WriteLine("[WFO] --wfo-plan: windows only, no run");
                return 0;
            }
            // A walk-forward test judges a procedure, never a fixed set: the base configuration takes part in a window's test
            // only if none of the data it has seen lies in that test. Its provenance (sidecar, else the git rule, else unknown =
            // everything seen) is read once here; a malformed sidecar stops the run before any child starts.
            try
            {
                o.BaseProvenance = Provenance.Load(o.Ctx.BaseConfigField);
            }
            catch (Exception ex) when (ex is FileNotFoundException || ex is InvalidDataException || ex is ArgumentException)
            {
                Console.WriteLine("[WFO] usage error: the provenance of the base configuration '" + o.Ctx.BaseConfigField + "' cannot be read: " + ex.Message);
                return 2;
            }
            Console.WriteLine("[WFO] base provenance: " + o.BaseProvenance.Rule + " | seen " + DescribeSeen(o.BaseProvenance)
                + " | a window whose test overlaps it runs no base test");
            // [TRIAL-LEDGER 12.11.2026] a host that counts trials gets every evaluated set and the stitched test path (ReportTrial,
            // StitchedOverfit); the procedure text is what every row carries (its hash identifies the procedure in the host's ledger).
            o.Ledger = host as IWfoTrialLedger;
            o.ProcedureText = ProcedureText(o);
            Console.WriteLine("[WFO] trial ledger: " + (o.Ledger != null ? "the host counts every evaluated set | procedure: " + o.ProcedureText
                : "none - the host does not count trials, the summary's overfit block stays null"));
            o.DailySource = host as IWfoDailySeriesSource;
            if (o.Ledger != null && o.DailySource != null)
                Console.WriteLine("[WFO] daily series: a report without tradeStatistics.equityRatios.periods.daily[] gets its daily equity P&L from the host");
            Directory.CreateDirectory(o.OutDir);
            // [WFO-RUN-FOLDER 19.10.2026] Every wfo run works in its OWN folder <wfo-out>\run_<yyyyMMdd_HHmmss>_<pid>\
            // (window reports, pass folders with their print logs, wfo_summary.json, wfo_windows.csv, the native work
            // dirs). Decision 19.10.2026, after an exclusive wfo.lock had stood here for 40 minutes: no locking - the
            // folders are laid out so that the CLI and every wfo stay multi-instance capable - so any number of wfo
            // runs may share one --wfo-out at the same time and none can touch another's files.
            // Measured 19.10.2026 11:42-11:55 (two starts of one WFO batch on one folder): both runs started every
            // pass child with the same --report-json and the same print log, the later child deleted the earlier one's
            // print log at its start (StartChild below, the host's bridge reset), both appended - "2 different
            // [EQDD-CALMAR] lines", exit 3. --wfo-resume continues a run by naming THAT run's folder as --wfo-out (it is
            // recognised by the wfo_run.json inside); see EnterRunFolder.
            string? runFolderError = EnterRunFolder(o, host, args);
            if (runFolderError != null)
            {
                Console.WriteLine("[WFO] usage error: " + runFolderError);
                return 2;
            }
            List<Dictionary<string, object?>> rows = new List<Dictionary<string, object?>>();
            int exitCode = 0;
            string? failure = null;
            try
            {
                foreach (Window w in windows)
                {
                    rows.Add(RunWindow(o, w, host));
                    WriteSummary(o, windows, rows, null);
                }
                StitchedOverfit(o, windows, rows);
            }
            catch (WfoStopException ex)
            {
                failure = ex.Message;
                exitCode = 3;
                Console.WriteLine("[WFO] STOP: " + ex.Message);
            }
            WriteSummary(o, windows, rows, failure);
            PrintTable(rows);
            return exitCode;
        }

        // [WFO-RUN-FOLDER] The marker file that makes a folder a run folder (and names the run: pid, executable, the
        // base --wfo-out and the arguments). A reader lists <wfo-out>\run_* and takes wfo_summary.json from each.
        private const string RunMarker = "wfo_run.json";

        // Moves o.OutDir onto this run's own folder. Given a run folder (marker inside) it is used as it is - that is how
        // --wfo-resume continues a stopped run. Given the base folder: with --wfo-resume and existing run folders the
        // answer is a usage error (which run?); otherwise a new run_<stamp>_<pid> folder is created. Returns the usage
        // error text, or null when o.OutDir is set.
        private static string? EnterRunFolder(Options o, IWfoHost host, string[] args)
        {
            string given = o.OutDir;
            if (File.Exists(Path.Combine(given, RunMarker)))
            {
                Console.WriteLine("[WFO] run folder (given): " + given
                    + (o.Resume ? "  (--wfo-resume: children with a complete report are skipped)" : ""));
                return null;
            }
            string[] runs = Directory.GetDirectories(given, "run_*");
            if (o.Resume && runs.Length > 0)
            {
                Array.Sort(runs, StringComparer.OrdinalIgnoreCase);
                return "--wfo-resume continues ONE run: pass that run's folder as --wfo-out. " + given + " holds " + runs.Length
                    + " run folder(s): " + string.Join(", ", runs.Select((string r) => Path.GetFileName(r)));
            }
            int pid = Process.GetCurrentProcess().Id;
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string run = Path.Combine(given, "run_" + stamp + "_" + pid);
            for (int n = 2; Directory.Exists(run); n++)
            {
                run = Path.Combine(given, "run_" + stamp + "_" + pid + "_" + n);
            }
            Directory.CreateDirectory(run);
            string marker = "{\n  \"pid\": " + pid + ",\n  \"executable\": " + JsonSerializer.Serialize(host.ExePath)
                + ",\n  \"baseOut\": " + JsonSerializer.Serialize(given) + ",\n  \"args\": " + JsonSerializer.Serialize(args) + "\n}\n";
            File.WriteAllText(Path.Combine(run, RunMarker), marker, new UTF8Encoding(false));
            Console.WriteLine("[WFO] run folder: " + run
                + (o.Resume ? "  (--wfo-resume: no run folder under " + given + " yet - a new run; to continue a run pass its folder as --wfo-out)" : ""));
            o.OutDir = run;
            return null;
        }

        private static Options Parse(string[] args, IWfoHost host)
        {
            Options o = new Options();
            List<string> positional = new List<string>();
            Dictionary<string, string?> wfo = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string?> identity = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> identityKeys = new HashSet<string>(host.IdentityKeys, StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                if (!a.StartsWith("--", StringComparison.Ordinal))
                {
                    positional.Add(a);
                    continue;
                }
                int eq = a.IndexOf('=');
                string key = (eq < 0 ? a.Substring(2) : a.Substring(2, eq - 2)).Trim();
                string? value = eq < 0 ? null : a.Substring(eq + 1);
                if (ForbiddenKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    throw new WfoUsageException("--" + key + " is set per window by wfo, do not pass it");
                }
                if (identityKeys.Contains(key))
                {
                    identity[key] = value;
                }
                else if (WfoKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    wfo[key] = value;
                }
                else if (OptimizeOnlyKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    if (string.Equals(key, "opt", StringComparison.OrdinalIgnoreCase))
                    {
                        o.OptSpec = value ?? throw new WfoUsageException("--opt needs ranges");
                    }
                    o.OptimizeOnly.Add(a);
                }
                else
                {
                    o.Common.Add(a);
                }
            }
            if (positional.Count != host.PositionalCount)
            {
                throw new WfoUsageException("expected " + host.PositionalCount + " positional argument(s), got " + positional.Count);
            }
            o.Ctx = host.Resolve(positional, identity);
            if (o.OptSpec.Length == 0)
            {
                throw new WfoUsageException("--opt is required");
            }
            // parameter names of the --opt list: "Name:min:max[:step]", "Name:A|B", "Name:*", separated by ','
            o.OptNames = o.OptSpec.Split(',').Select((string part) => part.Split(':')[0].Trim()).Where((string n) => n.Length > 0).ToArray();
            o.Start = Day(Required(wfo, "start"), "start");
            o.End = Day(Required(wfo, "end"), "end");
            if (o.End < o.Start)
            {
                throw new WfoUsageException("--end before --start");
            }
            o.Plan = Flag(wfo, "wfo-plan");
            o.Concurrent = Flag(wfo, "wfo-concurrent");
            o.Resume = Flag(wfo, "wfo-resume");
            if (wfo.TryGetValue("wave-gate", out string? gate))
            {
                if (string.IsNullOrWhiteSpace(gate))
                {
                    throw new WfoUsageException("--wave-gate needs a command (run before every wave of child processes; {n} = the number of children of the wave)");
                }
                o.WaveGate = gate!.Trim();
            }
            if (wfo.TryGetValue("opt-engine", out string? optEngine) && !string.IsNullOrWhiteSpace(optEngine))
            {
                o.OptEngine = optEngine.Trim().ToLowerInvariant();
                if (o.OptEngine != "backtest" && o.OptEngine != "native")
                {
                    throw new WfoUsageException("--opt-engine=" + optEngine + " is not known (backtest | native)");
                }
            }
            // The backtest engine needs the shared WfoCore optimizer; the native engine needs the host to translate
            // the optimize options to its tool. A host that cannot translate falls back to spawning the raw optimize
            // child; where the platform's `optimize` does not know the engine's optimize options, the
            // host MUST implement IWfoOptimizeTranslator - checked when the engine is actually used, per window.

            if (!o.Plan || wfo.ContainsKey("wfo-out"))
            {
                o.OutDir = Path.GetFullPath(Required(wfo, "wfo-out"));
            }
            bool window = wfo.ContainsKey("wfo-is") || wfo.ContainsKey("wfo-oos") || wfo.ContainsKey("wfo-step");
            bool cycleMode = wfo.ContainsKey("wfo-cycles") || wfo.ContainsKey("wfo-period") || wfo.ContainsKey("wfo-split");
            o.Dynamic = Flag(wfo, "wfo-dynamic");
            if (!o.Dynamic)
            {
                // [DYNAMIC-ONLY-KEYS 01.11.2026] the four keys of the dynamic walk-forward are read only under --wfo-dynamic; without
                // it they were accepted and did nothing (measured with --wfo-plan in the window mode: --wfo-seed=7 ran to exit 0
                // without a word). Every option works or the run is a usage error, before the first child.
                string[] dynamicOnly = { "wfo-is-bars", "wfo-max-steps", "wfo-keep-passes", "wfo-seed" };
                string[] given = dynamicOnly.Where((string k) => wfo.ContainsKey(k)).Select((string k) => "--" + k).ToArray();
                if (given.Length > 0)
                {
                    throw new WfoUsageException(string.Join(", ", given) + " only with --wfo-dynamic (the dynamic walk-forward); the window mode and the cycle mode do not use "
                        + (given.Length == 1 ? "it" : "them"));
                }
            }
            if (o.Dynamic)
            {
                if (window || cycleMode || wfo.ContainsKey("wfo-anchored") || wfo.ContainsKey("wfo-final"))
                {
                    throw new WfoUsageException("--wfo-dynamic has no time windows: it takes --wfo-is-bars, not the window mode or the cycle mode");
                }
                o.Mode = "dynamic";
                o.IsBars = Positive(Required(wfo, "wfo-is-bars"), "wfo-is-bars");
                o.MaxSteps = wfo.ContainsKey("wfo-max-steps") ? Positive(Required(wfo, "wfo-max-steps"), "wfo-max-steps") : 0;
                o.KeepPasses = Flag(wfo, "wfo-keep-passes");
                o.Seed = wfo.ContainsKey("wfo-seed") ? Positive(Required(wfo, "wfo-seed"), "wfo-seed") : o.Seed;
            }
            else if (window == cycleMode)
            {
                throw new WfoUsageException("give either the window mode (--wfo-is + --wfo-oos [+ --wfo-step]) or the cycle mode (--wfo-cycles or --wfo-period [+ --wfo-split])");
            }
            if (window)
            {
                o.Mode = "window";
                o.Is = SpanOf(Required(wfo, "wfo-is"), "wfo-is");
                o.Oos = SpanOf(Required(wfo, "wfo-oos"), "wfo-oos");
                o.Step = wfo.ContainsKey("wfo-step") ? SpanOf(Required(wfo, "wfo-step"), "wfo-step") : o.Oos;
                o.Anchored = Flag(wfo, "wfo-anchored");
                o.Final = Flag(wfo, "wfo-final");
            }
            else if (!o.Dynamic)
            {
                o.Mode = "cycles";
                o.SplitPercent = wfo.ContainsKey("wfo-split") ? Positive(Required(wfo, "wfo-split"), "wfo-split") : 85;
                if (o.SplitPercent >= 100)
                {
                    throw new WfoUsageException("--wfo-split=" + o.SplitPercent + " must be below 100 (training share in percent)");
                }
                bool hasCycles = wfo.ContainsKey("wfo-cycles");
                if (hasCycles == wfo.ContainsKey("wfo-period"))
                {
                    throw new WfoUsageException("the cycle mode needs either --wfo-cycles (number of cycles) or --wfo-period (length of one cycle), not both");
                }
                if (hasCycles)
                {
                    string cyclesText = Required(wfo, "wfo-cycles");
                    if (!int.TryParse(cyclesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cycles) || Math.Abs(cycles) < 2)
                    {
                        throw new WfoUsageException("--wfo-cycles=" + cyclesText + " must be >= 2 (rolling) or <= -2 (anchored)");
                    }
                    if (Flag(wfo, "wfo-anchored"))
                    {
                        throw new WfoUsageException("with --wfo-cycles the sign decides (negative = anchored); --wfo-anchored belongs to --wfo-period and the window mode");
                    }
                    o.Cycles = Math.Abs(cycles);
                    o.Anchored = cycles < 0;
                }
                else
                {
                    o.Period = SpanOf(Required(wfo, "wfo-period"), "wfo-period");
                    o.Anchored = Flag(wfo, "wfo-anchored");
                }
                Flag(wfo, "wfo-final");      // validated only: the last cycle is always the live window
                o.Final = true;
            }
            // Ensure the host's required common flags are present.
            foreach (string flag in o.Ctx.ExtraCommonFlags)
            {
                string flagKey = flag.StartsWith("--", StringComparison.Ordinal) ? flag.Substring(2) : flag;
                int fe = flagKey.IndexOf('=');
                if (fe >= 0) flagKey = flagKey.Substring(0, fe);
                if (!o.Common.Any((string a) => a.StartsWith("--" + flagKey, StringComparison.OrdinalIgnoreCase)))
                {
                    o.Common.Add(flag);
                }
            }
            return o;
        }

        private static string Required(Dictionary<string, string?> wfo, string key)
        {
            if (!wfo.TryGetValue(key, out string? v) || string.IsNullOrWhiteSpace(v))
            {
                throw new WfoUsageException("--" + key + " is required");
            }
            return v!;
        }

        // a switch: absent = false, "--key" or "--key=true" = true, "--key=false" = false
        private static bool Flag(Dictionary<string, string?> wfo, string key)
        {
            if (!wfo.TryGetValue(key, out string? v))
            {
                return false;
            }
            if (v == null || v.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (v.Trim().Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            throw new WfoUsageException("--" + key + "=" + v + " is not a switch (give --" + key + ", --" + key + "=true or --" + key + "=false)");
        }

        private static DateTime Day(string text, string key)
        {
            if (!DateTime.TryParseExact(text.Trim(), "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime d))
            {
                throw new WfoUsageException("--" + key + "=" + text + " is not DD/MM/YYYY");
            }
            return d.Date;
        }

        private static int Positive(string text, string key)
        {
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) || v <= 0)
            {
                throw new WfoUsageException("--" + key + "=" + text + " is not a positive integer");
            }
            return v;
        }

        private static Span SpanOf(string text, string key)
        {
            string number = text.Trim().ToLowerInvariant();
            char unit = 'd';
            if (number.Length > 0 && "dwmy".IndexOf(number[number.Length - 1]) >= 0)
            {
                unit = number[number.Length - 1];
                number = number.Substring(0, number.Length - 1);
            }
            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n <= 0)
            {
                throw new WfoUsageException("--" + key + "=" + text + " is not a window length N[d|w|m|y] with N > 0 (d = days, the default; w = weeks; m = calendar months; y = calendar years)");
            }
            return new Span(n, unit);
        }

        private static string DescribeMode(Options o)
        {
            if (o.Mode == "window")
            {
                string step = o.Step.N == o.Oos.N && o.Step.Unit == o.Oos.Unit ? o.Step + " (= test period)" : o.Step.ToString();
                return $"window mode (NinjaTrader): optimization period {o.Is}, test period {o.Oos}, step {step}, {(o.Anchored ? "anchored" : "rolling")}{(o.Final ? ", final live window" : "")}{(o.Concurrent ? ", children in pairs (--wfo-concurrent)" : "")}{(o.Resume ? ", resume (children with a report are skipped)" : "")}";
            }
            return $"cycle mode: {(o.Period.HasValue ? "cycle length " + o.Period.Value + " -> " : "")}{o.Cycles} cycles ({(o.Anchored ? "anchored" : "rolling")}), training share {o.SplitPercent} %, training {o.TrainDays} d, test {o.TestDays} d, last cycle = live window{(o.Concurrent ? ", children in pairs (--wfo-concurrent)" : "")}{(o.Resume ? ", resume (children with a report are skipped)" : "")}";
        }

        private static List<Window> BuildWindows(Options o)
        {
            List<Window> list = o.Mode == "window" ? BuildWindowMode(o) : BuildCycles(o);
            if (list.Count((Window w) => w.HasTest) == 0)
            {
                throw new WfoUsageException("the range " + D(o.Start) + ".." + D(o.End) + " (" + Days(o.Start, o.End) + " d) holds no window with a test segment for these settings");
            }
            // [WFO-NO-OVERLAP 24.10.2026] Overlapping test segments (window mode with --wfo-step < --wfo-oos; the cycle
            // mode's are contiguous by construction) count a trade in the overlap in every window that holds it - measured on
            // one host: the test total -150 instead of -3500. Until today only a note; now a usage
            // error for every host.
            List<Window> tested = list.Where((Window w) => w.HasTest).ToList();
            for (int i = 1; i < tested.Count; i++)
            {
                if (tested[i].OosStart <= tested[i - 1].OosEnd)
                {
                    throw new WfoUsageException($"test windows overlap (--wfo-step < --wfo-oos): w{tested[i].Index:D2} test "
                        + D(tested[i].OosStart) + ".." + D(tested[i].OosEnd) + $" overlaps w{tested[i - 1].Index:D2} test "
                        + D(tested[i - 1].OosStart) + ".." + D(tested[i - 1].OosEnd)
                        + " - a trade in the overlap would be counted in both windows; use --wfo-step >= --wfo-oos");
                }
            }
            return list;
        }

        // [WFO-TRADING-CALENDAR 24.10.2026] A test window without a trading day has no trade of its own (IWfoTradingCalendar,
        // IWfoHost.cs). Asked only when the host implements the calendar; a usage error naming the window.
        private static void RefuseTestWindowsWithoutTradingDay(List<Window> windows, IWfoHost host)
        {
            if (!(host is IWfoTradingCalendar calendar))
            {
                return;
            }
            foreach (Window w in windows.Where((Window w) => w.HasTest))
            {
                if (!calendar.HasTradingDay(w.OosStart, w.OosEnd))
                {
                    throw new WfoUsageException($"test window w{w.Index:D2} " + D(w.OosStart) + ".." + D(w.OosEnd) + " (" + Days(w.OosStart, w.OosEnd)
                        + " d) holds no trading day (" + host.ToolName + "'s calendar) - it would have no trade of its own; choose"
                        + " --wfo-is/--wfo-oos/--wfo-step (or --wfo-cycles/--wfo-split) so that every test window holds one");
                }
            }
        }

        private static List<Window> BuildWindowMode(Options o)
        {
            List<Window> list = new List<Window>();
            for (int k = 0; ; k++)
            {
                int m = k * o.Step.Months;
                int d = k * o.Step.Days;
                DateTime stepStart = At(o.Start, m, d);
                DateTime oosStart = At(o.Start, m + o.Is.Months, d + o.Is.Days);
                if (oosStart > o.End)
                {
                    break;
                }
                DateTime oosEnd = At(o.Start, m + o.Is.Months + o.Oos.Months, d + o.Is.Days + o.Oos.Days).AddDays(-1);
                if (oosEnd > o.End)
                {
                    oosEnd = o.End;
                }
                list.Add(new Window { Index = k + 1, IsStart = o.Anchored ? o.Start : stepStart, IsEnd = oosStart.AddDays(-1), HasTest = true, OosStart = oosStart, OosEnd = oosEnd });
            }
            if (o.Final)
            {
                DateTime isStart = o.Anchored ? o.Start : At(o.End.AddDays(1), -o.Is.Months, -o.Is.Days);
                if (isStart < o.Start)
                {
                    throw new WfoUsageException("--wfo-final: the range " + D(o.Start) + ".." + D(o.End) + " is shorter than one optimization period (" + o.Is + ")");
                }
                list.Add(new Window { Index = list.Count + 1, IsStart = isStart, IsEnd = o.End, HasTest = false });
            }
            return list;
        }

        private static List<Window> BuildCycles(Options o)
        {
            int total = Days(o.Start, o.End);
            if (o.Period.HasValue)
            {
                int periodDays = Days(o.Start, At(o.Start, o.Period.Value.Months, o.Period.Value.Days).AddDays(-1));
                double trainP = periodDays * o.SplitPercent / 100.0;
                double testP = periodDays - trainP;
                int n = (int)Math.Round((total - trainP) / testP, MidpointRounding.AwayFromZero) + 1;
                if (n < 2)
                {
                    throw new WfoUsageException($"--wfo-period={o.Period.Value} ({periodDays} d) with a training share of {o.SplitPercent} % fits less than two cycles into {total} days");
                }
                o.Cycles = n;
            }
            double ratio = (100.0 - o.SplitPercent) / o.SplitPercent;     // test / train
            int train = (int)Math.Ceiling(total / (1.0 + (o.Cycles - 1) * ratio));
            int test = (total - train) / (o.Cycles - 1);
            if (test < 1)
            {
                throw new WfoUsageException($"{o.Cycles} cycles with a training share of {o.SplitPercent} % leave less than one test day in {total} days");
            }
            o.TrainDays = train;
            o.TestDays = test;
            List<Window> list = new List<Window>();
            for (int k = 1; k <= o.Cycles; k++)
            {
                DateTime isStart = o.Anchored ? o.Start : o.Start.AddDays((k - 1) * test);
                if (k < o.Cycles)
                {
                    DateTime isEnd = o.Start.AddDays(train + (k - 1) * test - 1);
                    list.Add(new Window { Index = k, IsStart = isStart, IsEnd = isEnd, HasTest = true, OosStart = isEnd.AddDays(1), OosEnd = isEnd.AddDays(test) });
                }
                else
                {
                    list.Add(new Window { Index = k, IsStart = isStart, IsEnd = o.End, HasTest = false });   // the last cycle: training until --end
                }
            }
            return list;
        }

        // null = the test segments follow each other without gap or overlap; else "overlap" or "leave gaps". Since
        // [WFO-NO-OVERLAP 24.10.2026] BuildWindows refuses an overlap, so a run only ever reports "leave gaps" here.
        private static string? TestLayout(List<Window> windows)
        {
            List<Window> tested = windows.Where((Window w) => w.HasTest).ToList();
            bool overlap = false;
            bool gap = false;
            for (int i = 1; i < tested.Count; i++)
            {
                overlap |= tested[i].OosStart <= tested[i - 1].OosEnd;
                gap |= tested[i].OosStart > tested[i - 1].OosEnd.AddDays(1);
            }
            return overlap ? "overlap" : (gap ? "leave gaps" : null);
        }

        private static Dictionary<string, object?> RunWindow(Options o, Window w, IWfoHost host)
        {
            IReadOnlyDictionary<string, string> baseValues = o.Ctx.BaseParameters;
            IReadOnlyList<string> identity = o.Ctx.IdentityArgs;
            string tag = "w" + w.Index.ToString("D2", CultureInfo.InvariantCulture);
            string isOpt = Path.Combine(o.OutDir, tag + "_is_opt.json");
            string isBase = Path.Combine(o.OutDir, tag + "_is_base.json");

            // 1+2. In-sample optimization over the --opt ranges (isOpt) and the base parameters as a one-pass baseline
            // (isBase), by the selected --opt-engine. Both engines write the same passes[] report schema that
            // ReadPasses/ParamValue below consume; everything after this line is engine-independent.
            BuildIsReports(o, w, host, tag, isOpt, isBase);
            List<JsonElement> passes = ReadPasses(isOpt);
            // [MIN-TRADES 09.11.2026] only passes with a fitness AND the IS window's minimum trades are ranked, whichever
            // engine wrote the report; none = nothing to select, the run stops (until then the window took the pass with the
            // most net profit when no pass had a fitness - the order below without a value is net profit only).
            int isDays = WindowTradingDays(w.IsStart, w.IsEnd);
            List<JsonElement> ranked = passes.Where((JsonElement p) => RankedFitness(p, isDays).HasValue).ToList();
            if (ranked.Count == 0)
            {
                int enough = passes.Count((JsonElement p) => !p.GetProperty("crashed").GetBoolean()
                    && RuleTrades(p) is int t && GoalFitnessMath.HasMinTrades(t, isDays));
                throw new WfoStopException(tag + ": none of the " + passes.Count + " IS passes can be ranked - " + enough
                    + " reach the window's minimum of " + GoalFitnessMath.MinTrades(isDays).ToString(CultureInfo.InvariantCulture)
                    + " closed trades (1 per month of " + isDays.ToString(CultureInfo.InvariantCulture) + " trading days), and "
                    + (enough == 0 ? "so no set may be selected" : "none of those has a fitness value") + ": " + isOpt);
            }
            JsonElement best = ranked
                .OrderByDescending((JsonElement p) => RankedFitness(p, isDays)!.Value)
                .ThenByDescending((JsonElement p) => Num(p, "netProfit") ?? double.NegativeInfinity)
                .First();
            Dictionary<string, string> bestValues = o.OptNames.ToDictionary((string n) => n, (string n) => ParamValue(best, n, isOpt));
            List<JsonElement> basePasses = ReadPasses(isBase);
            if (basePasses.Count != 1)
            {
                throw new WfoStopException(isBase + ": expected exactly one pass with the base parameters, found " + basePasses.Count);
            }
            JsonElement basePass = basePasses[0];
            foreach (string n in o.OptNames)
            {
                string ran = ParamValue(basePass, n, isBase);
                if (!SameValue(ran, baseValues[n]))
                {
                    throw new WfoStopException(isBase + ": parameter " + n + " ran with '" + ran + "', the base configuration says '" + baseValues[n] + "'");
                }
            }
            double? baseFitness = RankedFitness(basePass, isDays);
            double[] fitnesses = passes.Where((JsonElement p) => !p.GetProperty("crashed").GetBoolean()).Select((JsonElement p) => RankedFitness(p, isDays) ?? double.NegativeInfinity).ToArray();
            double? basePercentile = baseFitness.HasValue ? 100.0 * fitnesses.Count((double f) => f <= baseFitness.Value) / fitnesses.Length : null;

            Dictionary<string, object?> row = new Dictionary<string, object?>
            {
                ["window"] = w.Index,
                ["isStart"] = D(w.IsStart), ["isEnd"] = D(w.IsEnd), ["isDays"] = (double)Days(w.IsStart, w.IsEnd),
                ["hasTest"] = w.HasTest,
                ["oosStart"] = w.HasTest ? D(w.OosStart) : null, ["oosEnd"] = w.HasTest ? D(w.OosEnd) : null,
                ["oosDays"] = w.HasTest ? (double)Days(w.OosStart, w.OosEnd) : 0.0,
                ["isPasses"] = passes.Count,
                ["isPassesRanked"] = ranked.Count,
                ["isMinTrades"] = GoalFitnessMath.MinTrades(isDays),
                ["isBestPass"] = best.GetProperty("pass").GetInt32(),
                ["isBestFitness"] = Num(best, "fitness"),
                ["isBestNet"] = Num(best, "netProfit"),
                ["isBestTrades"] = Int(best, "totalTrades"),
                ["isBestTradeSlots"] = Int(best, "tradeSlots"),
                ["bestParameters"] = bestValues,
                ["isBaseFitness"] = baseFitness,
                ["isBaseNet"] = Num(basePass, "netProfit"),
                ["isBaseTrades"] = Int(basePass, "totalTrades"),
                ["isBaseTradeSlots"] = Int(basePass, "tradeSlots"),
                ["isBasePercentile"] = basePercentile,
                ["oosBest"] = null,
                ["oosBase"] = null,
                ["baseExcluded"] = null,
                ["winnerConfig"] = null,
                ["winnerConfigNote"] = null,
            };
            WriteWinnerConfig(o, w, host, tag, isOpt, bestValues, row);
            if (!w.HasTest)
            {
                return row;
            }

            // 3. test segment with the IS winner (command-line values beat the config), 4. with the base parameters - unless
            // the base has seen data of this test (BaseTestOverlap): then the base is no out-of-sample comparison here, its
            // test is not run and the row says why
            string oosBest = Path.Combine(o.OutDir, tag + "_oos_best.json");
            string oosBase = Path.Combine(o.OutDir, tag + "_oos_base.json");
            List<string> overrides = o.OptNames.Select((string n) => "--" + n + "=" + bestValues[n]).ToList();
            List<string> bestArgs = new[] { "backtest" }.Concat(identity).Concat(o.Common).Concat(overrides)
                .Concat(new[] { "--start=" + D(w.OosStart), "--end=" + D(w.OosEnd), "--report-json=" + oosBest }).ToList();
            List<string> baseTestArgs = new[] { "backtest" }.Concat(identity).Concat(o.Common)
                .Concat(new[] { "--start=" + D(w.OosStart), "--end=" + D(w.OosEnd), "--report-json=" + oosBase }).ToList();
            ChildSpec bestChild = new ChildSpec { Label = tag + " test best", Args = bestArgs, Report = oosBest, PrintLog = PrintLogFor(host, oosBest) };
            string? excluded = BaseTestOverlap(o, w);
            if (excluded == null)
            {
                RunPair(o, host, bestChild,
                    new ChildSpec { Label = tag + " test base", Args = baseTestArgs, Report = oosBase, PrintLog = PrintLogFor(host, oosBase) });
            }
            else
            {
                Console.WriteLine("[WFO] === " + tag + " test base: not run - " + excluded);
                RunChildren(o, host, bestChild);
            }
            string? oosCriteria = OptOnlyValue(o, "criteria");
            int oosDays = WindowTradingDays(w.OosStart, w.OosEnd);
            row["oosBest"] = ReadBacktest(oosBest, PrintLogFor(host, oosBest), o.OptNames, bestValues, oosCriteria, oosDays);
            if (excluded == null)
            {
                row["oosBase"] = ReadBacktest(oosBase, PrintLogFor(host, oosBase), o.OptNames,
                    o.OptNames.ToDictionary((string n) => n, (string n) => baseValues[n]), oosCriteria, oosDays);
            }
            row["baseExcluded"] = excluded;
            // [TRIAL-LEDGER] the two test segments are evaluated sets too (the chosen set and, where it may take part, the base)
            if (o.Ledger != null)
            {
                BacktestMetrics mb = BacktestReportReader.Read(oosBest);
                ReportTrial(o, w, "oos", bestValues, null, mb.NetProfitClosed, mb.RuleTrades, mb, oosBest);
                if (excluded == null)
                {
                    BacktestMetrics ma = BacktestReportReader.Read(oosBase);
                    ReportTrial(o, w, "oos", o.OptNames.ToDictionary((string n) => n, (string n) => baseValues[n]), null, ma.NetProfitClosed, ma.RuleTrades, ma, oosBase);
                }
            }
            return row;
        }

        // The margin around a test segment when it is compared with seen intervals (UTC): the segment's dates are whole
        // days in the host's own time zone, which may lie up to a day either side of UTC - an overlap is counted rather than
        // missed.
        private static readonly TimeSpan SeenMargin = TimeSpan.FromDays(1);

        // Null when the base configuration may take part in the window's test (none of the intervals it has seen overlaps
        // [test start, test end + 1 day) widened by SeenMargin on both sides), else the reason that the window row and the
        // console carry: the rule by which its provenance was found and the first overlapping interval.
        private static string? BaseTestOverlap(Options o, Window w)
        {
            ConfigProvenance p = o.BaseProvenance ?? throw new InvalidOperationException("the base provenance was not loaded");
            DateTime lo = DateTime.SpecifyKind(w.OosStart.Date, DateTimeKind.Utc) - SeenMargin;
            DateTime hi = DateTime.SpecifyKind(w.OosEnd.Date, DateTimeKind.Utc).AddDays(1) + SeenMargin;
            foreach (ProvenanceSeen s in p.Seen)
            {
                if (s.FromUtc < hi && s.ToUtc > lo)
                {
                    return p.Rule + ", seen " + Utc(s.FromUtc) + ".." + Utc(s.ToUtc) + " overlaps the test " + D(w.OosStart) + ".." + D(w.OosEnd);
                }
            }
            return null;
        }

        private static string Utc(DateTime t)
        {
            if (t == DateTime.MinValue)
                return "-inf";
            if (t == DateTime.MaxValue)
                return "+inf";
            return t.ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }

        private static string DescribeSeen(ConfigProvenance p)
        {
            return string.Join(", ", p.Seen.Select((ProvenanceSeen s) => Utc(s.FromUtc) + ".." + Utc(s.ToUtc)));
        }

        // A UTC time in the form the provenance reader takes (round-trip, with Z), the open ends included.
        private static string IsoUtc(DateTime t)
        {
            return DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
        }

        // Each window's chosen set as a file the host writes (IWfoConfigWriter), with a provenance sidecar next to it in the
        // format Provenance reads: the window's decision has seen its in-sample days (widened by SeenMargin, as the test
        // segments in BaseTestOverlap), and every parameter it did not optimize comes from the base configuration, whose own
        // seen intervals the sidecar carries as a second decision. So a later run of that file - the window without a test
        // gives the live set - knows what it has seen. The sidecar is read back through Provenance.Load before the window goes
        // on: a file the reader would refuse stops the run.
        private static void WriteWinnerConfig(Options o, Window w, IWfoHost host, string tag, string isOptReport,
            Dictionary<string, string> bestValues, Dictionary<string, object?> row)
        {
            if (!(host is IWfoConfigWriter writer))
            {
                row["winnerConfigNote"] = host.ToolName + " writes no configuration file (it does not implement IWfoConfigWriter)";
                return;
            }
            ConfigProvenance b = o.BaseProvenance ?? throw new InvalidOperationException("the base provenance was not loaded");
            string file = writer.WriteConfig(bestValues, Path.Combine(o.OutDir, tag + "_winner"));
            if (string.IsNullOrEmpty(file) || !File.Exists(file))
            {
                throw new WfoStopException(tag + ": the host reported the winner configuration '" + file + "', but there is no such file");
            }
            string now = IsoUtc(DateTime.UtcNow);
            DateTime from = DateTime.SpecifyKind(w.IsStart.Date, DateTimeKind.Utc) - SeenMargin;
            DateTime to = DateTime.SpecifyKind(w.IsEnd.Date, DateTimeKind.Utc).AddDays(1) + SeenMargin;
            List<Dictionary<string, object?>> baseSeen = b.Seen.Select((ProvenanceSeen s) => new Dictionary<string, object?>
            {
                ["fromUtc"] = IsoUtc(s.FromUtc), ["toUtc"] = IsoUtc(s.ToUtc), ["symbols"] = s.Symbols, ["dataSource"] = s.DataSource,
            }).ToList();
            // the bot's NAME, never a machine path: a host whose algo field is a file path (cTrader: the .algo) gives its stem,
            // a host that names the strategy itself gives the name - a ledger folder is built from it (measured 12.11.2026: a
            // winner sidecar with the full .algo path as bot.name made the next run's ledger refuse the folder name)
            string botName = !string.IsNullOrWhiteSpace(b.BotName) ? b.BotName!
                : (!string.IsNullOrWhiteSpace(o.Ctx.AlgoField) ? BotNameOf(o.Ctx.AlgoField) : host.ToolName);
            Dictionary<string, object?> sidecar = new Dictionary<string, object?>
            {
                ["format"] = Provenance.Format,
                ["config"] = new Dictionary<string, object?> { ["file"] = Path.GetFileName(file), ["sha256"] = Provenance.Sha256OfFile(file) },
                ["bot"] = new Dictionary<string, object?> { ["name"] = botName, ["tuple"] = b.BotTuple },
                ["decisions"] = new List<Dictionary<string, object?>>
                {
                    new Dictionary<string, object?>
                    {
                        ["decidedBy"] = "WfoCore window " + tag,
                        ["procedure"] = "walk-forward " + DescribeMode(o) + ", in-sample " + D(w.IsStart) + ".." + D(w.IsEnd)
                            + ", optimized " + string.Join(", ", o.OptNames),
                        ["decidedUtc"] = now,
                        ["sourceRuns"] = new[] { isOptReport },
                        ["seen"] = new[]
                        {
                            new Dictionary<string, object?> { ["fromUtc"] = IsoUtc(from), ["toUtc"] = IsoUtc(to), ["symbols"] = new[] { "*" }, ["dataSource"] = "*" },
                        },
                    },
                    new Dictionary<string, object?>
                    {
                        ["decidedBy"] = "base configuration",
                        ["procedure"] = "the parameters this walk-forward did not optimize, " + b.Rule,
                        ["decidedUtc"] = now,
                        ["sourceRuns"] = new[] { b.ConfigPath },
                        ["seen"] = baseSeen,
                    },
                },
            };
            string path = Provenance.SidecarPath(file);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(sidecar, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);   // net48 File.Move has no overwrite overload
            File.Move(path + ".tmp", path);
            try
            {
                Provenance.Load(file);
            }
            catch (InvalidDataException ex)
            {
                throw new WfoStopException(tag + ": the provenance sidecar written for the winner configuration does not read back: " + ex.Message);
            }
            row["winnerConfig"] = file;
            Console.WriteLine("[WFO] === " + tag + " winner configuration: " + file + " (+ provenance sidecar)");
        }

        // ---- [WFO-OPT-ENGINE 13.10.2026] in-sample optimizer: native optimize child vs WfoCore ParamOptimizer over backtests ----

        // Produces the window's isOpt (all --opt combinations) and isBase (base parameters, one pass) reports with the
        // engine chosen by --opt-engine. Both engines write the same passes[] schema that ReadPasses/ParamValue consume.
        private static void BuildIsReports(Options o, Window w, IWfoHost host, string tag, string isOpt, string isBase)
        {
            if (o.OptEngine == "backtest")
            {
                BuildIsReportsByBacktest(o, w, host, tag, isOpt, isBase);
                return;
            }
            // "native" with a host that can translate to its platform optimizer: run the native
            // optimizer, read its passes back, score them with the SAME fitness rule as the backtest engine.
            if (host is IWfoOptimizeTranslator translator)
            {
                BuildIsReportsByNative(o, w, host, translator, tag, isOpt, isBase);
                return;
            }
            // "native" without a translator: spawn the host executable's own `optimize` child.
            // Each of the two optimize children runs its passes --parallel at once, so its wave gate asks for --parallel
            // cores, as the translator path does (BuildIsReportsByNative) - [WAVE-GATE 09.11.2026]: until then RunPair
            // gated them with n=1 (measured 02.11.2026: "gate before w02 IS optimize (n=1)" for an
            // optimize child with --parallel=2).
            IReadOnlyList<string> identity = o.Ctx.IdentityArgs;
            IReadOnlyDictionary<string, string> baseValues = o.Ctx.BaseParameters;
            string first = o.OptNames[0];
            int optimizeCores = Math.Max(1, OptOnlyInt(o, "parallel", 1));
            List<string> optArgs = new[] { "optimize" }.Concat(identity).Concat(o.OptimizeOnly).Concat(o.Common)
                .Concat(new[] { "--start=" + D(w.IsStart), "--end=" + D(w.IsEnd), "--opt-report=" + isOpt }).ToList();
            List<string> baseOptOnly = o.OptimizeOnly.Where((string a) => !a.StartsWith("--opt=", StringComparison.OrdinalIgnoreCase)).ToList();
            baseOptOnly.Add("--opt=" + first + ":" + baseValues[first] + ":" + baseValues[first]);
            List<string> baseArgs = new[] { "optimize" }.Concat(identity).Concat(baseOptOnly).Concat(o.Common)
                .Concat(new[] { "--start=" + D(w.IsStart), "--end=" + D(w.IsEnd), "--opt-report=" + isBase }).ToList();
            // [TRIAL-LEDGER 21.11.2026] a child that runs now is reported to the ledger afterwards; one --wfo-resume skips
            // (its report is complete) was reported by the run that made it - the same rule as on the translator path
            bool optRuns = !(o.Resume && ReportComplete(isOpt));
            bool baseRuns = !(o.Resume && ReportComplete(isBase));
            RunPair(o, host,
                new ChildSpec { Label = tag + " IS optimize", Args = optArgs, Report = isOpt, PrintLog = PrintLogFor(host, isOpt), Cores = optimizeCores },
                new ChildSpec { Label = tag + " IS base", Args = baseArgs, Report = isBase, PrintLog = PrintLogFor(host, isBase), Cores = optimizeCores });
            if (optRuns) ReportChildTrials(o, w, isOpt);
            if (baseRuns) ReportChildTrials(o, w, isBase);
        }

        // native engine with a translator: the host's own optimizer searches the --opt space in one
        // run (it owns the grid/genetic generation and the parallelism), writes its native result, and the host reads
        // it back as raw passes. isOpt = the whole space; isBase = one pass with every optimized parameter fixed to its
        // base value. The fitness and the passes[] report are produced here, identically to the backtest engine, so the
        // whole walk-forward geometry is engine-independent. Any grid difference the native optimizer has (e.g. a point
        // dropped by floating-point range drift) is the native optimizer's own behaviour and shows in its passes as-is.
        private static void BuildIsReportsByNative(Options o, Window w, IWfoHost host, IWfoOptimizeTranslator translator, string tag, string isOpt, string isBase)
        {
            string method = (OptOnlyValue(o, "optimizer") ?? "grid").Trim();
            string? criteria = OptOnlyValue(o, "criteria");
            int parallel = OptOnlyInt(o, "parallel", 1);
            IReadOnlyDictionary<string, string> baseValues = o.Ctx.BaseParameters;
            // Calmar needs the drawdown on the start balance, which the native result does not carry; refuse it loud
            // (before running) rather than rank on a wrong or missing number. Other criteria are checked by Metric.
            if (!IsCustomFitness(criteria)) GuardNativeCriteria(criteria);
            string workDir = Path.Combine(o.OutDir, tag + "_native");
            // [WFO-EXPECTED-PASSES 30.10.2026] the pass count a complete run must deliver: the grid size for grid, one
            // pass for the base run, open for genetic
            long? expectedOpt = string.Equals(method, "genetic", StringComparison.OrdinalIgnoreCase) ? (long?)null : GridCombinations(o.OptSpec);

            if (o.Resume && ReportComplete(isOpt))
            {
                Console.WriteLine("[WFO] === " + tag + " IS optimize: skipped, report exists (--wfo-resume): " + isOpt);
            }
            else
            {
                WfoOptimizeRequest req = NativeRequest(o, w, criteria, method, parallel, baseValues, workDir, tag + "_is_opt", baseOnly: false);
                // [WAVE-GATE] the native optimize is ONE child that may use --parallel cores: that is what the gate is asked for
                WaveGate(o, Math.Max(1, parallel), tag + " IS optimize (native, --parallel=" + parallel.ToString(CultureInfo.InvariantCulture) + ")");
                IReadOnlyList<WfoRawPass> raw = translator.RunOptimization(req);
                ReportNativeTrials(o, w, NativeWriteReport(criteria, method, o.OptSpec, o.OptNames, raw, isOpt, expectedOpt, tag + "_is_opt", WindowTradingDays(w.IsStart, w.IsEnd)));
            }

            if (o.Resume && ReportComplete(isBase))
            {
                Console.WriteLine("[WFO] === " + tag + " IS base: skipped, report exists (--wfo-resume): " + isBase);
            }
            else
            {
                WfoOptimizeRequest req = NativeRequest(o, w, criteria, "grid", parallel, baseValues, workDir, tag + "_is_base", baseOnly: true);
                WaveGate(o, Math.Max(1, parallel), tag + " IS base (native, --parallel=" + parallel.ToString(CultureInfo.InvariantCulture) + ")");
                IReadOnlyList<WfoRawPass> raw = translator.RunOptimization(req);
                ReportNativeTrials(o, w, NativeWriteReport(criteria, "grid", o.OptSpec, o.OptNames, raw, isBase, 1L, tag + "_is_base", WindowTradingDays(w.IsStart, w.IsEnd)));
            }
        }

        // The grid size of the --opt spec (ParamOptimizer's count, the same the backtest engine evaluates); a spec the
        // optimizer cannot parse is a usage error.
        private static long GridCombinations(string optSpec)
        {
            try
            {
                return ParamOptimizer.GridCombinations(optSpec);
            }
            catch (ParamOptimizer.OptException ex)
            {
                throw new WfoUsageException("--opt: " + ex.Message);
            }
        }

        private static WfoOptimizeRequest NativeRequest(Options o, Window w, string? criteria, string method, int parallel,
            IReadOnlyDictionary<string, string> baseValues, string workDir, string tag, bool baseOnly)
        {
            return new WfoOptimizeRequest
            {
                IdentityArgs = o.Ctx.IdentityArgs,
                CommonArgs = o.Common,
                OptSpec = o.OptSpec,
                OptNames = o.OptNames,
                BaseValues = baseValues,
                BaseOnly = baseOnly,
                Method = method,
                Parallel = parallel,
                Criteria = criteria,
                IsStart = D(w.IsStart),
                IsEnd = D(w.IsEnd),
                WorkDir = workDir,
                Tag = tag,
            };
        }

        // Scores the raw passes the native optimizer produced and writes the passes[] report. The fitness is the SAME
        // as the backtest engine: ComputeFitnesses over the criteria for a metric criterion (single = signed metric,
        // several = min-max over the batch, grid-only), and the bot's own fitness for --criteria=fitness.
        // [MIN-TRADES 09.11.2026] windowDays = the IS window's Monday-Friday trading days: a pass below its minimum trades
        // stays unranked under every criterion, the bot's own --criteria=fitness included.
        private static PassResult[] NativeWriteReport(string? criteria, string method, string optSpec, string[] optNames,
            IReadOnlyList<WfoRawPass> raw, string reportPath, long? expectedPasses, string tag, int windowDays)
        {
            bool custom = IsCustomFitness(criteria);
            int n = raw.Count;
            // [WFO-EXPECTED-PASSES 30.10.2026] a native optimizer that returned fewer passes than the grid has was cut
            // (terminated from outside, aborted by its engine): the best of a fragment is not the best of the window.
            // The window stops here, no report is written, so --wfo-resume runs it again. Before this check the engine
            // scored the fragment and the resume skipped the window (measured 30.10.2026: 34 of 36 passes after a
            // system restart, child exit 0).
            if (expectedPasses.HasValue && n < expectedPasses.Value)
            {
                throw new WfoStopException(tag + ": the native optimize delivered " + n + " of " + expectedPasses.Value
                    + " grid passes - the optimization is incomplete (terminated or aborted before every combination ran); "
                    + "the window is not scored, run it again (--wfo-resume repeats a window without a complete report)");
            }
            PassResult[] res = new PassResult[n];
            BacktestMetrics[] metrics = new BacktestMetrics[n];
            for (int i = 0; i < n; i++)
            {
                WfoRawPass p = raw[i];
                res[i] = new PassResult
                {
                    Pass = p.Pass,
                    Crashed = p.Crashed,
                    NetProfit = p.Crashed ? (double?)null : p.NetProfit,
                    TotalTrades = p.Crashed ? (int?)null : p.Trades,
                    TradeSlots = p.Crashed ? (int?)null : p.TradeSlots,
                    Parameters = p.Parameters,
                };
                metrics[i] = new BacktestMetrics
                {
                    Missing = p.Crashed,
                    NetProfitClosed = p.NetProfit ?? 0.0,
                    Trades = p.Trades ?? 0,
                    TradeSlots = p.Crashed ? (int?)null : p.TradeSlots,
                    ProfitFactor = p.ProfitFactor,
                    MaxEquityDrawdownPercent = p.MaxEquityDrawdownPercent,
                    MaxEquityDrawdown = p.MaxEquityDrawdownAbsolute,
                };
            }
            // [TRADE-SLOTS 21.11.2026] the native optimizer's raw passes carry no trade list, so WfoCore cannot join their
            // trades itself: a host whose native result tells the trades hands them in WfoRawPass.TradeSlots; for a pass
            // without them the minimum trades counts the closing deals - said once per report, never silently
            int withoutSlots = res.Count((PassResult r) => !r.Crashed && !r.TradeSlots.HasValue);
            if (withoutSlots > 0)
            {
                Console.WriteLine("[WFO] " + tag + ": " + withoutSlots.ToString(CultureInfo.InvariantCulture) + " of the native optimizer's passes carry no "
                    + "trades (split positions joined) - the minimum trades counts their closing deals (the native total trades), not trades "
                    + "(positions with the same symbol, direction, label, entry and close time); WfoCore's backtest engine counts trades");
            }
            if (custom)
            {
                for (int i = 0; i < n; i++)
                {
                    // [WFO-EXPECTED-PASSES] a pass the native optimizer reports as completed but without the bot's
                    // fitness cannot be ranked under --criteria=fitness: it counts as crashed (ranked last, and the
                    // report is not complete for --wfo-resume) instead of silently ranking at -infinity (measured
                    // 30.10.2026: the two passes a system restart cut had status Completed and fitness null)
                    if (!res[i].Crashed && raw[i].CustomFitness == null)
                    {
                        res[i].Crashed = true;
                        res[i].NetProfit = null;
                        res[i].TotalTrades = null;
                        res[i].TradeSlots = null;
                        Console.WriteLine("[WFO] " + tag + " pass " + raw[i].Pass + ": completed without a fitness value under --criteria=fitness - counted as crashed");
                    }
                    res[i].Fitness = res[i].Crashed || !GoalFitnessMath.HasMinTrades(raw[i].TradeSlots ?? raw[i].Trades ?? 0, windowDays) ? null : raw[i].CustomFitness;
                }
            }
            else
            {
                double?[] fit = ComputeFitnesses(metrics, res, criteria, method, windowDays);
                for (int i = 0; i < n; i++) res[i].Fitness = res[i].Crashed ? null : fit[i];
                GuardFitnessPresent(res, criteria, reportPath, windowDays);
            }
            ParamOptimizer.WritePassesReport(reportPath, optSpec, method, optNames, res, expectedPasses);
            return res;
        }

        // [TRIAL-LEDGER] the native optimizer's passes carry no report of their own: the row has fitness, net and trades only.
        private static void ReportNativeTrials(Options o, Window w, IReadOnlyList<PassResult> res)
        {
            foreach (PassResult r in res)
            {
                if (!r.Crashed)
                {
                    ReportTrial(o, w, "is", r.Parameters, r.Fitness, r.NetProfit, r.TradeSlots ?? r.TotalTrades ?? 0, null, "");
                }
            }
        }

        // [TRIAL-LEDGER 21.11.2026] The passes of a host's own optimize child (the native engine without a translator), read
        // back from the child's passes[] report: every completed pass is one evaluated set, exactly as on the translator
        // path (ReportNativeTrials) - until then this path reported no in-sample row at all (measured on a host with its
        // own optimize child: 0 in-sample rows next to 4 test rows, 6 in-sample rows with the backtest engine). The fitness
        // is the one the window ranks by (RankedFitness: null below the minimum trades), the trades are RuleTrades.
        private static void ReportChildTrials(Options o, Window w, string report)
        {
            if (o.Ledger == null) return;
            int isDays = WindowTradingDays(w.IsStart, w.IsEnd);
            // a report without the passes[] shape reports nothing here: ReadPasses stops the window on it right after
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(report));
            if (!doc.RootElement.TryGetProperty("passes", out JsonElement passes) || passes.ValueKind != JsonValueKind.Array) return;
            foreach (JsonElement p in passes.EnumerateArray())
            {
                if (!p.TryGetProperty("crashed", out JsonElement crashed) || crashed.ValueKind != JsonValueKind.False) continue;
                if (!p.TryGetProperty("parameters", out JsonElement ps) || ps.ValueKind != JsonValueKind.Object) continue;
                Dictionary<string, string> set = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonProperty prop in ps.EnumerateObject()) set[prop.Name] = JsonText(prop.Value);
                ReportTrial(o, w, "is", set, RankedFitness(p, isDays), Num(p, "netProfit"), RuleTrades(p) ?? 0, null, "");
            }
        }

        // --criteria=fitness|custom: the native optimizer ranked by the bot's own GetFitness (the one criterion the
        // backtest engine cannot score); the raw pass carries that value and the engine uses it verbatim.
        private static bool IsCustomFitness(string? criteria)
        {
            if (string.IsNullOrWhiteSpace(criteria)) return false;
            foreach (string part in criteria.Split(','))
            {
                string key = part.Split(':')[0].Trim().ToLowerInvariant();
                if (key == "fitness" || key == "custom") return true;
            }
            return false;
        }

        // [GOAL-CRITERION 21.10.2026] --criteria=goal (Quantrosoft's goal of every evaluation and optimization):
        // the one ranking number GoalFitnessMath.GoalFitness of 1. evenness (Pearson r of the closed-trade balance
        // curve against time), 2. Calmar on the bot's own equity drawdown (the [EQDD-CALMAR] print line or the report's
        // equity.equityDrawdownOnStart), 3. winning trades per calendar month - computed from the pass report's
        // history.items[] with the formulas of GoalFitnessMath and the window's trading-day
        // count. It stands alone: it already folds the three goals, so combining it with other criteria
        // is refused. Backtest engine only: the native optimizer result carries neither the trade list nor the
        // equity drawdown (GuardNativeCriteria).
        private const string GoalNeedsBacktestEngine = "--opt-engine=native cannot rank by --criteria=goal: the native optimizer result carries "
            + "neither the trade list nor the equity drawdown. Use --opt-engine=backtest for goal.";

        // the --criteria errors that the command line alone decides (Run refuses them before any child runs, exit 2)
        private static string? CriteriaUsageError(Options o)
        {
            string? criteria = OptOnlyValue(o, "criteria");
            bool goal;
            try
            {
                goal = IsGoal(criteria);
            }
            catch (WfoStopException ex)
            {
                return ex.Message;
            }
            if (goal && o.OptEngine != "backtest") return GoalNeedsBacktestEngine;
            // [CRITERIA-USAGE 30.10.2026] the two other engine/criteria mismatches the command line alone decides. Measured
            // 30.10.2026 (a probe cBot on EURUSD h1 ticks, grid 3x3): --opt-engine=backtest --criteria=fitness
            // ran all nine IS backtests of w01 (41 s each) before ParseCriteria refused it (STOP, exit 3); --criteria=Calmar
            // with the native engine was refused by GuardNativeCriteria only after the run folder existed. Both are usage
            // errors here: exit 2, nothing run. The checks in the evaluators stay as the second line.
            if (o.OptEngine == "backtest" && IsCustomFitness(criteria)) return FitnessNeedsNativeEngine(criteria);
            if (o.OptEngine != "backtest" && !IsCustomFitness(criteria))
            {
                try
                {
                    GuardNativeCriteria(criteria);
                }
                catch (WfoStopException ex)
                {
                    return ex.Message;
                }
            }
            return null;
        }

        // the message for --opt-engine=backtest with the cBot's custom fitness, named by the key the user wrote
        private static string FitnessNeedsNativeEngine(string? criteria)
        {
            string key = (criteria ?? "").Split(',').Select((string p) => p.Split(':')[0].Trim())
                .FirstOrDefault((string k) => k.ToLowerInvariant() == "fitness" || k.ToLowerInvariant() == "custom") ?? "fitness";
            return "--opt-engine=backtest cannot score --criteria=" + key
                + " (the bot's custom GetFitness runs only in the platform optimizer); use --opt-engine=native";
        }

        private static bool IsGoal(string? criteria)
        {
            if (string.IsNullOrWhiteSpace(criteria)) return false;
            string[] parts = criteria.Split(',').Where((string p) => p.Trim().Length > 0).ToArray();
            bool any = parts.Any((string p) => p.Split(':')[0].Trim().ToLowerInvariant() == "goal");
            if (any && parts.Length > 1)
            {
                throw new WfoStopException("--criteria=goal stands alone (it already folds evenness, Calmar and winners per month) - do not combine it with other criteria");
            }
            return any;
        }

        // The Calmar period of a window of whole days (both inclusive): its Monday-Friday trading days
        // (GoalFitnessMath.TradingDaysOfDays). [MTM-RATIOS 09.11.2026] until then the calendar days, inclusive.
        private static int WindowTradingDays(DateTime start, DateTime end)
        {
            return GoalFitnessMath.TradingDaysOfDays(start, end);
        }

        private static void GuardNativeCriteria(string? criteria)
        {
            if (string.IsNullOrWhiteSpace(criteria)) return;
            foreach (string part in criteria.Split(','))
            {
                string key = part.Split(':')[0].Trim().ToLowerInvariant();
                if (key == "goal")
                {
                    throw new WfoStopException(GoalNeedsBacktestEngine);
                }
                if (key == "calmar")
                {
                    throw new WfoStopException("--opt-engine=native cannot rank by Calmar: the native optimizer result "
                        + "carries no drawdown-on-start. Use --opt-engine=backtest for Calmar, or a criterion the native "
                        + "optimizer exposes (NetProfit, ProfitFactor, TotalTrades, MaxEquityDrawdownPercentages, MaxEquityDrawdown).");
                }
            }
        }

        // backtest engine: WfoCore's ParamOptimizer searches the --opt space, evaluating each combination with a real
        // `backtest` child (host-agnostic). isOpt = the search; isBase = one pass with
        // the base configuration (the numeric optimized parameters fixed to their base value - OptNames[0] is numeric
        // by Parse - the enum ones kept by the base config, so it is exactly one combination of the whole base).
        private static void BuildIsReportsByBacktest(Options o, Window w, IWfoHost host, string tag, string isOpt, string isBase)
        {
            IReadOnlyDictionary<string, string> baseValues = o.Ctx.BaseParameters;
            string method = (OptOnlyValue(o, "optimizer") ?? "grid").Trim();
            string? criteria = OptOnlyValue(o, "criteria");
            int parallel = OptOnlyInt(o, "parallel", 1);
            OptimizerOptions opts = new OptimizerOptions
            {
                Population = OptOnlyInt(o, "population", 30),
                MaxIterations = OptOnlyInt(o, "max-iterations", 20),
                Stagnation = OptOnlyInt(o, "stagnation", 5),
                Top = OptOnlyInt(o, "top", 0),
            };
            if (o.Resume && ReportComplete(isOpt))
            {
                Console.WriteLine("[WFO] === " + tag + " IS optimize: skipped, report exists (--wfo-resume): " + isOpt);
            }
            else
            {
                BacktestEvaluator ev = new BacktestEvaluator(o, w, host, criteria, method, tag + "_is_opt", parallel);
                if (RunParamOptimizer(o.OptSpec, method, opts, ev, isOpt) != 0)
                    throw new WfoStopException(tag + " IS optimize (backtest engine): no completed pass - " + isOpt);
            }
            string baseSpec = string.Join(",", o.OptNames
                .Where((string n) => double.TryParse(baseValues[n], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                .Select((string n) => n + ":" + baseValues[n] + ":" + baseValues[n]));
            if (o.Resume && ReportComplete(isBase))
            {
                Console.WriteLine("[WFO] === " + tag + " IS base: skipped, report exists (--wfo-resume): " + isBase);
            }
            else if (BaseFromIsPass(o, tag, isOpt, isBase, baseSpec, baseValues))
            {
                // [BASE-FROM-PASS] the base pass was one of the in-sample passes; its report is the isBase report now.
            }
            else
            {
                BacktestEvaluator ev = new BacktestEvaluator(o, w, host, criteria, "grid", tag + "_is_base", 1);
                if (RunParamOptimizer(baseSpec, "grid", opts, ev, isBase) != 0)
                    throw new WfoStopException(tag + " IS base (backtest engine): the base pass did not complete - " + isBase);
            }
        }

        // [BASE-FROM-PASS 12.11.2026] When the base configuration's optimized values equal those of a completed pass of the
        // window's in-sample optimization (same window, same build, same values after the grid's rounding - SameValue), that
        // pass IS the base pass: its entry is copied into the isBase passes[] report (one pass, expectedPasses 1, the pass
        // number kept so the source stays traceable, basePassFrom names the in-sample report) and no second backtest runs.
        // Measured before this change on a 12-month window with a 3-pass grid: the base backtest took 48 of 166 minutes of the
        // window (about 29 %) and reproduced the pass's figures. A base off the grid runs as before; the native engine's base
        // pass (a one-pass optimize) is not touched.
        private static bool BaseFromIsPass(Options o, string tag, string isOpt, string isBase, string baseSpec, IReadOnlyDictionary<string, string> baseValues)
        {
            if (!File.Exists(isOpt))
            {
                return false;
            }
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(isOpt));
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("passes", out JsonElement passes) || passes.ValueKind != JsonValueKind.Array)
            {
                return false;
            }
            foreach (JsonElement p in passes.EnumerateArray())
            {
                if (p.GetProperty("crashed").GetBoolean())
                {
                    continue;
                }
                bool same = true;
                foreach (string n in o.OptNames)
                {
                    if (!SameValue(ParamValue(p, n, isOpt), baseValues[n]))
                    {
                        same = false;
                        break;
                    }
                }
                if (!same)
                {
                    continue;
                }
                int passNo = p.GetProperty("pass").GetInt32();
                Dictionary<string, object?> report = new Dictionary<string, object?>
                {
                    ["command"] = "optimize",
                    ["optimizer"] = "grid",
                    ["opt"] = baseSpec,
                    ["parameters"] = o.OptNames.ToList(),
                    ["passCount"] = 1,
                    ["expectedPasses"] = 1L,
                    ["basePassFrom"] = new Dictionary<string, object?> { ["report"] = Path.GetFileName(isOpt), ["pass"] = passNo },
                    ["passes"] = new[] { p },
                };
                string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(isBase + ".tmp", json, new UTF8Encoding(false));
                if (File.Exists(isBase))
                {
                    File.Delete(isBase);
                }
                File.Move(isBase + ".tmp", isBase);
                Console.WriteLine("[WFO] === " + tag + " IS base: taken from " + Path.GetFileName(isOpt) + " pass " + passNo.ToString(CultureInfo.InvariantCulture)
                    + " (the same parameter values as the base configuration) - no second backtest: " + isBase);
                return true;
            }
            return false;
        }

        private static int RunParamOptimizer(string optSpec, string method, OptimizerOptions opts, IPassEvaluator ev, string report)
        {
            try
            {
                return ParamOptimizer.Run(optSpec, method, opts, ev, report, Console.WriteLine);
            }
            catch (ParamOptimizer.OptException ex)
            {
                throw new WfoStopException("backtest optimizer: " + ex.Message);
            }
        }

        // An --optimizeOnly value for a key ("--key=value" -> "value"), or null when the key was not passed.
        private static string? OptOnlyValue(Options o, string key)
        {
            string prefix = "--" + key + "=";
            foreach (string a in o.OptimizeOnly)
            {
                if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return a.Substring(prefix.Length);
                }
            }
            return null;
        }

        private static int OptOnlyInt(Options o, string key, int fallback)
        {
            string? v = OptOnlyValue(o, key);
            return v != null && int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : fallback;
        }

        // Case-insensitive copy of a parameter map (net48 Dictionary has no IReadOnlyDictionary/IEnumerable ctor).
        private static Dictionary<string, string> CopyParams(IReadOnlyDictionary<string, string> src)
        {
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> kv in src) d[kv.Key] = kv.Value;
            return d;
        }

        // Scores one parameter combination with a real `backtest` child, read back through the shared BacktestMetrics.
        // Runs up to `parallel` children at once; a child that fails or writes no report is marked a crashed pass. The
        // report keeps crashed passes (for diagnosis), but the window then hard-aborts when ReadPasses sees one (the
        // "faulty input hard-aborts" rule) - the winner never comes from a silently reduced set of survivors. The whole
        // batch's reports are read before scoring so a multi-criterion --criteria can min-max normalise across the
        // batch (grid passes the whole space in one call).
        private sealed class BacktestEvaluator : IPassEvaluator
        {
            private readonly Options _o;
            private readonly Window _w;
            private readonly IWfoHost _host;
            private readonly string? _criteria;
            private readonly string _method;
            private readonly string _stem;
            private readonly int _parallel;
            private readonly string _passDir;

            public BacktestEvaluator(Options o, Window w, IWfoHost host, string? criteria, string method, string stem, int parallel)
            {
                _o = o; _w = w; _host = host; _criteria = criteria; _method = method; _stem = stem;
                _parallel = Math.Max(1, parallel);
                _passDir = Path.Combine(o.OutDir, stem + "_passes");
                Directory.CreateDirectory(_passDir);
            }

            public IReadOnlyList<PassResult> Evaluate(IReadOnlyList<PassInput> batch)
            {
                PassResult[] res = new PassResult[batch.Count];
                BacktestMetrics[] metrics = new BacktestMetrics[batch.Count];
                int next = 0;
                while (next < batch.Count)
                {
                    // [WFO-CACHE-WARMUP 13.10.2026] The first pass runs ALONE to warm the window's cache; the rest then
                    // run in parallel. Measured 13.10.2026: N parallel backtest CHILD PROCESSES on a shared cache race
                    // on block fetch / temp-block promotion - a child stops with "invalid historical data"
                    // (CLI exit 94) when a sibling
                    // removes a block between its listing and its read (the exact same child run ALONE over the
                    // same window succeeded, EXIT 0). The native optimize (one process) never hits this. Warming once
                    // leaves every block final, so the parallel readers neither fetch nor promote temp blocks. Only
                    // when _parallel > 1 (a serial run already warms as it goes).
                    int take = (next == 0 && _parallel > 1 && batch.Count > 1)
                        ? 1
                        : Math.Min(_parallel, batch.Count - next);
                    List<int> idxs = new List<int>();
                    List<RunningChild?> childs = new List<RunningChild?>();
                    List<string> reps = new List<string>();
                    List<bool> run = new List<bool>();
                    for (int k = 0; k < take; k++)
                    {
                        int i = next + k;
                        PassInput pin = batch[i];
                        string report = Path.Combine(_passDir, "p" + pin.Pass.ToString("D5", CultureInfo.InvariantCulture) + ".json");
                        bool held = _o.Resume && PassReportHolds(report, pin);
                        if (held)
                        {
                            Console.WriteLine("[WFO] === " + _stem + " pass " + pin.Pass + ": skipped, report exists (--wfo-resume): " + report);
                        }
                        idxs.Add(i);
                        reps.Add(report);
                        run.Add(!held);
                    }
                    // [WAVE-GATE] the caller's admission control sees how many children this wave really starts (a pass
                    // taken from its report starts none); a wave that starts nothing asks nothing
                    int starting = run.Count((bool r) => r);
                    if (starting > 0)
                    {
                        WaveGate(_o, starting, _stem + " passes " + batch[next].Pass + ".." + batch[next + take - 1].Pass);
                    }
                    for (int k = 0; k < take; k++)
                    {
                        if (!run[k])
                        {
                            childs.Add(null);
                            continue;
                        }
                        PassInput pin = batch[idxs[k]];
                        string report = reps[k];
                        List<string> overrides = pin.Parameters.Select((KeyValuePair<string, string> kv) => "--" + kv.Key + "=" + kv.Value).ToList();
                        List<string> args = new[] { "backtest" }.Concat(_o.Ctx.IdentityArgs).Concat(_o.Common).Concat(overrides)
                            .Concat(_w.ExactIsArgs ?? new[] { "--start=" + D(_w.IsStart), "--end=" + D(_w.IsEnd) })
                            .Concat(new[] { "--report-json=" + report }).ToList();
                        if (File.Exists(report)) File.Delete(report);
                        childs.Add(StartChild(_host, _stem + " pass " + pin.Pass, args, PrintLogFor(_host, report), report));
                    }
                    for (int j = 0; j < childs.Count; j++)
                    {
                        RunningChild? c = childs[j];
                        int i = idxs[j];
                        int code = 0;   // a pass taken from its report (--wfo-resume) has no child
                        if (c != null)
                        {
                            c.Process.WaitForExit();
                            code = c.Process.ExitCode;
                            TimeSpan life = c.Clock.Elapsed;
                            try { life = c.Process.ExitTime - c.Process.StartTime; } catch (Exception) { }
                            c.ExitMonitor?.OnChildExit(c.Label, code);
                            Console.WriteLine($"[WFO] <<< {c.Label}: exit {code} after {life:hh\\:mm\\:ss}");
                            c.Process.Dispose();
                        }
                        BacktestMetrics m = BacktestReportReader.Read(reps[j]);
                        // [EQDD-FROM-PRINTLOG 15.10.2026] the cTrader report carries no equity drawdown on the start
                        // balance; the bot prints it ([EQDD-CALMAR] dd_on_start=..). The OOS path read that line, this
                        // IS path did not - so every Calmar pass scored null and the window silently ranked by net
                        // (measured 15.10.2026 on a momentum cBot: 15 passes, fitness null, print logs full).
                        if (!m.Missing && !m.EquityDrawdownOnStart.HasValue)
                        {
                            ReadEqddCalmar(PrintLogFor(_host, reps[j]), out double? ddOnStart, out bool? _);
                            if (ddOnStart.HasValue)
                            {
                                m.EquityDrawdownOnStart = ddOnStart;
                                m.EquityDrawdownOnStartPercent = m.StartingCapital > 0.0 ? ddOnStart.Value / m.StartingCapital * 100.0 : (double?)null;
                            }
                        }
                        bool crashed = code != 0 || m.Missing;
                        metrics[i] = m;
                        res[i] = new PassResult
                        {
                            Pass = batch[i].Pass,
                            Crashed = crashed,
                            NetProfit = crashed ? (double?)null : m.NetProfitClosed,
                            TotalTrades = crashed ? (int?)null : m.Trades,
                            TradeSlots = crashed ? (int?)null : m.TradeSlots,
                            Parameters = (crashed || m.Parameters.Count == 0)
                                ? CopyParams(batch[i].Parameters)
                                : m.Parameters,
                        };
                    }
                    next += take;
                }
                int isDays = _w.ExactIsTradingDays ?? WindowTradingDays(_w.IsStart, _w.IsEnd);
                double?[] fitness = IsGoal(_criteria)
                    ? GoalFitnesses(metrics, res, isDays, _passDir)
                    : ComputeFitnesses(metrics, res, _criteria, _method, isDays);
                for (int i = 0; i < res.Length; i++)
                {
                    res[i].Fitness = res[i].Crashed ? null : fitness[i];
                }
                // [TRIAL-LEDGER] every completed pass is one evaluated set (a crashed pass has no result to count)
                for (int i = 0; i < res.Length; i++)
                {
                    if (!res[i].Crashed)
                    {
                        ReportTrial(_o, _w, "is", res[i].Parameters, res[i].Fitness, res[i].NetProfit, res[i].TradeSlots ?? res[i].TotalTrades ?? 0, metrics[i],
                            Path.Combine(_passDir, "p" + res[i].Pass.ToString("D5", CultureInfo.InvariantCulture) + ".json"));
                    }
                }
                if (_w.ExactIsArgs == null)
                {
                    GuardFitnessPresent(res, _criteria, _passDir, isDays);
                }
                return res;
            }

            // --wfo-resume: a stopped child leaves no report (it is written at the end of the run), so a readable report is a finished pass; it counts
            // only when it names this pass's parameter values, otherwise the pass runs again.
            private static bool PassReportHolds(string report, PassInput pin)
            {
                if (!File.Exists(report))
                {
                    return false;
                }
                BacktestMetrics m = BacktestReportReader.Read(report);
                if (m.Missing)
                {
                    return false;
                }
                foreach (KeyValuePair<string, string> kv in pin.Parameters)
                {
                    if (!m.Parameters.TryGetValue(kv.Key, out string? value) || !SameParameterValue(value, kv.Value))
                    {
                        Console.WriteLine("[WFO] " + report + " holds " + kv.Key + "=" + value + ", the pass wants " + kv.Value + ": the pass runs again");
                        return false;
                    }
                }
                return true;
            }

            private static bool SameParameterValue(string a, string b)
            {
                if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                return double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                    && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out double y)
                    && x == y;
            }
        }

        // [GOAL-CRITERION 21.10.2026] the goal fitness of every completed pass:
        // the trade list from history.items[] (all or nothing), the equity drawdown measured by the bot, the window's
        // Monday-Friday trading days for the Calmar ([MTM-RATIOS 09.11.2026]; until then its calendar days). A pass whose report lacks one of the sources stops the run loudly - a silent
        // substitute (balance drawdown, platform figure) would rank on a wrong number. A pass with a NaN goal (fewer than
        // two closed trades, flat curve) is legitimate and stays unranked (Fitness null); GuardFitnessPresent stops the
        // run when NO pass could be ranked. The three goals and the fitness go into the passes[] report (HasGoal).
        private static double?[] GoalFitnesses(BacktestMetrics[] metrics, PassResult[] res, int windowDays, string passDir)
        {
            double?[] fitness = new double?[metrics.Length];
            for (int i = 0; i < metrics.Length; i++)
            {
                if (res[i].Crashed) { fitness[i] = null; continue; }
                BacktestMetrics m = metrics[i];
                string report = Path.Combine(passDir, "p" + res[i].Pass.ToString("D5", CultureInfo.InvariantCulture) + ".json");
                string? broken = !m.HasHistory ? (m.HistoryError.Length > 0 ? m.HistoryError : "the report carries no history.items[]")
                    : m.TradeNet.Length != m.Trades ? "history.items[] holds " + m.TradeNet.Length + " trade(s), tradeStatistics.totalTrades " + m.Trades
                    : !m.TradeSlots.HasValue ? m.SlotsError
                    : !m.EquityDrawdownOnStart.HasValue ? "no measured equity drawdown (neither the engine's tradeStatistics.equityRatios.drawdownOnStart, the bot's [EQDD-CALMAR] print line nor the report's equity.equityDrawdownOnStart)"
                    : null;
                if (broken != null)
                {
                    throw new WfoStopException("pass " + res[i].Pass + ": " + broken + " - --criteria=goal cannot score it and the run stops (" + report + ")");
                }
                // [TRADE-SLOTS 21.11.2026] evenness, winners per month and the minimum trades on the trades, not the positions
                // (one decision can be several positions: a broker caps the volume per order)
                int trades = m.TradeSlots!.Value;
                double evenness = GoalFitnessMath.EvennessPearson(m.SlotEntryUtc, m.SlotExitUtc, m.SlotNet, m.StartingCapital);
                double calmar = GoalFitnessMath.Calmar(m.NetProfitClosed, windowDays, m.EquityDrawdownOnStart.Value);
                double winners = GoalFitnessMath.WinnersPerMonth(m.SlotEntryUtc, m.SlotExitUtc, m.SlotNet);
                double goal = GoalFitnessMath.GoalFitness(evenness, calmar, winners, trades, windowDays);
                res[i].HasGoal = true;
                res[i].Evenness = evenness;
                res[i].Calmar = calmar;
                res[i].WinnersPerMonth = winners;
                res[i].GoalFitness = goal;
                fitness[i] = double.IsNaN(goal) ? (double?)null : goal;
                Console.WriteLine("[WFO] pass " + res[i].Pass + " goal: evenness=" + G4(evenness) + " calmar=" + G4(calmar)
                    + " winnersPerMonth=" + G4(winners) + " goalFitness=" + G4(goal)
                    + " dd=" + G4(m.EquityDrawdownOnStart.Value) + (m.DrawdownSource.Length > 0 ? " (" + m.DrawdownSource + ")" : "")
                    + " trades=" + trades.ToString(CultureInfo.InvariantCulture) + " positions=" + m.Trades.ToString(CultureInfo.InvariantCulture)
                    + (fitness[i].HasValue ? "" : " (not ranked: " + NotRankedReason(trades, windowDays,
                        "the evenness needs at least two closed trades and a balance curve that moves") + ")"));
            }
            return fitness;
        }

        private static string G4(double v)
        {
            return double.IsNaN(v) ? "NaN" : v.ToString("F4", CultureInfo.InvariantCulture);
        }

        // [MIN-TRADES 09.11.2026] Why a pass stays unranked: below the minimum trades of its window, or the other reason.
        private static string NotRankedReason(int trades, int windowDays, string otherwise)
        {
            return GoalFitnessMath.HasMinTrades(trades, windowDays) ? otherwise
                : trades.ToString(CultureInfo.InvariantCulture) + " closed trade(s) in " + windowDays.ToString(CultureInfo.InvariantCulture)
                  + " trading days, at least " + GoalFitnessMath.MinTrades(windowDays).ToString(CultureInfo.InvariantCulture)
                  + " needed (1 per month of the window)";
        }

        // [MIN-TRADES 09.11.2026] The fitness a pass of a passes[] report is ranked by: null when it crashed, has no fitness
        // or fewer closed trades than the window's minimum (GoalFitnessMath.HasMinTrades over windowDays Monday-Friday
        // trading days) - whichever engine scored it (WfoCore's own, cTrader's native optimizer, a host's optimize child).
        private static double? RankedFitness(JsonElement pass, int windowDays)
        {
            if (pass.GetProperty("crashed").GetBoolean()) return null;
            double? f = Num(pass, "fitness");
            int? trades = RuleTrades(pass);
            if (!f.HasValue || !trades.HasValue || !GoalFitnessMath.HasMinTrades(trades.Value, windowDays)) return null;
            return f;
        }

        // [TRADE-SLOTS 21.11.2026] The trades of a passes[] pass the trade rules count: "tradeSlots" (positions with the same
        // symbol, direction, label, entry and close time = one trade; WfoCore's backtest engine writes it from each pass's
        // report; on the native engine the host hands it in WfoRawPass.TradeSlots when its optimizer's result tells the trades;
        // a host's own optimize child writes it into its passes[] report), else "totalTrades" - the closing deals of a pass
        // whose engine told no trades (WritePassesReport writes "tradeSlots": null there).
        private static int? RuleTrades(JsonElement pass)
        {
            return Int(pass, "tradeSlots") ?? Int(pass, "totalTrades");
        }

        // [EQDD-FROM-PRINTLOG 15.10.2026] A criterion that no completed pass can deliver would rank every pass on
        // "fitness ?? -inf" and then on net profit - a silent fallback (REGEL 0.5). Stop instead and say what to look
        // at. A SINGLE pass without the value stays legitimate (e.g. Calmar is undefined for a pass without drawdown).
        // [MIN-TRADES 09.11.2026] Passes below the minimum trades of the window (windowDays) are unranked by rule, not for a
        // missing value: they do not count here; a window in which NO pass reaches the minimum stops in RunWindow.
        private static void GuardFitnessPresent(IReadOnlyList<PassResult> res, string? criteria, string where, int windowDays)
        {
            int completed = 0, scored = 0;
            foreach (PassResult r in res)
            {
                if (r.Crashed) continue;
                int? trades = r.TradeSlots ?? r.TotalTrades;   // [TRADE-SLOTS] the trades when known, else the closing deals
                if (trades.HasValue && !GoalFitnessMath.HasMinTrades(trades.Value, windowDays)) continue;
                completed++;
                if (r.Fitness.HasValue) scored++;
            }
            if (completed > 0 && scored == 0)
            {
                throw new WfoStopException("--criteria=" + (criteria ?? "netprofit") + ": none of the " + completed
                    + " completed passes with the window's minimum trades has a value for it (Calmar needs the bot's [EQDD-CALMAR] "
                    + "print line, drawdown criteria the report's equity block); look at the reports and print logs in " + where);
            }
        }

        // The bot's tick-exact equity drawdown on the start balance, printed once per run as
        // "[EQDD-CALMAR] dd_on_start=<EUR> currency=.. sizes_proportional=<true|false> ...".
        // Two different lines in one log stop the run; no log or no line -> null.
        private static void ReadEqddCalmar(string? printLog, out double? ddOnStart, out bool? proportional)
        {
            ddOnStart = null;
            proportional = null;
            if (printLog == null || !File.Exists(printLog)) return;
            string[] lines = File.ReadAllLines(printLog).Where((string l) => l.IndexOf("[EQDD-CALMAR]", StringComparison.Ordinal) >= 0)
                .Select((string l) => l.Substring(l.IndexOf("[EQDD-CALMAR]", StringComparison.Ordinal))).Distinct().ToArray();
            if (lines.Length > 1)
            {
                throw new WfoStopException(printLog + ": " + lines.Length + " different [EQDD-CALMAR] lines");
            }
            if (lines.Length == 1)
            {
                foreach (string token in lines[0].Split(' '))
                {
                    if (token.StartsWith("dd_on_start=", StringComparison.Ordinal))
                    {
                        ddOnStart = double.Parse(token.Substring(12), CultureInfo.InvariantCulture);
                    }
                    else if (token.StartsWith("sizes_proportional=", StringComparison.Ordinal))
                    {
                        proportional = token.EndsWith("true", StringComparison.Ordinal);
                    }
                }
            }
        }

        private sealed class Criterion
        {
            public string Key = "";
            public bool Max = true;
        }

        // The fitness per pass, by the rule of cTrader's own optimizer:
        //   fitness = sign * |product(maximize-criteria values)| / (1 + |product(minimize-criteria values)|)
        //   sign = -1 if ANY criterion value is negative, else +1; an empty max set gives numerator 1, an empty min
        //   set gives denominator 1.
        // It is PER-PASS (no batch), so the ranking AND the value match the native optimizer for grid and genetic
        // alike - that is what makes the backtest engine a faithful stand-in for `optimize`. The criterion values are
        // the same quantities cTrader's optimizer ranks by (see Metric): a drawdown-percentage criterion is the
        // RATIO (0..1), trade counts are the "all" totals, net profit is the closed net. (Earlier this used an
        // equal-weight min-max sum over the batch, which picked a different winner than the native optimizer - measured
        // on one walk-forward - and only worked for grid; replaced 13.10.2026.) Custom GetFitness (--criteria=fitness) is
        // not available to a plain backtest (ParseCriteria throws); the native engine reads the bot's fitness instead.
        // [MIN-TRADES 09.11.2026] A pass with fewer closed trades than the window's minimum (GoalFitnessMath.HasMinTrades
        // over windowDays, the window's Monday-Friday trading days) stays unranked (null) under every criterion; windowDays
        // is also the period of the Calmar criterion.
        private static double?[] ComputeFitnesses(BacktestMetrics[] metrics, PassResult[] res, string? criteria, string method, int windowDays)
        {
            List<Criterion> crits = ParseCriteria(criteria);
            int n = metrics.Length;
            double?[] fitness = new double?[n];
            for (int i = 0; i < n; i++)
            {
                if (res[i].Crashed) { fitness[i] = null; continue; }
                // [TRADE-SLOTS 21.11.2026] the trades of the pass when its report gave them, else its closing deals
                if (!GoalFitnessMath.HasMinTrades(metrics[i].RuleTrades, windowDays))
                {
                    fitness[i] = null;
                    Console.WriteLine("[WFO] pass " + res[i].Pass + ": not ranked - " + NotRankedReason(metrics[i].RuleTrades, windowDays, ""));
                    continue;
                }
                double maxProduct = 1.0, minProduct = 1.0;
                bool anyMax = false, anyMin = false, negative = false, missing = false;
                foreach (Criterion c in crits)
                {
                    double? v = Metric(metrics[i], c.Key, windowDays);
                    if (!v.HasValue) { missing = true; break; }
                    if (v.Value < 0.0) negative = true;
                    if (c.Max) { maxProduct *= v.Value; anyMax = true; }
                    else { minProduct *= v.Value; anyMin = true; }
                }
                if (missing) { fitness[i] = null; continue; }
                double numerator = anyMax ? Math.Abs(maxProduct) : 1.0;
                double denominator = anyMin ? 1.0 + Math.Abs(minProduct) : 1.0;
                fitness[i] = (negative ? -1.0 : 1.0) * numerator / denominator;
            }
            return fitness;
        }

        private static List<Criterion> ParseCriteria(string? criteria)
        {
            List<Criterion> list = new List<Criterion>();
            if (!string.IsNullOrWhiteSpace(criteria))
            {
                foreach (string partRaw in criteria.Split(','))
                {
                    string part = partRaw.Trim();
                    if (part.Length == 0) continue;
                    string[] f = part.Split(':');
                    string key = f[0].Trim().ToLowerInvariant();
                    if (key == "fitness" || key == "custom")
                    {
                        throw new WfoStopException(FitnessNeedsNativeEngine(f[0]));
                    }
                    list.Add(new Criterion { Key = key, Max = f.Length < 2 || !string.Equals(f[1].Trim(), "min", StringComparison.OrdinalIgnoreCase) });
                }
            }
            if (list.Count == 0) list.Add(new Criterion { Key = "netprofit", Max = true });   // optimize default: most net
            return list;
        }

        // A cTrader optimization criterion -> the value cTrader's optimizer
        // feeds into the fitness, measured from the backtest report. KEY DETAIL: a drawdown-%
        // criterion is the RATIO (0..1) there, not the percent - the report carries the percent (0..100), so divide
        // by 100. Trade counts are the "all" totals. Unknown criteria fail loud so a pass is never ranked on a wrong
        // or missing number. (Calmar is NOT a cTrader-native criterion - it is an extra of this engine; the native engine
        // refuses it, see GuardNativeCriteria.)
        // [MIN-TRADES 09.11.2026] Calmar = GoalFitnessMath.Calmar over the window's windowDays
        // Monday-Friday trading days: net / (windowDays / 260.89) / the bot's drawdown on the start balance, 0 at a drawdown
        // of 0, null when the drawdown was not measured. Until then net / drawdown without a year, and null at a drawdown of
        // 0 - measured 09.11.2026: a base pass without a trade had no value, so a window whose only
        // pass it was stopped the run (GuardFitnessPresent), and every --criteria=calmar ranking was on the raw ratio,
        // not on the Calmar of the reports.
        private static double? Metric(BacktestMetrics m, string key, int windowDays)
        {
            switch (key)
            {
                case "netprofit":
                case "net":
                case "totalnetprofit":
                    return m.NetProfitClosed;
                case "maxequitydrawdownpercentages":
                case "maxequitydrawdownpercent":
                case "equitydrawdownpercent":
                    return m.MaxEquityDrawdownPercent.HasValue ? m.MaxEquityDrawdownPercent.Value / 100.0 : (double?)null;
                case "maxbalancedrawdownpercentages":
                case "maxbalancedrawdownpercent":
                    return m.MaxBalanceDrawdownPercent.HasValue ? m.MaxBalanceDrawdownPercent.Value / 100.0 : (double?)null;
                case "maxequitydrawdown":
                case "equitydrawdown":
                    return m.MaxEquityDrawdown;
                case "maxbalancedrawdown":
                    return m.MaxBalanceDrawdown;
                case "profitfactor":
                    return m.ProfitFactor;
                case "totaltrades":
                case "trades":
                    return (double)m.Trades;
                case "winningtrades":
                    return (double)m.WinningTrades;
                case "losingtrades":
                    return (double)m.LosingTrades;
                case "averagetrade":
                    return m.AverageTrade;
                case "calmar":
                {
                    double c = m.EquityDrawdownOnStart.HasValue
                        ? GoalFitnessMath.Calmar(m.NetProfitClosed, windowDays, m.EquityDrawdownOnStart.Value) : double.NaN;
                    return double.IsNaN(c) ? (double?)null : c;
                }
                default:
                    throw new WfoStopException("the backtest engine does not know the criterion '" + key
                        + "' (NetProfit, ProfitFactor, TotalTrades, WinningTrades, LosingTrades, AverageTrade, "
                        + "MaxEquityDrawdownPercentages, MaxEquityDrawdown, MaxBalanceDrawdownPercentages, MaxBalanceDrawdown, Calmar)");
            }
        }

        // The per-child bot-print log path, or null when the host reads the equity
        // drawdown from the report instead of a print log.
        private static string? PrintLogFor(IWfoHost host, string reportPath)
        {
            return host.ChildPrintLogEnvVar == null ? null : reportPath + ".print.log";
        }

        // One child to run: its label, command line, the report file it must write, its bot-print log and the cores it
        // may use at once (the {n} of its wave gate: 1 for a backtest child, --parallel for an optimize child that runs
        // its passes side by side - [WAVE-GATE 09.11.2026], before that every serial child was gated with 1).
        private sealed class ChildSpec
        {
            public string Label = "";
            public List<string> Args = new List<string>();
            public string Report = "";
            public string? PrintLog;
            public int Cores = 1;
        }

        // Runs the two children of a window step: side by side with --wfo-concurrent, else one after the other; a
        // child whose report already exists is skipped under --wfo-resume; a child that exits 0 without writing its
        // report is run once more (alone) before the command stops - see the header comment.
        private static void RunPair(Options o, IWfoHost host, ChildSpec a, ChildSpec b)
        {
            RunChildren(o, host, a, b);
        }

        private static void RunChildren(Options o, IWfoHost host, params ChildSpec[] children)
        {
            List<ChildSpec> todo = new List<ChildSpec>();
            foreach (ChildSpec c in children)
            {
                if (o.Resume && ReportComplete(c.Report))
                {
                    Console.WriteLine("[WFO] === " + c.Label + ": skipped, report exists (--wfo-resume): " + c.Report);
                }
                else
                {
                    todo.Add(c);
                }
            }
            if (todo.Count == 2 && o.Concurrent)
            {
                WaveGate(o, todo[0].Cores + todo[1].Cores, todo[0].Label + " + " + todo[1].Label);
                WaitAll(StartChild(host, todo[0].Label, todo[0].Args, todo[0].PrintLog, todo[0].Report),
                        StartChild(host, todo[1].Label, todo[1].Args, todo[1].PrintLog, todo[1].Report));
            }
            else
            {
                foreach (ChildSpec c in todo)
                {
                    WaveGate(o, c.Cores, c.Label);
                    Child(host, c.Label, c.Args, c.PrintLog, c.Report);
                }
            }
            foreach (ChildSpec c in todo)
            {
                if (!File.Exists(c.Report))
                {
                    Console.WriteLine("[WFO] !!! " + c.Label + ": exit 0 but no report at " + c.Report + " - running the child once more");
                    WaveGate(o, c.Cores, c.Label + " (retry)");
                    Child(host, c.Label + " (retry)", c.Args, c.PrintLog, c.Report);
                    if (!File.Exists(c.Report))
                    {
                        throw new WfoStopException(c.Label + ": no report after the retry: " + c.Report);
                    }
                }
            }
        }

        // --wfo-resume: a report counts as complete only with content. A host's optimize child may write its report file
        // at the START of the run (optimizer, expectedPasses, "completedPasses": 0, "passes": []) and fill it at the
        // end, so a run killed mid-optimization leaves a placeholder (07.10.2026, window 17 of a run: "no completed pass"
        // on resume); a backtest report is written at the end only and carries "main". Since 30.10.2026 the WFO's own
        // passes[] report (ParamOptimizer.WritePassesReport, both --opt-engine variants) carries expectedPasses as well
        // (the grid size; absent for genetic), so the report of an in-sample optimization that was cut - fewer passes
        // than the grid has, or a crashed pass - is not complete and the window is run again.
        private static bool ReportComplete(string path)
        {
            if (!File.Exists(path))
            {
                return false;
            }
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }
                if (root.TryGetProperty("passes", out JsonElement passes))
                {
                    int done = passes.ValueKind == JsonValueKind.Array ? passes.GetArrayLength() : 0;
                    int expected = root.TryGetProperty("expectedPasses", out JsonElement exp) && exp.TryGetInt32(out int e) ? e : done;
                    // A report with a crashed pass is NOT complete: the window hard-aborts (ReadPasses), so --wfo-resume
                    // must re-run it rather than skip it.
                    if (passes.ValueKind == JsonValueKind.Array
                        && passes.EnumerateArray().Any((JsonElement p) => p.TryGetProperty("crashed", out JsonElement c) && c.ValueKind == JsonValueKind.True))
                    {
                        return false;
                    }
                    return done > 0 && done >= expected;
                }
                return root.TryGetProperty("main", out _);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        // A started child: process, label, clock and the report it writes; reaped by WaitAll (or Child for the serial path).
        private sealed class RunningChild
        {
            public string Label = "";
            public Process Process = null!;
            public Stopwatch Clock = null!;
            public string? Report;
            public TimeSpan? Timeout;    // [WFO-CHILD-MONITOR] from the host, null = unbounded
            public IWfoChildExitMonitor? ExitMonitor;   // [WFO-CHILD-EXIT] told the exit code before the "<<<" line
        }

        private static RunningChild StartChild(IWfoHost host, string label, List<string> args, string? printLog, string? report)
        {
            string exe = host.ExePath ?? throw new WfoStopException("host executable path is null");
            ProcessStartInfo psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            psi.Arguments = ArgvQuoting.ToCommandLine(args);
            if (printLog != null && host.ChildPrintLogEnvVar != null)
            {
                if (File.Exists(printLog))
                {
                    File.Delete(printLog);
                }
                psi.Environment[host.ChildPrintLogEnvVar] = printLog;
            }
            // [WFO-CHILD-MONITOR] a host that wants the child's console lines gets them redirected; otherwise the child
            // writes to the shared console as before
            IWfoChildMonitor? monitor = host as IWfoChildMonitor;
            bool capture = monitor != null && monitor.CaptureOutput;
            if (capture)
            {
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
            }
            Console.WriteLine();
            Console.WriteLine("[WFO] >>> " + label + ": " + string.Join(" ", args.Select((string a) => a.IndexOf(' ') >= 0 ? "\"" + a + "\"" : a)));
            Stopwatch clock = Stopwatch.StartNew();
            Process p = Process.Start(psi) ?? throw new WfoStopException(label + ": the child process did not start");
            if (capture)
            {
                string l = label;
                p.OutputDataReceived += (object s, DataReceivedEventArgs e) => { if (e.Data != null) monitor!.OnChildLine(l, e.Data, false); };
                p.ErrorDataReceived += (object s, DataReceivedEventArgs e) => { if (e.Data != null) monitor!.OnChildLine(l, e.Data, true); };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
            }
            return new RunningChild { Label = label, Process = p, Clock = clock, Report = report, Timeout = monitor?.ChildTimeout,
                ExitMonitor = host as IWfoChildExitMonitor };
        }

        // [WFO-CHILD-MONITOR] the child and everything it started (cTrader's CLI runs the bot in a child process of its own).
        private static void KillTree(Process p)
        {
#if NET6_0_OR_GREATER
            try { p.Kill(entireProcessTree: true); } catch (Exception) { }
#else
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("taskkill", "/T /F /PID " + p.Id.ToString(CultureInfo.InvariantCulture))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using (Process k = Process.Start(psi))
                {
                    k?.WaitForExit(15000);
                }
            }
            catch (Exception)
            {
                try { p.Kill(); } catch (Exception) { }
            }
#endif
        }

        // Waits for every child (so none is left running when one fails), moves the report set of every child with a
        // non-zero exit aside (see the header: a failed child can leave a full-looking report that --wfo-resume would
        // take), then fails loud for the non-zero exits.
        private static void WaitAll(params RunningChild[] children)
        {
            List<string> failures = new List<string>();
            foreach (RunningChild c in children)
            {
                // [WFO-CHILD-MONITOR] a bounded child is polled; past its budget it is terminated with its tree and the
                // window fails loud below (the report set of a killed child is moved aside like that of a failed one)
                bool timedOut = false;
                if (c.Timeout.HasValue)
                {
                    while (!c.Process.WaitForExit(1000))
                    {
                        if (c.Clock.Elapsed > c.Timeout.Value)
                        {
                            timedOut = true;
                            Console.WriteLine("[WFO] !!! " + c.Label + ": child alive for " + c.Clock.Elapsed.ToString(@"hh\:mm\:ss")
                                + ", budget " + c.Timeout.Value.ToString(@"hh\:mm\:ss") + " - terminated with its process tree");
                            KillTree(c.Process);
                            c.Process.WaitForExit(15000);
                            break;
                        }
                    }
                }
                if (!timedOut)
                {
                    c.Process.WaitForExit();   // also drains the redirected output readers
                }
                int code = timedOut ? 98 : c.Process.ExitCode;
                // the child's own lifetime (ExitTime - StartTime), not the time until this loop reached it: with
                // --wfo-concurrent the second child may have ended long before the first one
                TimeSpan lifetime = c.Clock.Elapsed;
                try
                {
                    lifetime = c.Process.ExitTime - c.Process.StartTime;
                }
                catch (Exception)
                {
                }
                c.ExitMonitor?.OnChildExit(c.Label, code);
                Console.WriteLine($"[WFO] <<< {c.Label}: exit {code} after {lifetime:hh\\:mm\\:ss}");
                c.Process.Dispose();
                if (code != 0)
                {
                    string moved = c.Report == null ? "" : MoveFailedReportSet(c.Report, code);
                    failures.Add(timedOut
                        ? c.Label + ": child exceeded its time budget " + c.Timeout!.Value.ToString(@"hh\:mm\:ss") + " and was terminated" + moved
                        : c.Label + ": child exit code " + code + " (see its output above)" + moved);
                }
            }
            if (failures.Count > 0)
            {
                throw new WfoStopException(string.Join("; ", failures));
            }
        }

        // Moves every file "<report stem>.*" next to the report of a failed child into
        // <dir>\_failed_<stem>_exit<code>_<local yyyyMMdd_HHmmss>\ and writes moved.txt (name, bytes, SHA-256) there.
        // Returns the text appended to the STOP reason ("" when the child wrote nothing).
        private static string MoveFailedReportSet(string report, int code)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(report)) ?? ".";
            string stem = Path.GetFileNameWithoutExtension(report);
            string[] files = Directory.Exists(dir) ? Directory.GetFiles(dir, stem + ".*") : Array.Empty<string>();
            if (files.Length == 0)
            {
                return "";
            }
            string target = Path.Combine(dir, "_failed_" + stem + "_exit" + code.ToString(CultureInfo.InvariantCulture) + "_"
                                              + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(target);
            StringBuilder list = new StringBuilder();
            foreach (string f in files.OrderBy((string s) => s, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(f);
                long bytes = new FileInfo(f).Length;
                string sha;
                using (FileStream fs = File.OpenRead(f))
                using (System.Security.Cryptography.SHA256 h = System.Security.Cryptography.SHA256.Create())
                {
                    sha = BitConverter.ToString(h.ComputeHash(fs)).Replace("-", "");   // net48 has no Convert.ToHexString
                }
                File.Move(f, Path.Combine(target, name));
                list.Append(name).Append('\t').Append(bytes.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(sha).Append('\n');
            }
            File.WriteAllText(Path.Combine(target, "moved.txt"), list.ToString());
            Console.WriteLine("[WFO] !!! exit " + code.ToString(CultureInfo.InvariantCulture) + ": " + files.Length
                              + " report file(s) of " + stem + " moved to " + target + " (a resume runs this child again)");
            return "; its report set was moved to " + target;
        }

        private static void Child(IWfoHost host, string label, List<string> args, string? printLog, string? report)
        {
            WaitAll(StartChild(host, label, args, printLog, report));
        }

        // [WAVE-GATE 02.11.2026] --wave-gate=<command>: an admission control the caller supplies, run before EVERY wave of
        // child processes the engine starts - with {n} replaced by the wave size: the children started together, or
        // for the native optimize child (one process) its --parallel, the cores that process may use. The engine waits
        // for the command; exit 0 opens the wave, any other exit code stops the run (exit 3), a command that cannot be
        // started stops it too. Reason: the caller of a wfo can gate only once, at its start - the engine then starts
        // wave after wave for hours, and a core budget that holds for the whole machine (lowered during the day, shared
        // with other runs) is not seen between the waves. The command runs through the platform shell (cmd.exe /c on
        // Windows, /bin/sh -c elsewhere) in the engine's console, so its own lines (waiting, measured load) stay
        // visible. Without the option nothing changes. Measured 02.11.2026 (a probe cBot on EURUSD h1, two windows, grid 3x3,
        // the real CLI): backtest engine with --parallel=4 --wfo-concurrent - per window n=1 (warm-up pass), 4, 4 for the
        // in-sample passes, n=1 for the base pass, n=2 for the concurrent test pair; native engine with --parallel=2 -
        // n=2 before the optimize child and before the base child, n=1 before each serial test; both runs exit 0 with
        // the 93 out-of-sample trades of the run without the option. A gate that exits 1 stopped the run before its
        // first child (exit 3), an empty value is a usage error (exit 2), --wfo-plan runs no gate.
        // [WAVE-GATE 09.11.2026] A host WITHOUT a translator runs the native engine's two optimize children
        // through RunPair, which gated every serial child with n=1 although those children run --parallel passes at once
        // (measured 02.11.2026 with --parallel=2: "gate before w02 IS optimize (n=1)"). Now every ChildSpec
        // carries its Cores (1 for a backtest child, --parallel for an optimize child) and the gate asks for them - also
        // for the concurrent pair (sum) and the retry.
        private static void WaveGate(Options o, int n, string what)
        {
            if (o.WaveGate == null)
            {
                return;
            }
            string command = o.WaveGate.Replace("{n}", n.ToString(CultureInfo.InvariantCulture));
            bool windows = Environment.OSVersion.Platform == PlatformID.Win32NT;
            ProcessStartInfo psi = windows
                ? new ProcessStartInfo("cmd.exe", "/d /s /c \"" + command + "\"")
                : new ProcessStartInfo("/bin/sh", "-c \"" + command.Replace("\"", "\\\"") + "\"");
            psi.UseShellExecute = false;
            Console.WriteLine("[WFO] gate before " + what + " (n=" + n.ToString(CultureInfo.InvariantCulture) + "): " + command);
            Stopwatch clock = Stopwatch.StartNew();
            Process p;
            try
            {
                p = Process.Start(psi) ?? throw new WfoStopException("wave gate: the command did not start: " + command);
            }
            catch (Exception ex) when (!(ex is WfoStopException))
            {
                throw new WfoStopException("wave gate: the command did not start (" + ex.Message + "): " + command);
            }
            using (p)
            {
                p.WaitForExit();
                if (p.ExitCode != 0)
                {
                    throw new WfoStopException("wave gate exited " + p.ExitCode.ToString(CultureInfo.InvariantCulture) + " before " + what
                        + " after " + clock.Elapsed.ToString(@"hh\:mm\:ss") + " - the run stops: " + command);
                }
                Console.WriteLine("[WFO] gate open after " + clock.Elapsed.ToString(@"hh\:mm\:ss") + ": " + what);
            }
        }

        private static List<JsonElement> ReadPasses(string path)
        {
            if (!File.Exists(path))
            {
                throw new WfoStopException("optimization report missing: " + path);
            }
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
            List<JsonElement> passes = doc.RootElement.GetProperty("passes").EnumerateArray().Select((JsonElement e) => e.Clone()).ToList();
            if (passes.Count == 0)
            {
                throw new WfoStopException(path + ": no pass");
            }
            // A crashed pass (child exit != 0 or no report) means faulty input for that combination - the global
            // trading rule is "faulty input data hard-aborts the run", so a single crashed pass fails the window
            // rather than letting the winner come from the survivors (a smaller, silently reduced search).
            int crashed = passes.Count((JsonElement p) => p.GetProperty("crashed").GetBoolean());
            if (crashed > 0)
            {
                throw new WfoStopException(path + ": " + crashed + " of " + passes.Count + " pass(es) crashed (no result) - "
                    + "a crashed pass means faulty input, the window is aborted (trading rule: faulty input hard-aborts). "
                    + "Fix the cause, then rerun (--wfo-resume re-runs this window, its report counts as incomplete).");
            }
            return passes;
        }

        private static string ParamValue(JsonElement pass, string name, string source)
        {
            foreach (JsonProperty prop in pass.GetProperty("parameters").EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return prop.Value.GetString() ?? "";
                }
            }
            throw new WfoStopException(source + ": pass " + pass.GetProperty("pass").GetInt32() + " has no parameter " + name);
        }

        private static bool SameValue(string a, string b)
        {
            if (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
            {
                return x == y;
            }
            return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        // The backtest report plus the measured equity drawdown on the start balance.
        // The drawdown comes from the bot's [EQDD-CALMAR] print line (when the host
        // sets a print-log env var) or, when it does not, from the report itself
        // (equity.equityDrawdownOnStart in account currency /
        // equity.sizesProportionalToBalance - the canonical report schema; such a host writes
        // them from its own tick-exact measurement and null where it measured
        // none). Every optimized parameter must show the intended value in the report's
        // parameter list.
        private static Dictionary<string, object?> ReadBacktest(string reportPath, string? printLog, string[] names, IReadOnlyDictionary<string, string> expected,
            string? criteria = null, int windowDays = 0)
        {
            if (!File.Exists(reportPath))
            {
                throw new WfoStopException("backtest report missing: " + reportPath);
            }
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(reportPath));
            JsonElement root = doc.RootElement;
            Dictionary<string, string> ran = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement p in root.GetProperty("parameters").EnumerateArray())
            {
                ran[p.GetProperty("propertyName").GetString() ?? ""] = JsonText(p.GetProperty("value"));
            }
            foreach (string n in names)
            {
                if (!ran.TryGetValue(n, out string? v) || !SameValue(v, expected[n]))
                {
                    throw new WfoStopException(reportPath + ": parameter " + n + " ran with '" + (v ?? "<missing>") + "', intended '" + expected[n] + "'");
                }
            }
            JsonElement main = root.GetProperty("main");
            JsonElement stats = root.GetProperty("tradeStatistics");
            double start = main.GetProperty("startingCapital").GetDouble();
            double endEquity = main.GetProperty("endingEquity").GetDouble();
            double endBalance = main.GetProperty("endingBalance").GetDouble();
            int openAtEnd = root.TryGetProperty("positions", out JsonElement positions) && positions.TryGetProperty("items", out JsonElement items) ? items.GetArrayLength() : 0;
            // [EQDD-FROM-PRINTLOG] the same reader the IS evaluator uses (BacktestEvaluator.Evaluate)
            ReadEqddCalmar(printLog, out double? ddOnStart, out bool? proportional);
            string ddSource = ddOnStart.HasValue ? "bot" : "";
            // [ENGINE-DRAWDOWN 12.11.2026] the engine's own measurement wins when the report carries it
            // (tradeStatistics.equityRatios.drawdownOnStart: every quote and, in bar data, each bar's low, high and close;
            // a bot's watermark sees only the quotes its handlers run on - in bar data the bar opens, so its drawdown is
            // never deeper than the engine's). The same precedence as BacktestReportReader on the in-sample passes.
            if (stats.TryGetProperty("equityRatios", out JsonElement ratiosEl) && ratiosEl.ValueKind == JsonValueKind.Object)
            {
                double? engine = JsonNum2(ratiosEl, "drawdownOnStart");
                if (engine.HasValue)
                {
                    ddOnStart = engine;
                    ddSource = "engine";
                }
            }
            // Report-carried equity drawdown (used when neither the engine nor the print log gave one).
            if (root.TryGetProperty("equity", out JsonElement equityEl) && equityEl.ValueKind == JsonValueKind.Object)
            {
                if (ddOnStart == null)
                {
                    double? v = JsonNum2(equityEl, "equityDrawdownOnStart");
                    if (v.HasValue)
                    {
                        ddOnStart = v;
                        ddSource = "report";
                    }
                }
                if (proportional == null && equityEl.TryGetProperty("sizesProportionalToBalance", out JsonElement sp) && (sp.ValueKind == JsonValueKind.True || sp.ValueKind == JsonValueKind.False))
                {
                    proportional = sp.GetBoolean();
                }
            }
            double? platformDd = null;
            if (root.TryGetProperty("equity", out JsonElement eq2) && eq2.ValueKind == JsonValueKind.Object)
            {
                platformDd = JsonNum2(eq2, "maxEquityDrawdownPercent");
            }
            Dictionary<string, object?> result = new Dictionary<string, object?>
            {
                ["report"] = reportPath,
                ["netProfitClosed"] = endBalance - start,
                ["equityChange"] = endEquity - start,
                ["openPositionsAtEnd"] = openAtEnd,
                ["trades"] = stats.GetProperty("totalTrades").GetProperty("all").GetInt32(),
                ["profitFactor"] = JsonNum(stats.GetProperty("profitFactor").GetProperty("all")),
                ["equityDrawdownOnStart"] = ddOnStart,
                ["equityDrawdownSource"] = ddSource.Length > 0 ? ddSource : null,
                ["sizesProportional"] = proportional,
                ["platformMaxEquityDrawdownPercent"] = platformDd,
            };
            // [GOAL-CRITERION 21.10.2026] with --criteria=goal the test segments carry the three goals and the goal
            // fitness too (the same formulas and sources as the in-sample passes, GoalFitnesses); a test report without
            // the sources stops the run like an in-sample pass would.
            if (IsGoal(criteria))
            {
                BacktestMetrics m = BacktestReportReader.Read(reportPath);
                string? broken = !m.HasHistory ? (m.HistoryError.Length > 0 ? m.HistoryError : "the report carries no history.items[]")
                    : m.TradeNet.Length != m.Trades ? "history.items[] holds " + m.TradeNet.Length + " trade(s), tradeStatistics.totalTrades " + m.Trades
                    : !m.TradeSlots.HasValue ? m.SlotsError
                    : !ddOnStart.HasValue ? "no measured equity drawdown (neither the engine's tradeStatistics.equityRatios.drawdownOnStart, the bot's [EQDD-CALMAR] print line nor the report's equity.equityDrawdownOnStart)"
                    : null;
                if (broken != null)
                {
                    throw new WfoStopException(reportPath + ": " + broken + " - --criteria=goal cannot score the test segment and the run stops");
                }
                // [TRADE-SLOTS 21.11.2026] on the trades, as the in-sample passes (GoalFitnesses)
                double evenness = GoalFitnessMath.EvennessPearson(m.SlotEntryUtc, m.SlotExitUtc, m.SlotNet, start);
                double calmar = GoalFitnessMath.Calmar(endBalance - start, windowDays, ddOnStart.Value);
                double winners = GoalFitnessMath.WinnersPerMonth(m.SlotEntryUtc, m.SlotExitUtc, m.SlotNet);
                // [MIN-TRADES 09.11.2026] the test segment's goal fitness follows the same rule: null below the minimum trades
                double goal = GoalFitnessMath.GoalFitness(evenness, calmar, winners, m.TradeSlots!.Value, windowDays);
                result["tradeSlots"] = m.TradeSlots.Value;
                result["minTrades"] = GoalFitnessMath.MinTrades(windowDays);
                result["evenness"] = double.IsNaN(evenness) ? null : (double?)evenness;
                result["calmar"] = double.IsNaN(calmar) ? null : (double?)calmar;
                result["winnersPerMonth"] = double.IsNaN(winners) ? null : (double?)winners;
                result["goalFitness"] = double.IsNaN(goal) ? null : (double?)goal;
            }
            return result;
        }

        private static string JsonText(JsonElement e)
        {
            return e.ValueKind switch
            {
                JsonValueKind.String => e.GetString() ?? "",
                JsonValueKind.Number => e.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => e.GetRawText(),
            };
        }

        private static double? JsonNum(JsonElement e)
        {
            return e.ValueKind == JsonValueKind.Number ? e.GetDouble() : null;
        }

        private static double? JsonNum2(JsonElement parent, string name)
        {
            return parent.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : (double?)null;
        }

        private static double? Num(JsonElement e, string name)
        {
            return e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        }

        private static int? Int(JsonElement e, string name)
        {
            return e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
        }

        // Totals over the windows done so far. WFE (walk-forward efficiency, Pardo) =
        // annualized test net of the re-optimized runs / mean annualized IS net of the
        // IS winners. The live parameter set is the winner of the window without a test.
        // [TRIAL-LEDGER 12.11.2026] The procedure every trial row carries: the walk-forward geometry, the search space, the
        // criterion, the optimizer and the engine, plus the common run options without the account identity (the host's ledger
        // hashes this text into the procedure id; a resumed or concurrent run of the same procedure must hash the same).
        private static string ProcedureText(Options o)
        {
            // Names only what changes the trades (measured 12.11.2026: the whole command line in the text let four reruns of one
            // procedure count as four procedures - an output folder option differs per run): no run plumbing, no machine path (a file
            // option is named by the SHA-256 of its file), the options sorted so the order on the command line does not matter;
            // plus the base configuration (two walk-forwards that differ only in fixed parameters are two procedures) and the
            // bot's code (the sidecar's tuple, else the SHA-256 of the algo file when the algo field names one) - a code change
            // is another procedure. The dates are not in the text; the rows carry the windows.
            string[] plumbing =
            {
                "--account", "--ctid", "--pwd-file", "--instance-data-dir", "--bot-print-max-bytes", "--session-timeout", "--exit-timeout",
                "--stop-timeout", "--exit-on-stop", "--connection-log", "--console-levels", "--console-include", "--full-access",
                "--equity-periods", "--equity-exact", "--report-json", "--opt-report", "--wfo-out", "--status-file", "--deals-file",
                "--session-record", "--offline", "--data-dir", "--wave-gate", "--child-timeout", "--parallel", "--quiet", "-q", "--L0",
                "--L1", "--L2", "--cli", "--console", "--keep-ticks", "--trial-ledger", "--freeze-symbol-info",
                // [21.11.2026] options of other hosts that only log, guard or provision a run and never change a trade
                // (a host may hand every global option of its command line to the children, so they arrive in the common
                // arguments): a rerun with or without them stays the same procedure
                "--strategy-print", "--fill-l1", "--sim-trace", "--sample-stacks", "--watch-sizes", "--end-linger-seconds",
                "--pool-leak-limit", "--no-data-abort-hours", "--playback-connect-timeout", "--instance-from-pool", "--base",
            };
            List<string> kept = new List<string>();
            foreach (string a in o.Common)
            {
                string name = a.Split('=')[0];
                if (plumbing.Any((string d) => d.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
                int eq = a.IndexOf('=');
                string value = eq >= 0 ? a.Substring(eq + 1).Trim('"') : "";
                if (value.Length > 0 && (value.IndexOf(Path.DirectorySeparatorChar) >= 0 || value.IndexOf('/') >= 0 || value.IndexOf(':') == 1))
                {
                    // a file option by content, never by path; a path that is not a file is left out (a folder is plumbing)
                    kept.Add(File.Exists(value) ? name + "=sha256:" + Provenance.Sha256OfFile(value) : name + "=<path>");
                    continue;
                }
                kept.Add(a);
            }
            kept.Sort(StringComparer.Ordinal);
            string geometry = o.Mode == "window"
                ? "window is=" + o.Is + " oos=" + o.Oos + " step=" + o.Step + (o.Anchored ? " anchored" : " rolling") + (o.Final ? " final" : "")
                : "cycles=" + o.Cycles.ToString(CultureInfo.InvariantCulture) + (o.Period.HasValue ? " period=" + o.Period.Value : "")
                  + " split=" + o.SplitPercent.ToString(CultureInfo.InvariantCulture) + (o.Anchored ? " anchored" : " rolling");
            string code;
            if (o.BaseProvenance != null && o.BaseProvenance.BotTuple.Count > 0)
            {
                code = "code=" + string.Join(",", o.BaseProvenance.BotTuple.OrderBy((KeyValuePair<string, string> kv) => kv.Key, StringComparer.Ordinal)
                    .Select((KeyValuePair<string, string> kv) => kv.Key + ":" + kv.Value));
            }
            else if (!string.IsNullOrWhiteSpace(o.Ctx.AlgoField) && File.Exists(o.Ctx.AlgoField))
            {
                code = "algoSha256=" + Provenance.Sha256OfFile(o.Ctx.AlgoField);
            }
            else
            {
                code = "code=" + (string.IsNullOrWhiteSpace(o.Ctx.AlgoField) ? "unknown" : BotNameOf(o.Ctx.AlgoField));
            }
            string baseSha = File.Exists(o.Ctx.BaseConfigField) ? Provenance.Sha256OfFile(o.Ctx.BaseConfigField) : "unknown";
            return "wfo " + geometry + " | --opt=" + o.OptSpec + " | criteria " + (OptOnlyValue(o, "criteria") ?? "netprofit")
                + " | optimizer " + (OptOnlyValue(o, "optimizer") ?? "grid") + " | engine " + o.OptEngine
                + " | " + string.Join(" ", kept) + " | base=" + baseSha + " | " + code;
        }

        // The bot's name from a host's algo field: the file stem when the field is a file path, the field itself otherwise.
        private static string BotNameOf(string algoField)
        {
            string a = algoField.Trim();
            bool pathLike = a.IndexOf(Path.DirectorySeparatorChar) >= 0 || a.IndexOf('/') >= 0 || Path.HasExtension(a) && File.Exists(a);
            return pathLike ? Path.GetFileNameWithoutExtension(a) : a;
        }

        // [TRIAL-LEDGER] one evaluated set to the host's ledger: an in-sample pass ("is") or a test segment ("oos") of window w.
        // The row carries the WHOLE parameter set the child ran with, so that the same set hashes the same in every row: the
        // child report's parameter list where there is a report (the values the engine handed to the bot), else the base
        // configuration's values with the optimized ones replaced (a native optimizer's pass has no report of its own).
        private static void ReportTrial(Options o, Window w, string part, IReadOnlyDictionary<string, string> optimized, double? fitness,
            double? netProfit, int trades, BacktestMetrics? m, string report)
        {
            if (o.Ledger == null) return;
            HostDailySeries(o, m, report);
            bool oos = part == "oos";
            o.Ledger.Trial(new WfoTrial
            {
                Level = "set",
                WindowIndex = w.Index,
                WindowPart = part,
                WindowFromDay = oos ? w.OosStart : w.IsStart,
                WindowToDayExclusive = (oos ? w.OosEnd : w.IsEnd).AddDays(1),
                Parameters = WholeSet(o, optimized, m),
                Fitness = fitness,
                NetProfit = netProfit,
                Trades = trades,
                SharpeDailyAnnualized = m?.SharpeDailyAnnualized,
                DailyPnl = m?.DailyPnl,
                Report = report,
                ProcedureText = o.ProcedureText,
            });
        }

        // [DAILY-SOURCE] A report without the daily equity P&L series (tradeStatistics.equityRatios.periods.daily[]) gets the
        // series of a host that can build one (IWfoDailySeriesSource) in its place; m.DailySeries keeps the host's answer with
        // its source and precision. A report with its own series, and every run of a host without the capability, is untouched.
        private static void HostDailySeries(Options o, BacktestMetrics? m, string report)
        {
            if (m == null || m.Missing || m.DailyPnl != null || o.DailySource == null || report.Length == 0) return;
            WfoDailySeries s = o.DailySource.DailySeries(report);
            m.DailySeries = s;
            if (s.Periods != null) m.DailyPnl = s.Periods;
            else if (m.DailyPnlError.Length == 0) m.DailyPnlError = s.Note;
        }

        // [TRIAL-LEDGER] The whole parameter set of a trial: the report's list when the child wrote one, otherwise the base
        // configuration with the optimized values replaced (names compared without case, as the engine passes them).
        private static IReadOnlyDictionary<string, string> WholeSet(Options o, IReadOnlyDictionary<string, string> optimized, BacktestMetrics? m)
        {
            if (m != null && m.Parameters.Count > 0) return m.Parameters;
            Dictionary<string, string> set = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> kv in o.Ctx.BaseParameters) set[kv.Key] = kv.Value;
            foreach (KeyValuePair<string, string> kv in optimized) set[kv.Key] = kv.Value;
            return set;
        }

        // [TRIAL-LEDGER] After the last window: the chosen procedure's stitched test path (the test reports of the chosen sets,
        // their daily equity P&L series joined - the open last period of one window and the first period of the next that end at
        // the same cut are one period) goes to the host as the "procedure" trial, and the host's overfitting measures of it into
        // the summary ("overfit"). Without the series in every test report the block stays null and overfitNote says which report
        // lacks it; a series that does not follow the previous window's stops the run (the stitched path would be wrong).
        private static void StitchedOverfit(Options o, List<Window> windows, List<Dictionary<string, object?>> rows)
        {
            o.Overfit = null;
            if (o.Ledger == null)
            {
                o.OverfitNote = "the host does not count trials (no IWfoTrialLedger)";
                return;
            }
            List<Dictionary<string, object?>> tested = rows.Where((Dictionary<string, object?> r) => (bool)r["hasTest"]!).ToList();
            if (tested.Count == 0)
            {
                o.OverfitNote = "no window with a test";
                return;
            }
            List<WfoDailyPnl> stitched = new List<WfoDailyPnl>();
            double net = 0.0;
            int trades = 0;
            // [DAILY-SOURCE] what the host built the test reports' series from, when it did: source, cuts, estimated cuts, ranges
            string? hostSource = null;
            int hostReports = 0, hostCuts = 0, hostEstimated = 0;
            double hostMaxHalf = 0.0, hostSumHalf = 0.0;
            foreach (Dictionary<string, object?> r in tested)
            {
                string report = (string)((Dictionary<string, object?>)r["oosBest"]!)["report"]!;
                BacktestMetrics m = BacktestReportReader.Read(report);
                HostDailySeries(o, m, report);
                if (m.DailySeries != null && m.DailySeries.Periods != null)
                {
                    hostSource = hostSource == null || hostSource == m.DailySeries.Source ? m.DailySeries.Source : hostSource + ", " + m.DailySeries.Source;
                    hostReports++;
                    hostCuts += m.DailySeries.Cuts;
                    hostEstimated += m.DailySeries.EstimatedCuts;
                    hostSumHalf += m.DailySeries.SumHalfRange;
                    if (m.DailySeries.MaxHalfRange > hostMaxHalf) hostMaxHalf = m.DailySeries.MaxHalfRange;
                }
                net += m.NetProfitClosed;
                trades += m.RuleTrades;   // [TRADE-SLOTS 21.11.2026] the trades of the test report (its closing deals without a trade list)
                if (m.DailyPnl == null)
                {
                    o.OverfitNote = report + ": the test report carries no daily equity P&L series (tradeStatistics.equityRatios.periods.daily[])"
                        + (m.DailyPnlError.Length > 0 ? " - " + m.DailyPnlError : "") + "; the stitched path cannot be measured";
                    return;
                }
                foreach (WfoDailyPnl p in m.DailyPnl)
                {
                    if (stitched.Count > 0)
                    {
                        WfoDailyPnl prev = stitched[stitched.Count - 1];
                        if (prev.Open && prev.ToUtc == p.ToUtc)
                        {
                            stitched[stitched.Count - 1] = new WfoDailyPnl { ToUtc = p.ToUtc, Pnl = prev.Pnl + p.Pnl, Open = p.Open };
                            continue;
                        }
                        if (p.ToUtc <= prev.ToUtc)
                        {
                            throw new WfoStopException(report + ": the daily period ending " + p.ToUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                                + " UTC does not follow the previous period ending " + prev.ToUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                                + " UTC - the test windows overlap or the series are not in order; the stitched path cannot be built");
                        }
                    }
                    stitched.Add(p);
                }
            }
            Window first = windows.First((Window w) => w.HasTest);
            Window last = windows.Last((Window w) => w.HasTest);
            WfoTrial path = new WfoTrial
            {
                Level = "procedure",
                WindowIndex = -1,
                WindowPart = "stitched",
                WindowFromDay = first.OosStart,
                WindowToDayExclusive = last.OosEnd.AddDays(1),
                Parameters = new Dictionary<string, string>(),
                Fitness = null,
                NetProfit = net,
                Trades = trades,
                SharpeDailyAnnualized = null,
                DailyPnl = stitched,
                Report = "",
                ProcedureText = o.ProcedureText,
            };
            o.Ledger.Trial(path);
            WfoOverfit? ov = o.Ledger.Overfit(path);
            if (ov == null)
            {
                o.OverfitNote = "the host could not compute the overfitting measures of the stitched path";
                return;
            }
            // the keys of the hosts' optimize reports (one vocabulary for every "overfit" block)
            o.Overfit = new Dictionary<string, object?>
            {
                ["trialsProcedures"] = ov.TrialsProcedures,
                ["trialsSets"] = ov.TrialsSets,
                ["sharpeVariance"] = Finite(ov.SharpeVariance),
                ["expectedMaxSharpe"] = Finite(ov.ExpectedMaxSharpe),
                ["sharpeDaily"] = Finite(ov.SharpeDaily),
                ["skew"] = Finite(ov.Skew),
                ["kurt"] = Finite(ov.Kurt),
                ["periods"] = ov.Periods,
                ["psr0"] = Finite(ov.Psr0),
                ["dsr"] = Finite(ov.Dsr),
                ["minTrackRecordLength"] = Finite(ov.MinTrackRecordLength),
                ["pbo"] = ov.Pbo.HasValue ? Finite(ov.Pbo.Value) : null,
                ["ledger"] = new Dictionary<string, object?>
                {
                    ["folder"] = ov.Ledger.Folder,
                    ["files"] = ov.Ledger.Files,
                    ["rows"] = ov.Ledger.Rows,
                    ["malformed"] = ov.Ledger.Malformed,
                },
                ["note"] = ov.Note.Length > 0 ? ov.Note : null,
            };
            // [DAILY-SOURCE] only when a host built a test report's series: where the stitched path's daily P&L comes from and
            // how exact it is (cuts with an estimated equity, the widest and the mean half range in account currency)
            if (hostSource != null)
            {
                o.Overfit["dailySeries"] = new Dictionary<string, object?>
                {
                    ["source"] = hostSource,
                    ["reports"] = hostReports,
                    ["testReports"] = tested.Count,
                    ["cuts"] = hostCuts,
                    ["estimatedCuts"] = hostEstimated,
                    ["maxHalfRange"] = Finite(hostMaxHalf),
                    ["meanHalfRange"] = hostEstimated > 0 ? Finite(hostSumHalf / hostEstimated) : 0.0,
                };
            }
            o.OverfitNote = null;
            Console.WriteLine("[WFO] overfit: procedures " + ov.TrialsProcedures.ToString(CultureInfo.InvariantCulture) + " (sets " + ov.TrialsSets.ToString(CultureInfo.InvariantCulture)
                + ") | stitched test path: Sharpe " + G4(ov.SharpeDaily) + " per period over " + ov.Periods.ToString(CultureInfo.InvariantCulture)
                + " periods, skew " + G4(ov.Skew) + ", kurt " + G4(ov.Kurt) + " | expected max Sharpe " + G4(ov.ExpectedMaxSharpe) + " | PSR(0) " + G4(ov.Psr0)
                + " | DSR " + G4(ov.Dsr) + " | min track record " + G4(ov.MinTrackRecordLength) + (ov.Pbo.HasValue ? " | PBO " + G4(ov.Pbo.Value) : " | PBO not computed")
                + " | ledger " + ov.Ledger.Rows.ToString(CultureInfo.InvariantCulture) + " rows in " + ov.Ledger.Files.ToString(CultureInfo.InvariantCulture) + " file(s)"
                + (ov.Note.Length > 0 ? " | " + ov.Note : "")
                + (hostSource != null ? " | daily series from " + hostSource + ": " + hostEstimated.ToString(CultureInfo.InvariantCulture) + " of "
                    + hostCuts.ToString(CultureInfo.InvariantCulture) + " cuts estimated, widest half range " + G4(hostMaxHalf) : ""));
        }

        // JSON has no NaN or infinity: such a value is written as null.
        private static object? Finite(double v) => double.IsNaN(v) || double.IsInfinity(v) ? null : (object?)v;

        private static void WriteSummary(Options o, List<Window> windows, List<Dictionary<string, object?>> rows, string? failure)
        {
            List<Dictionary<string, object?>> tested = rows.Where((Dictionary<string, object?> r) => (bool)r["hasTest"]!).ToList();
            double oosDays = tested.Sum((Dictionary<string, object?> r) => (double)r["oosDays"]!);
            double oosBestNet = tested.Sum((Dictionary<string, object?> r) => (double)((Dictionary<string, object?>)r["oosBest"]!)["netProfitClosed"]!);
            // the base comparison counts only the windows whose test the base had not seen (RunWindow, BaseTestOverlap)
            List<Dictionary<string, object?>> baseClean = tested.Where((Dictionary<string, object?> r) => r["oosBase"] != null).ToList();
            double? oosBaseNet = baseClean.Count > 0
                ? baseClean.Sum((Dictionary<string, object?> r) => (double)((Dictionary<string, object?>)r["oosBase"]!)["netProfitClosed"]!)
                : (double?)null;
            double? oosBestNetOnBaseWindows = baseClean.Count > 0
                ? baseClean.Sum((Dictionary<string, object?> r) => (double)((Dictionary<string, object?>)r["oosBest"]!)["netProfitClosed"]!)
                : (double?)null;
            double[] isAnnual = tested.Where((Dictionary<string, object?> r) => r["isBestNet"] != null)
                .Select((Dictionary<string, object?> r) => (double)r["isBestNet"]! / ((double)r["isDays"]! / 365.0)).ToArray();
            double? oosAnnual = oosDays > 0 ? oosBestNet / (oosDays / 365.0) : null;
            double? wfe = isAnnual.Length > 0 && isAnnual.Average() != 0 && oosAnnual.HasValue ? oosAnnual / isAnnual.Average() : null;
            Dictionary<string, object?>? live = rows.FirstOrDefault((Dictionary<string, object?> r) => !(bool)r["hasTest"]!);
            Dictionary<string, object?> summary = new Dictionary<string, object?>
            {
                ["command"] = "wfo",
                ["mode"] = DescribeMode(o),
                ["algo"] = o.Ctx.AlgoField,
                ["baseCbotset"] = o.Ctx.BaseConfigField,
                ["opt"] = o.OptSpec,
                ["optimizeOptions"] = o.OptimizeOnly,
                ["commonOptions"] = o.Common,
                ["range"] = D(o.Start) + ".." + D(o.End),
                ["geometry"] = new Dictionary<string, object?>
                {
                    ["mode"] = o.Mode,
                    ["anchored"] = o.Anchored,
                    ["finalLiveWindow"] = o.Final,
                    ["optimizationPeriod"] = o.Mode == "window" ? o.Is.ToString() : null,
                    ["testPeriod"] = o.Mode == "window" ? o.Oos.ToString() : null,
                    ["step"] = o.Mode == "window" ? o.Step.ToString() : null,
                    ["cycles"] = o.Mode == "cycles" ? (o.Anchored ? -o.Cycles : o.Cycles) : (int?)null,
                    ["cyclePeriod"] = o.Period?.ToString(),
                    ["trainingSharePercent"] = o.Mode == "cycles" ? o.SplitPercent : (int?)null,
                    ["trainingDays"] = o.Mode == "cycles" ? o.TrainDays : (int?)null,
                    ["testDays"] = o.Mode == "cycles" ? o.TestDays : (int?)null,
                },
                ["testLayout"] = TestLayout(windows) ?? "contiguous",
                ["windowsPlanned"] = windows.Count,
                ["windowsDone"] = rows.Count,
                ["failure"] = failure,
                ["oosDays"] = oosDays,
                ["oosBestNet"] = oosBestNet,
                // the base comparison: the base's provenance rule, the windows whose test it may take part in and their sums
                // (base and winners over the SAME windows); windows whose test the base had seen are left out and counted
                ["baseProvenance"] = o.BaseProvenance?.Rule,
                ["baseWindowsClean"] = baseClean.Count,
                ["baseWindowsExcluded"] = tested.Count - baseClean.Count,
                ["oosBaseNet"] = oosBaseNet,
                ["oosBestNetOnBaseWindows"] = oosBestNetOnBaseWindows,
                ["isBestAnnualNetMean"] = isAnnual.Length > 0 ? isAnnual.Average() : (double?)null,
                ["oosBestAnnualNet"] = oosAnnual,
                ["walkForwardEfficiency"] = wfe,
                ["overfit"] = o.Overfit,
                ["overfitNote"] = o.OverfitNote,
                ["liveParameters"] = live?["bestParameters"],
                ["windows"] = rows,
            };
            string json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
            string path = Path.Combine(o.OutDir, "wfo_summary.json");
            File.WriteAllText(path + ".tmp", json, new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);   // net48 File.Move has no overwrite overload
            File.Move(path + ".tmp", path);

            StringBuilder csv = new StringBuilder();
            csv.Append("window,is_start,is_end,test_start,test_end,is_passes,is_best_fitness,is_best_net,is_best_trades,is_base_fitness,is_base_net,is_base_trades,is_base_percentile,");
            csv.Append("test_best_net,test_best_trades,test_best_eqdd_on_start,test_base_net,test_base_trades,test_base_eqdd_on_start");
            foreach (string n in o.OptNames)
            {
                csv.Append(",best_").Append(n);
            }
            csv.Append(",base_excluded");   // last, so readers by position keep their columns
            csv.Append('\n');
            foreach (Dictionary<string, object?> r in rows)
            {
                Dictionary<string, object?>? ob = (Dictionary<string, object?>?)r["oosBest"];
                Dictionary<string, object?>? oa = (Dictionary<string, object?>?)r["oosBase"];
                Dictionary<string, string> bp = (Dictionary<string, string>)r["bestParameters"]!;
                csv.Append(string.Join(",", new object?[] { r["window"], r["isStart"], r["isEnd"], r["oosStart"], r["oosEnd"], r["isPasses"], r["isBestFitness"], r["isBestNet"], r["isBestTrades"],
                    r["isBaseFitness"], r["isBaseNet"], r["isBaseTrades"], r["isBasePercentile"],
                    ob?["netProfitClosed"], ob?["trades"], ob?["equityDrawdownOnStart"], oa?["netProfitClosed"], oa?["trades"], oa?["equityDrawdownOnStart"] }
                    .Select(Csv)));
                foreach (string n in o.OptNames)
                {
                    csv.Append(',').Append(bp[n]);
                }
                csv.Append(',').Append(CsvText(r.TryGetValue("baseExcluded", out object? why) ? why as string : null));
                csv.Append('\n');
            }
            File.WriteAllText(Path.Combine(o.OutDir, "wfo_windows.csv"), csv.ToString(), new UTF8Encoding(false));
        }

        // A free text as one CSV field: quoted, inner quotes doubled (the exclusion reason holds commas)
        private static string CsvText(string? s)
        {
            return s == null ? "" : "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        private static string Csv(object? v)
        {
            return v switch
            {
                null => "",
                double d => d.ToString("R", CultureInfo.InvariantCulture),
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => v.ToString() ?? "",
            };
        }

        private static void PrintTable(List<Dictionary<string, object?>> rows)
        {
            Console.WriteLine();
            Console.WriteLine("[WFO] | win | test                  | IS best fit | IS base fit (pct) | test best net | test base net | best parameters");
            foreach (Dictionary<string, object?> r in rows)
            {
                Dictionary<string, object?>? ob = (Dictionary<string, object?>?)r["oosBest"];
                Dictionary<string, object?>? oa = (Dictionary<string, object?>?)r["oosBase"];
                Dictionary<string, string> bp = (Dictionary<string, string>)r["bestParameters"]!;
                string test = (bool)r["hasTest"]! ? r["oosStart"] + ".." + r["oosEnd"] : "live (no test)       ";
                string baseNet = r.TryGetValue("baseExcluded", out object? why) && why != null ? "excluded" : F(oa?["netProfitClosed"]);
                Console.WriteLine($"[WFO] | {r["window"],3} | {test} | {F(r["isBestFitness"]),11} | {F(r["isBaseFitness"]),8} ({F(r["isBasePercentile"]),5} %) | {F(ob?["netProfitClosed"]),13} | {baseNet,13} | "
                    + string.Join(" ", bp.Select((KeyValuePair<string, string> kv) => kv.Key + "=" + kv.Value)));
            }
        }

        private static string F(object? v)
        {
            return v is double d ? d.ToString("0.##", CultureInfo.InvariantCulture) : (v?.ToString() ?? "-");
        }

        private static int Days(DateTime from, DateTime toInclusive)
        {
            return (int)(toInclusive - from).TotalDays + 1;
        }

        private static string D(DateTime d)
        {
            return d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        }
    }
}
