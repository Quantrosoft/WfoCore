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

namespace WfoCore
{
    // Thrown for a usage error (WfoEngine turns it into exit code 2). A host's
    // Resolve() throws it when the strategy/config identity is invalid.
    public sealed class WfoUsageException : Exception
    {
        public WfoUsageException(string message) : base(message) { }
    }

    // Thrown for a runtime failure after the windows are built (WfoEngine turns it into exit code 3). A host's
    // optimize translator throws it when the native optimizer gives no usable result for a window.
    public sealed class WfoStopException : Exception
    {
        public WfoStopException(string message) : base(message) { }
    }

    // What every child optimize/backtest command needs to identify the strategy
    // and its base configuration, produced by IWfoHost.Resolve from the
    // platform-specific arguments (a cTrader host: <bot.algo> <base.cbotset> positionals;
    // another host may take an option such as --template=<xml>).
    public sealed class WfoHostContext
    {
        // Tokens placed right after the child verb ("optimize"/"backtest") on every
        // child command line. A cTrader host: [algo, cbotset]; a host with an identity option: ["--template=<xml>"].
        public IReadOnlyList<string> IdentityArgs { get; }

        // Base value per parameter name (a cTrader host: the .cbotset's Parameters;
        // another host: its template's parameter values). Case-insensitive lookup.
        public IReadOnlyDictionary<string, string> BaseParameters { get; }

        // Flags ensured present on every child (added to the common options if the
        // caller did not pass them). A cTrader host: ["--exit-on-stop"].
        public IReadOnlyList<string> ExtraCommonFlags { get; }

        // Written verbatim into the summary under "algo" and "baseCbotset" so the
        // summary schema stays identical across hosts (a host without an algo file puts
        // the strategy name and the path of its configuration there).
        public string AlgoField { get; }
        public string BaseConfigField { get; }

        public WfoHostContext(
            IReadOnlyList<string> identityArgs,
            IReadOnlyDictionary<string, string> baseParameters,
            IReadOnlyList<string> extraCommonFlags,
            string algoField,
            string baseConfigField)
        {
            IdentityArgs = identityArgs ?? throw new ArgumentNullException(nameof(identityArgs));
            BaseParameters = baseParameters ?? throw new ArgumentNullException(nameof(baseParameters));
            ExtraCommonFlags = extraCommonFlags ?? Array.Empty<string>();
            AlgoField = algoField ?? "";
            BaseConfigField = baseConfigField ?? "";
        }
    }

    // The platform specifics the shared walk-forward orchestrator cannot know:
    // which executable to spawn, how the strategy/config are named on the command
    // line, and what the base parameter values are.
    public interface IWfoHost
    {
        // Absolute path to the executable whose `optimize`/`backtest` subcommands
        // the engine spawns as child processes (the same exe that is running).
        string ExePath { get; }

        // Short tool name for diagnostics, e.g. "ctrader-wfo".
        string ToolName { get; }

        // Full usage text printed on a usage error.
        string Usage { get; }

        // Option keys (without the leading "--") that the host consumes to identify
        // the strategy/config, so the engine does NOT treat them as common backtest
        // options. A host that takes positionals only: none; a host with --template=<xml>: "template".
        IReadOnlyCollection<string> IdentityKeys { get; }

        // Name of the environment variable through which a child receives its own
        // bot-print log file, from which the engine reads the bot's measured
        // equity drawdown ([EQDD-CALMAR]). When null,
        // the engine writes no print log and reads the equity drawdown from the
        // backtest report instead (a host whose reports carry it).
        string? ChildPrintLogEnvVar { get; }

        // Number of positional (non "--") arguments the host consumes.
        // A cTrader host: 2 (<bot.algo> <base.cbotset>); a host with identity options only: 0.
        int PositionalCount { get; }

        // Build the host context from the consumed positionals and identity option
        // values. Throws WfoUsageException on invalid input.
        WfoHostContext Resolve(
            IReadOnlyList<string> positionals,
            IReadOnlyDictionary<string, string?> identityValues);
    }

    // [WFO-OPT-ENGINE 13.10.2026] One in-sample optimization, as the engine-agnostic orchestrator describes it to a
    // host that can run its platform's OWN optimizer natively (cTrader: the CLI's `optimize` command). The
    // engine builds this per window; the host translates it to its native invocation, runs it, and returns one raw
    // pass per native pass. The engine then computes the fitness (the SAME WfoEngine rule as the backtest engine) and
    // writes the shared passes[] report - so both --opt-engine variants produce the identical window geometry.
    public sealed class WfoOptimizeRequest
    {
        // Tokens right after "optimize" (cTrader: [algo, cbotset]); the engine's common options (symbol, account,
        // data-mode, period, balance, pwd, broker, precise-conversion, full-access, fixed bot-param overrides, ...),
        // as passed to the backtest children - the host adapts them to its optimizer (cTrader: --period -> --timeframe,
        // drop --exit-on-stop). The host never receives --opt/--report/--opt-report.
        public IReadOnlyList<string> IdentityArgs { get; set; } = new List<string>();
        public IReadOnlyList<string> CommonArgs { get; set; } = new List<string>();

        // The --opt space exactly as on the command line ("Name:min:max[:step]" numeric, "Name:A|B|C" discrete,
        // comma-separated) and the optimized parameter names in order. For a base run (BaseOnly) the host fixes every
        // optimized parameter to its BaseValues entry so the optimizer yields exactly one pass (the base config).
        public string OptSpec { get; set; } = "";
        public IReadOnlyList<string> OptNames { get; set; } = new List<string>();
        public IReadOnlyDictionary<string, string> BaseValues { get; set; } = new Dictionary<string, string>();
        public bool BaseOnly { get; set; }

        // "grid" | "genetic"; the parallelism (cores); the WFO --criteria ("Index:max|min,..." or "fitness"/null) so
        // the host can tell its optimizer how to rank and, for "fitness", drive the bot's custom GetFitness.
        public string Method { get; set; } = "grid";
        public int Parallel { get; set; } = 1;
        public string? Criteria { get; set; }

        // In-sample window bounds (DD/MM/YYYY) and the folder the host may use for its intermediate files
        // (params json, native result file, per-pass folder); Tag names them and labels the console lines.
        public string IsStart { get; set; } = "";
        public string IsEnd { get; set; } = "";
        public string WorkDir { get; set; } = "";
        public string Tag { get; set; } = "";
    }

    // One pass as the host read it back from its native optimizer, before the engine scores it. Parameters holds the
    // OPTIMIZED parameter values the pass ran with (name -> value as text), the metrics are the raw report numbers
    // (null where the native result carried none); CustomFitness is the bot's own fitness, set only when the native
    // optimizer ranked by the custom fitness function (WFO --criteria=fitness). A pass the host could not read back
    // is Crashed (kept, ranked last, never aborts the window).
    public sealed class WfoRawPass
    {
        public int Pass;
        public bool Crashed;
        public Dictionary<string, string> Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public double? NetProfit;
        public int? Trades;                         // the closing deals the native result counts (its total trades)
        public int? TradeSlots;                     // the pass's trades with split positions joined (positions with the same symbol, direction, label, entry and close time = one trade), when the native result tells them; null = it does not - the trade rules then count Trades
        public double? ProfitFactor;
        public double? MaxEquityDrawdownPercent;    // largest equity fall in % (of its running high)
        public double? MaxEquityDrawdownAbsolute;   // the same in account currency
        public double? CustomFitness;               // the bot's GetFitness, only for --criteria=fitness
    }

    // An optional capability a host MAY implement in addition to IWfoHost: run one in-sample optimization with the
    // platform's native optimizer instead of spawning the host executable's own `optimize` child. --opt-engine=native
    // uses it when the host implements it; a host that does not keeps the `optimize` child unchanged.
    public interface IWfoOptimizeTranslator
    {
        // Translate `req` to the native optimizer, run it, and return one raw pass per native pass. The engine scores
        // them and writes the report. The host owns the native formats and the child's lifetime (ctrader's native
        // optimize does not exit on its own: run it, wait until its result files are on disk, then terminate it).
        // Throws WfoStopException (a window-level failure) or WfoUsageException (a usage error) on failure.
        IReadOnlyList<WfoRawPass> RunOptimization(WfoOptimizeRequest req);
    }

    // [WFO-TRADING-CALENDAR 24.10.2026] An optional capability a host MAY implement in addition to IWfoHost: whether a
    // span of days holds at least one trading day. The engine refuses a plan with a test window that holds none - a
    // usage error, exit 2, before any child runs (also under --wfo-plan). Such a window has no trade of its own: on a
    // platform with exchange sessions its child writes no result and the run aborts, or the neighbouring trade is
    // attributed to it (measured 18.10.2026). A host that does not implement it is not
    // asked: a cTrader host (FX/CFD/crypto trade every day; cTrader's Symbol.MarketHours would be its source if needed).
    // The days are the window's calendar days exactly as the engine read --start/--end, so their zone is the host's
    // own date zone - the zone in which that host reads --start/--end.
    public interface IWfoTradingCalendar
    {
        bool HasTradingDay(DateTime fromDayHostZone, DateTime toDayHostZoneInclusive);
    }

    // [WFO-DYNAMIC 30.10.2026] An optional capability a host MAY implement in addition to IWfoHost: --wfo-dynamic, the
    // walk-forward that optimizes anew after every finished trade (WfoEngine.Dynamic.cs). A host that does not implement it
    // refuses --wfo-dynamic as a usage error. All times are UTC.
    public interface IWfoDynamicHost
    {
        // The window tokens of one in-sample pass that runs exactly over [startUtc, endUtc), with the bar event of the bar opening at
        // startUtc (the host may start the run earlier if its platform needs that for the event).
        IReadOnlyList<string> ExactWindowArgs(DateTime startUtc, DateTime endUtc);

        // The window tokens of a test run from startUtc, with the bar event of the bar opening there, that ends when its first trade
        // is closed and the account is flat, or at the end of lastDay.
        IReadOnlyList<string> OneTradeArgs(DateTime startUtc, DateTime lastDay);

        // The whole child command line that writes the open times of the chart series' bars to outFile: one per line, ascending,
        // yyyy-MM-ddTHH:mm:ss, up to lastDay and reaching at least barsBefore bars back from firstDay.
        IReadOnlyList<string> BarProbeArgs(IReadOnlyList<string> commonArgs, DateTime firstDay, DateTime lastDay, int barsBefore, string outFile, string reportPath);

        // Called after every finished step: the host removes what the step's children left that nobody reads afterwards (a chain
        // runs thousands of children).
        void CleanAfterStep(IReadOnlyList<string> commonArgs);
    }

    // [WFO-CHILD-MONITOR 27.10.2026] An optional capability a host MAY implement in addition to IWfoHost: receive every
    // console line of its children and bound their lifetime. Written for cTraderCliExtensions' ctrader-wfo, whose
    // children are Spotware's original ctrader-cli (it prints every internal log line to the console and has no working
    // session timeout); a host that does not implement it is unchanged.
    //   CaptureOutput: true = the engine redirects the child's stdout and stderr and hands every line to OnChildLine
    //                  (called from the child's reader threads, one per stream - the host synchronizes its own console
    //                  writes); false = the child writes to the shared console as before.
    //   ChildTimeout:  a child alive longer than this is terminated with its process tree and its window fails loud
    //                  (STOP, exit 3) - no silent hang; null = no bound.
    public interface IWfoChildMonitor
    {
        bool CaptureOutput { get; }
        TimeSpan? ChildTimeout { get; }
        void OnChildLine(string label, string line, bool stderr);
    }

    // [WFO-CHILD-EXIT 21.11.2026] An optional capability next to IWfoChildMonitor: the engine tells the host when a child it
    // started has ended - after the child's last console line was handed to OnChildLine and before the engine prints its
    // "<<<" line - with the exit code (98 = terminated past its time budget). A host that filters its children's output can
    // then show what it withheld when the child failed: the platform's own reason for an aborted run is often a plain line
    // a filter for warnings and errors does not let through.
    public interface IWfoChildExitMonitor
    {
        void OnChildExit(string label, int exitCode);
    }

    // An optional capability a host MAY implement in addition to IWfoHost: write the configuration of one parameter set, so
    // that each window's chosen set exists as a file that can be run as it is (the window without a test gives the live set).
    // The engine calls it for every window with the window's best values and writes a provenance sidecar (format 1, see
    // Provenance) next to the file: what that decision has seen. A host that does not implement it writes no file; the window
    // row then says so (winnerConfig null, winnerConfigNote).
    //   values: every optimized parameter -> its value (the same strings the engine passes as --<name>=<value>); every
    //           other parameter keeps the base configuration's value.
    //   path:   the full path of the file WITHOUT extension; the host appends its own (cTrader: .cbotset),
    //           writes the file there and returns the full path it wrote. Fails loud (an exception) when it cannot.
    public interface IWfoConfigWriter
    {
        string WriteConfig(IReadOnlyDictionary<string, string> values, string path);
    }

    // [TRIAL-LEDGER 12.11.2026] An optional capability a host MAY implement in addition to IWfoHost: count the trials and
    // measure the overfitting of a walk-forward. The engine reports every parameter set it evaluates (one in-sample pass,
    // one test segment of a chosen set) and, after the last window, the chosen procedure's stitched out-of-sample path; the
    // host appends the rows to its ledger and computes the measures with the library it links or with OverfitMath
    // (OverfitMath.cs: the formulas, a copy for hosts without such a library) - the engine itself calls none of them. A host
    // without the capability gets no rows; wfo_summary.json then says "overfit": null and why.
    //   Trial:   one evaluated set or the stitched path. DailyPnl is present when the child report carries the daily equity
    //            P&L series (tradeStatistics.equityRatios.periods.daily[]), else null; SharpeDailyAnnualized is the
    //            report's own Sharpe of that series when it carries one - ANNUALIZED, as the report writes it, not per
    //            period (a ledger that keeps per-period values computes them from DailyPnl). Windows are given as the
    //            engine read --start/--end: the first day and the day after the last day, 00:00, in the host's own date zone.
    //   Overfit: the measures of the stitched path, computed by the host from the trials it received: the number of trials
    //            behind the choice, the variance of their Sharpe ratios, the expected maximum Sharpe of that many trials, the
    //            Deflated Sharpe ratio of the stitched path and, when the host can build the trials-by-periods matrix, the
    //            probability of backtest overfitting. Null = the host cannot say (Note tells why).
    public sealed class WfoTrial
    {
        public string Level = "set";                       // "set" | "procedure"
        public int WindowIndex;                            // -1 for the stitched path
        public string WindowPart = "is";                   // "is" | "oos" | "stitched"
        public DateTime WindowFromDay;                     // first day 00:00, host date zone
        public DateTime WindowToDayExclusive;              // the day after the last day 00:00, host date zone
        public IReadOnlyDictionary<string, string> Parameters = new Dictionary<string, string>();   // the WHOLE set the child ran with (every parameter, the optimized ones with the pass's values; the report's list where there is one) - the same set hashes the same in every row; empty for the stitched path
        public double? Fitness;                            // the engine's fitness; null when unranked or not a pass
        public double? NetProfit;
        public int Trades;                                 // the trades the trade rules count: split positions joined where the report or the pass tells them, else the closing deals
        public double? SharpeDailyAnnualized;             // the child report's ANNUALIZED Sharpe of the daily equity P&L (equityRatios.sharpeDaily), when present
        public IReadOnlyList<WfoDailyPnl>? DailyPnl;       // the child report's daily equity P&L series, when present
        public string Report = "";                         // the child report (the host reads bot, tuple and config from its own sources)
        public string ProcedureText = "";                  // the walk-forward procedure as text: geometry, --opt, criteria, optimizer, engine, the result-relevant run options (sorted, files by SHA-256, no plumbing), base=<SHA-256 of the base configuration>, the bot's code
    }

    // One period of the daily equity P&L series of a child report: the period ends at ToUtc (the cut); Open = the last period
    // of a run, cut short at the run's end (its P&L joins the first period of the next window when both end at the same cut).
    public sealed class WfoDailyPnl
    {
        public DateTime ToUtc;
        public double Pnl;
        public bool Open;
    }

    // The host's measures of the stitched test path, named as the hosts' own optimize reports name them (one vocabulary for
    // every report that carries an "overfit" block): N at both levels, V, the per-period Sharpe moments of the stitched path,
    // the expected maximum Sharpe of N trials, PSR against 0, the Deflated Sharpe ratio, the minimum track record length in
    // periods, PBO when computed, and what the host read from its ledger.
    public sealed class WfoOverfit
    {
        public int TrialsProcedures;                       // N: distinct procedures of the bot the host counts (this one included)
        public int TrialsSets;                             // the sets evaluated in this run's windows (information)
        public double SharpeVariance;                      // V: variance of the procedures' per-period Sharpe ratios
        public int Periods;                                // daily periods of the stitched path
        public double SharpeDaily, Skew, Kurt;             // per-period moments of the stitched path
        public double ExpectedMaxSharpe;                   // of N trials with variance V
        public double Psr0;                                // probabilistic Sharpe ratio against 0
        public double Dsr;                                 // Deflated Sharpe ratio: the stitched path's Sharpe against ExpectedMaxSharpe
        public double MinTrackRecordLength;                // periods needed for PSR >= 0.95 against 0 (+infinity when none suffices)
        public double? Pbo;                                // probability of backtest overfitting; null when not computed
        public WfoLedgerInfo Ledger = new WfoLedgerInfo(); // what the host read for N and V
        public string Note = "";                           // what could not be computed and why
    }

    public sealed class WfoLedgerInfo
    {
        public string Folder = "";                         // the ledger folder read
        public int Files;                                  // files read
        public int Rows;                                   // rows read
        public int Malformed;                              // rows skipped as malformed (a host that stops on them reports 0)
    }

    public interface IWfoTrialLedger
    {
        void Trial(WfoTrial trial);
        WfoOverfit? Overfit(WfoTrial stitched);
    }

    // [DAILY-SOURCE] An optional capability a host MAY implement in addition to IWfoHost: the daily equity P&L of a child
    // report that carries none. The trial ledger needs that series (tradeStatistics.equityRatios.periods.daily[]) for every
    // evaluated set's Sharpe ratio and for the stitched test path; a platform whose report has no such series can still
    // give one. The engine asks only for a report WITHOUT the series and only when the host counts trials, takes the answer
    // in the report's place, and names the source and its precision in the summary ("overfit"."dailySeries"). For a report
    // in cTrader's native format EquityPointsSeries.FromReport builds the series from equity.points[] and history.items[];
    // a host of another platform brings its own. Without the capability nothing changes.
    //   DailySeries: the series of the report at reportPath, periods cut Monday-Friday 17:00 New York like the reports' own
    //                (EquityPeriodSeries); Periods = null when none can be built (Note says why). Does not throw.
    public interface IWfoDailySeriesSource
    {
        WfoDailySeries DailySeries(string reportPath);
    }
}
