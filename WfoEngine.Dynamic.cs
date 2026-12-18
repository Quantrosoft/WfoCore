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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace WfoCore
{
    // [WFO-DYNAMIC 30.10.2026] Walk-forward without a time grid: the trades set the rhythm.
    //   1. optimize every --opt parameter over the last --wfo-is-bars bars before the moment t,
    //   2. run the winner from t until its first trade is closed and the account is flat,
    //   3. t = the open of the first bar after that close; back to 1.
    // --start..--end is the range of the trades; the in-sample bars of the first step lie before --start. The chain ends when a
    // test run reaches --end without a trade or the next bar lies after --end (--wfo-max-steps ends it earlier).
    //
    // In-sample: WfoCore's own optimizer over real backtest children (--opt-engine=backtest), genetic unless --optimizer says
    // otherwise, ranked by --criteria (default goal). A window in which no pass can be ranked - with goal: no pass with two closed
    // trades - is a legitimate market result, not a failure: the step keeps the parameters of the step before (the base
    // configuration for the first step), says so on the console and writes param_source=carried in wfo_trades.csv.
    //
    // Test: a backtest child from t with the balance the step before ended with. The trades of all steps form one account: the
    // equity drawdown of the chain is computed from the measured extremes of each run (the bot's [EQDD-CALMAR] line): a later
    // run's low is compared with the highest equity of the runs before it, so the chain figure is as tick-exact as the runs.
    //
    // --optimizer=random is the control group: no optimization, each step draws one combination of the --opt space from a generator
    // seeded by --wfo-seed and the step. A chain that optimizes has to beat the spread of such chains to have shown anything.
    // --wfo-seed also seeds the genetic optimizer of a dynamic step (default 12345); outside --wfo-dynamic the four dynamic keys
    // (--wfo-is-bars, --wfo-max-steps, --wfo-keep-passes, --wfo-seed) are a usage error (WfoEngine.cs, [DYNAMIC-ONLY-KEYS]).
    //
    // One continuous backtest of the base configuration over the range gives the comparison (base_continuous.json) - and the
    // proof of the mechanism: with a one-point --opt (the base values) the chain must show the trades of that run.
    //
    // Output in the run folder: wfo_summary.json, wfo_trades.csv (one row per trade), per step tNNNNN_is_opt.json (all passes of
    // the optimization) and tNNNNN_oos.json + .print.log (the test run). The per-pass reports of a step are deleted once its
    // winner is known unless --wfo-keep-passes is given. --wfo-resume continues a chain: a step whose reports exist is read, not run.
    public static partial class WfoEngine
    {
        private static int RunDynamic(Options o, IWfoHost host, string[] args)
        {
            if (!(host is IWfoDynamicHost dynamicHost))
            {
                return DynamicUsageError(host, "--wfo-dynamic: " + host.ToolName + " has no dynamic walk-forward");
            }
            if (o.OptEngine != "backtest")
            {
                return DynamicUsageError(host, "--wfo-dynamic needs --opt-engine=backtest: every pass of a step must run over an exact bar window");
            }
            if (o.Plan)
            {
                return DynamicUsageError(host, "--wfo-dynamic has no --wfo-plan: its windows follow from the trades");
            }
            foreach (string name in o.OptNames)
            {
                if (!o.Ctx.BaseParameters.ContainsKey(name))
                {
                    return DynamicUsageError(host, "the base configuration has no value for the optimized parameter '" + name + "' (" + o.Ctx.BaseConfigField + ")");
                }
            }
            if (!o.Common.Any((string a) => a.StartsWith("--balance=", StringComparison.OrdinalIgnoreCase)))
            {
                return DynamicUsageError(host, "--wfo-dynamic needs --balance=<start balance>: the test runs carry the balance from trade to trade");
            }
            if (OptOnlyValue(o, "optimizer") == null)
            {
                o.OptimizeOnly.Add("--optimizer=genetic");
            }
            if (OptOnlyValue(o, "criteria") == null)
            {
                o.OptimizeOnly.Add("--criteria=goal");
            }
            string? criteriaError = CriteriaUsageError(o);
            if (criteriaError != null)
            {
                return DynamicUsageError(host, criteriaError);
            }

            Directory.CreateDirectory(o.OutDir);
            string? runFolderError = EnterRunFolder(o, host, args);
            if (runFolderError != null)
            {
                return DynamicUsageError(host, runFolderError);
            }
            Console.WriteLine("[WFO-DYN] range " + D(o.Start) + ".." + D(o.End) + " | in-sample " + o.IsBars + " bars | optimized: " + string.Join(", ", o.OptNames)
                + " | " + OptOnlyValue(o, "optimizer") + " by " + OptOnlyValue(o, "criteria") + " | base: " + o.Ctx.BaseConfigField + " | out: " + o.OutDir);

            DynamicChain chain = new DynamicChain();
            string? failure = null;
            int exitCode = 0;
            try
            {
                chain.Balance = StartBalance(o);
                chain.StartBalance = chain.Balance;
                chain.Peak = chain.Balance;
                foreach (string name in o.OptNames)
                {
                    chain.Parameters[name] = o.Ctx.BaseParameters[name];
                }
                chain.Base = RunBaseContinuous(o, host);
                DateTime[] bars = LoadBarTimes(o, host, dynamicHost);
                int cursor = FirstBarAtOrAfter(bars, o.Start);
                if (cursor < o.IsBars)
                {
                    throw new WfoStopException("--wfo-is-bars=" + o.IsBars + ": only " + cursor + " bars of the symbol lie before " + D(o.Start)
                        + " - the first step has no complete in-sample window; start later or take fewer bars");
                }
                int step = 1;
                while (cursor < bars.Length && bars[cursor].Date <= o.End && (o.MaxSteps == 0 || step <= o.MaxSteps))
                {
                    cursor = RunDynamicStep(o, host, dynamicHost, bars, cursor, step, chain);
                    dynamicHost.CleanAfterStep(o.Common);
                    WriteDynamicSummary(o, chain, null);
                    step++;
                }
                Console.WriteLine("[WFO-DYN] chain ended after " + chain.Steps.Count + " step(s): " + chain.EndReason(o, cursor, bars, step));
            }
            catch (WfoStopException ex)
            {
                failure = ex.Message;
                exitCode = 3;
                Console.WriteLine("[WFO-DYN] STOP: " + ex.Message);
            }
            WriteDynamicSummary(o, chain, failure);
            return exitCode;
        }

        private static int DynamicUsageError(IWfoHost host, string message)
        {
            Console.WriteLine("[WFO] usage error: " + message);
            Console.WriteLine(host.Usage);
            return 2;
        }

        private static double StartBalance(Options o)
        {
            string text = o.Common.First((string a) => a.StartsWith("--balance=", StringComparison.OrdinalIgnoreCase)).Substring("--balance=".Length);
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double balance) || balance <= 0.0)
            {
                throw new WfoStopException("--balance=" + text + " is not a positive number");
            }
            return balance;
        }

        // ---- one step: optimize over the last n bars, one trade with the winner ----

        // Returns the bar index of the next step; bars.Length when the chain is over.
        private static int RunDynamicStep(Options o, IWfoHost host, IWfoDynamicHost dynamicHost, DateTime[] bars, int cursor, int step, DynamicChain chain)
        {
            string tag = "t" + step.ToString("D5", CultureInfo.InvariantCulture);
            DateTime moment = bars[cursor];
            DateTime isStart = bars[cursor - o.IsBars];
            string isOpt = Path.Combine(o.OutDir, tag + "_is_opt.json");
            string method = OptOnlyValue(o, "optimizer")!.Trim();
            bool random = string.Equals(method, "random", StringComparison.OrdinalIgnoreCase);
            Console.WriteLine();
            Console.WriteLine("[WFO-DYN] === step " + step + (random ? ": random parameters" : ": in-sample " + DT(isStart) + " .. " + DT(moment) + " UTC (" + o.IsBars + " bars)"));
            if (random)
            {
                // nothing to optimize
            }
            else if (o.Resume && ReportComplete(isOpt))
            {
                Console.WriteLine("[WFO-DYN] step " + step + " optimization: skipped, report exists (--wfo-resume): " + isOpt);
            }
            else
            {
                Window window = new Window
                {
                    Index = step,
                    IsStart = isStart,
                    IsEnd = moment,
                    HasTest = true,
                    ExactIsArgs = dynamicHost.ExactWindowArgs(isStart, moment),
                    ExactIsTradingDays = GoalFitnessMath.CalmarTradingDays(isStart, moment),
                };
                OptimizerOptions opts = new OptimizerOptions
                {
                    Population = OptOnlyInt(o, "population", 30),
                    MaxIterations = OptOnlyInt(o, "max-iterations", 20),
                    Stagnation = OptOnlyInt(o, "stagnation", 5),
                    Top = OptOnlyInt(o, "top", 0),
                    Seed = o.Seed,
                };
                BacktestEvaluator evaluator = new BacktestEvaluator(o, window, host, OptOnlyValue(o, "criteria"), method, tag + "_is_opt", OptOnlyInt(o, "parallel", 1));
                if (RunParamOptimizer(o.OptSpec, method, opts, evaluator, isOpt) != 0)
                {
                    throw new WfoStopException("step " + step + ": no pass of the optimization completed - " + isOpt);
                }
            }
            List<JsonElement> passes = random ? new List<JsonElement>() : ReadPasses(isOpt);
            string passDir = Path.Combine(o.OutDir, tag + "_is_opt_passes");
            if (!o.KeepPasses && Directory.Exists(passDir))
            {
                Directory.Delete(passDir, true);
            }
            // [MIN-TRADES 09.11.2026] only passes with a fitness and the window's minimum trades are ranked (RankedFitness)
            int isDays = GoalFitnessMath.CalmarTradingDays(isStart, moment);
            JsonElement? best = passes.Where((JsonElement p) => RankedFitness(p, isDays).HasValue)
                .OrderByDescending((JsonElement p) => RankedFitness(p, isDays)!.Value)
                .ThenByDescending((JsonElement p) => Num(p, "netProfit") ?? double.NegativeInfinity)
                .Cast<JsonElement?>()
                .FirstOrDefault();
            string source;
            if (random)
            {
                source = "random";
                foreach (KeyValuePair<string, string> drawn in ParamOptimizer.RandomCombination(o.OptSpec, unchecked(o.Seed * 1000003 + step)))
                {
                    chain.Parameters[drawn.Key] = drawn.Value;
                }
            }
            else if (best.HasValue)
            {
                source = "optimized";
                foreach (string name in o.OptNames)
                {
                    chain.Parameters[name] = ParamValue(best.Value, name, isOpt);
                }
            }
            else
            {
                source = "carried";
                Console.WriteLine("[WFO-DYN] step " + step + ": none of the " + passes.Count + " passes can be ranked by " + OptOnlyValue(o, "criteria")
                    + " in this window (at least " + GoalFitnessMath.MinTrades(isDays).ToString(CultureInfo.InvariantCulture)
                    + " closed trades needed in " + isDays.ToString(CultureInfo.InvariantCulture) + " trading days) - the step keeps the parameters it had");
            }

            string report = Path.Combine(o.OutDir, tag + "_oos.json");
            List<string> testArgs = new[] { "backtest" }.Concat(o.Ctx.IdentityArgs)
                .Concat(o.Common.Where((string a) => !a.StartsWith("--balance=", StringComparison.OrdinalIgnoreCase)))
                .Concat(new[] { "--balance=" + chain.Balance.ToString("R", CultureInfo.InvariantCulture) })
                .Concat(o.OptNames.Select((string n) => "--" + n + "=" + chain.Parameters[n]))
                .Concat(dynamicHost.OneTradeArgs(moment, o.End))
                .Concat(new[] { "--report-json=" + report }).ToList();
            RunChildren(o, host, new ChildSpec { Label = tag + " trade", Args = testArgs, Report = report, PrintLog = PrintLogFor(host, report) });

            Dictionary<string, string> ran = o.OptNames.ToDictionary((string n) => n, (string n) => chain.Parameters[n]);
            ReadBacktest(report, PrintLogFor(host, report), o.OptNames, ran);
            BacktestMetrics m = BacktestReportReader.Read(report);
            if (m.Missing || !m.HasHistory)
            {
                throw new WfoStopException(report + ": " + (m.Missing ? "not readable" : m.HistoryError));
            }
            chain.AddEquityRange(ReadEquityRange(PrintLogFor(host, report), report));

            DynamicStep row = new DynamicStep
            {
                Step = step,
                IsStart = isStart,
                TestStart = moment,
                IsPasses = passes.Count,
                ParamSource = source,
                IsBestFitness = best.HasValue ? Num(best.Value, "fitness") : null,
                IsBestNet = best.HasValue ? Num(best.Value, "netProfit") : null,
                IsBestTrades = best.HasValue ? Int(best.Value, "totalTrades") : null,
                Parameters = ran,
            };
            chain.Steps.Add(row);
            chain.Balance = m.EndingBalance;
            foreach (DynamicTrade trade in ReadTrades(report))
            {
                if (trade.EntryUtc < moment)
                {
                    throw new WfoStopException(report + ": the trade entered at " + DTS(trade.EntryUtc) + ", before the moment of its step " + DT(moment)
                        + " (a host may start a run shortly before that moment; a strategy that trades outside its bar events can enter there)");
                }
                trade.Step = row;
                chain.Trades.Add(trade);
                Console.WriteLine("[WFO-DYN] step " + step + " trade: " + trade.Direction + " " + DTS(trade.EntryUtc) + " .. " + DTS(trade.ExitUtc) + " UTC, net "
                    + trade.Net.ToString("0.00", CultureInfo.InvariantCulture) + ", balance " + trade.BalanceAfter.ToString("0.00", CultureInfo.InvariantCulture)
                    + " | " + string.Join(" ", ran.Select((KeyValuePair<string, string> kv) => kv.Key + "=" + kv.Value)));
            }
            if (m.TradeNet.Length == 0)
            {
                Console.WriteLine("[WFO-DYN] step " + step + ": no trade until " + D(o.End));
                chain.NoTradeUntilEnd = true;
                return bars.Length;
            }
            DateTime lastExit = m.TradeExitUtc.Max();
            int next = FirstBarAfter(bars, lastExit);
            if (next <= cursor)
            {
                throw new WfoStopException(report + ": the trade closed at " + DTS(lastExit) + ", before the start of its own run " + DT(moment));
            }
            return next;
        }

        // ---- the bars of the chart series ----

        private static DateTime[] LoadBarTimes(Options o, IWfoHost host, IWfoDynamicHost dynamicHost)
        {
            string file = Path.Combine(o.OutDir, "bar_times.txt");
            string report = Path.Combine(o.OutDir, "bar_probe.json");
            if (!(o.Resume && File.Exists(file)))
            {
                IReadOnlyList<string> probeArgs = dynamicHost.BarProbeArgs(o.Common, o.Start, o.End, o.IsBars, file, report);
                RunChildren(o, host, new ChildSpec { Label = "bar probe", Args = probeArgs.ToList(), Report = report, PrintLog = PrintLogFor(host, report) });
            }
            if (!File.Exists(file))
            {
                throw new WfoStopException("the bar probe wrote no bar list: " + file);
            }
            DateTime[] bars = File.ReadAllLines(file).Where((string l) => l.Length > 0)
                .Select((string l) => DateTime.ParseExact(l, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None)).ToArray();
            for (int i = 0; i < bars.Length; i++)
            {
                if (i > 0 && bars[i] <= bars[i - 1])
                {
                    throw new WfoStopException(file + ": bar times are not ascending at line " + (i + 1));
                }
                if (bars[i].Second != 0 || bars[i].Millisecond != 0)
                {
                    throw new WfoStopException(file + ": bar " + (i + 1) + " opens at " + bars[i].ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                        + " - the dynamic walk-forward starts its runs on whole minutes, so it needs a time-based chart period of at least one minute");
                }
            }
            Console.WriteLine("[WFO-DYN] " + bars.Length + " bars of the chart series" + (bars.Length > 0 ? ", " + DT(bars[0]) + " .. " + DT(bars[bars.Length - 1]) + " UTC" : ""));
            return bars;
        }

        private static int FirstBarAtOrAfter(DateTime[] bars, DateTime t)
        {
            int i = Array.BinarySearch(bars, t);
            return i >= 0 ? i : ~i;
        }

        private static int FirstBarAfter(DateTime[] bars, DateTime t)
        {
            int i = Array.BinarySearch(bars, t);
            return i >= 0 ? i + 1 : ~i;
        }

        // ---- reading a test run ----

        // The bot's measured extremes of one run; see DynamicChain.AddEquityRange.
        private sealed class EquityRange
        {
            public double MaxEquity, MinEquity, MaxDrawdownAbs, MaxDrawdownPct;
            public bool Proportional;
        }

        private static EquityRange ReadEquityRange(string? printLog, string report)
        {
            string[] line = printLog != null && File.Exists(printLog)
                ? File.ReadAllLines(printLog).Where((string l) => l.IndexOf("[EQDD-CALMAR]", StringComparison.Ordinal) >= 0)
                    .Select((string l) => l.Substring(l.IndexOf("[EQDD-CALMAR]", StringComparison.Ordinal))).Distinct().ToArray()
                : Array.Empty<string>();
            if (line.Length != 1)
            {
                throw new WfoStopException(report + ": " + line.Length + " [EQDD-CALMAR] line(s) in the print log (expected one): the dynamic walk-forward needs the bot's own equity measurement");
            }
            Dictionary<string, string> tokens = line[0].Split(' ').Where((string t) => t.IndexOf('=') > 0)
                .GroupBy((string t) => t.Substring(0, t.IndexOf('='))).ToDictionary((IGrouping<string, string> g) => g.Key, (IGrouping<string, string> g) => g.First().Substring(g.Key.Length + 1));
            double Token(string key)
            {
                if (!tokens.TryGetValue(key, out string? v) || !double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                {
                    throw new WfoStopException(report + ": the [EQDD-CALMAR] line has no " + key + "= (the bot prints an older form of the line): " + line[0]);
                }
                return d;
            }
            return new EquityRange
            {
                MaxEquity = Token("max_equity"),
                MinEquity = Token("min_equity"),
                MaxDrawdownAbs = Token("max_dd_abs"),
                MaxDrawdownPct = Token("max_dd_pct"),
                Proportional = tokens.TryGetValue("sizes_proportional", out string? p) && p == "true",
            };
        }

        private sealed class DynamicTrade
        {
            public DynamicStep Step = null!;
            public string Direction = "";
            public DateTime EntryUtc, ExitUtc;
            public double Net, BalanceAfter;
            public double? Volume, EntryPrice, ClosePrice, Commissions, Swaps;
        }

        private static List<DynamicTrade> ReadTrades(string report)
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(report));
            List<DynamicTrade> trades = new List<DynamicTrade>();
            DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
            foreach (JsonElement item in doc.RootElement.GetProperty("history").GetProperty("items").EnumerateArray())
            {
                trades.Add(new DynamicTrade
                {
                    Direction = item.TryGetProperty("direction", out JsonElement dir) ? dir.GetString() ?? "" : "",
                    EntryUtc = epoch.AddMilliseconds(item.GetProperty("entryTime").GetDouble()),
                    ExitUtc = epoch.AddMilliseconds(item.GetProperty("closeTime").GetDouble()),
                    Net = item.GetProperty("net").GetDouble(),
                    BalanceAfter = Num(item, "balance") ?? double.NaN,
                    Volume = Num(item, "volume"),
                    EntryPrice = Num(item, "entryPrice"),
                    ClosePrice = Num(item, "closePrice"),
                    Commissions = Num(item, "commissions"),
                    Swaps = Num(item, "swaps"),
                });
            }
            return trades;
        }

        // ---- the comparison: one continuous run of the base configuration ----

        private static Dictionary<string, object?> RunBaseContinuous(Options o, IWfoHost host)
        {
            string report = Path.Combine(o.OutDir, "base_continuous.json");
            List<string> runArgs = new[] { "backtest" }.Concat(o.Ctx.IdentityArgs).Concat(o.Common)
                .Concat(new[] { "--start=" + D(o.Start), "--end=" + D(o.End), "--report-json=" + report }).ToList();
            RunChildren(o, host, new ChildSpec { Label = "base configuration, whole range", Args = runArgs, Report = report, PrintLog = PrintLogFor(host, report) });
            return ReadBacktest(report, PrintLogFor(host, report), o.OptNames, o.OptNames.ToDictionary((string n) => n, (string n) => o.Ctx.BaseParameters[n]),
                OptOnlyValue(o, "criteria"), WindowTradingDays(o.Start, o.End));
        }

        // ---- the chain ----

        private sealed class DynamicStep
        {
            public int Step;
            public DateTime IsStart, TestStart;
            public int IsPasses;
            public string ParamSource = "";
            public double? IsBestFitness, IsBestNet;
            public int? IsBestTrades;
            public Dictionary<string, string> Parameters = new Dictionary<string, string>();
        }

        private sealed class DynamicChain
        {
            public double StartBalance, Balance, Peak;
            public double MaxFallAbs, MaxFallPct;
            public bool Proportional;
            public bool NoTradeUntilEnd;
            public Dictionary<string, string> Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public List<DynamicStep> Steps = new List<DynamicStep>();
            public List<DynamicTrade> Trades = new List<DynamicTrade>();
            public Dictionary<string, object?>? Base;

            // A fall inside the run, or from the highest equity of the runs before it to this run's low - whichever is larger.
            public void AddEquityRange(EquityRange r)
            {
                double across = Peak - r.MinEquity;
                MaxFallAbs = Math.Max(MaxFallAbs, Math.Max(across, r.MaxDrawdownAbs));
                MaxFallPct = Math.Max(MaxFallPct, Math.Max(Peak > 0.0 ? across / Peak * 100.0 : 0.0, r.MaxDrawdownPct));
                Peak = Math.Max(Peak, r.MaxEquity);
                Proportional = r.Proportional;
            }

            public string EndReason(Options o, int cursor, DateTime[] bars, int step)
            {
                if (NoTradeUntilEnd) return "no further trade until " + D(o.End);
                if (o.MaxSteps > 0 && step > o.MaxSteps && cursor < bars.Length && bars[cursor].Date <= o.End) return "--wfo-max-steps=" + o.MaxSteps;
                return "the next bar lies after " + D(o.End);
            }
        }

        private static void WriteDynamicSummary(Options o, DynamicChain chain, string? failure)
        {
            DateTime[] entries = chain.Trades.Select((DynamicTrade t) => t.EntryUtc).ToArray();
            DateTime[] exits = chain.Trades.Select((DynamicTrade t) => t.ExitUtc).ToArray();
            double[] nets = chain.Trades.Select((DynamicTrade t) => t.Net).ToArray();
            double net = chain.Balance - chain.StartBalance;
            double ddOnStart = chain.Proportional ? chain.MaxFallPct / 100.0 * chain.StartBalance : chain.MaxFallAbs;
            double evenness = GoalFitnessMath.EvennessPearson(entries, exits, nets, chain.StartBalance);
            double calmar = GoalFitnessMath.Calmar(net, WindowTradingDays(o.Start, o.End), ddOnStart);
            double winners = GoalFitnessMath.WinnersPerMonth(entries, exits, nets);
            Dictionary<string, object?> summary = new Dictionary<string, object?>
            {
                ["command"] = "wfo",
                ["mode"] = "dynamic: re-optimize over the last " + o.IsBars + " bars after every finished trade",
                ["algo"] = o.Ctx.AlgoField,
                ["baseCbotset"] = o.Ctx.BaseConfigField,
                ["opt"] = o.OptSpec,
                ["optimizeOptions"] = o.OptimizeOnly,
                ["commonOptions"] = o.Common,
                ["range"] = D(o.Start) + ".." + D(o.End),
                ["isBars"] = o.IsBars,
                ["failure"] = failure,
                ["steps"] = chain.Steps.Count,
                ["stepsCarried"] = chain.Steps.Count((DynamicStep s) => s.ParamSource == "carried"),
                ["trades"] = chain.Trades.Count,
                ["startBalance"] = chain.StartBalance,
                ["endBalance"] = chain.Balance,
                ["net"] = net,
                ["maxEquityDrawdownAbs"] = chain.MaxFallAbs,
                ["maxEquityDrawdownPercentOfHigh"] = chain.MaxFallPct,
                ["equityDrawdownOnStart"] = ddOnStart,
                ["equityDrawdownOnStartPercent"] = chain.StartBalance > 0.0 ? ddOnStart / chain.StartBalance * 100.0 : (double?)null,
                ["sizesProportional"] = chain.Proportional,
                ["evenness"] = double.IsNaN(evenness) ? null : (double?)evenness,
                ["calmar"] = double.IsNaN(calmar) ? null : (double?)calmar,
                ["winnersPerMonth"] = double.IsNaN(winners) ? null : (double?)winners,
                ["baseContinuous"] = chain.Base,
            };
            string json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
            string path = Path.Combine(o.OutDir, "wfo_summary.json");
            File.WriteAllText(path + ".tmp", json, new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);   // net48 File.Move has no overwrite overload
            File.Move(path + ".tmp", path);

            StringBuilder csv = new StringBuilder();
            csv.Append("step,is_start_utc,test_start_utc,is_passes,param_source,is_best_fitness,is_best_net,is_best_trades,direction,entry_utc,exit_utc,net,balance_after,volume,entry_price,close_price,commissions,swaps");
            foreach (string n in o.OptNames)
            {
                csv.Append(',').Append(n);
            }
            csv.Append('\n');
            foreach (DynamicTrade t in chain.Trades)
            {
                DynamicStep s = t.Step;
                csv.Append(string.Join(",", new object?[] { s.Step, DT(s.IsStart), DT(s.TestStart), s.IsPasses, s.ParamSource, s.IsBestFitness, s.IsBestNet, s.IsBestTrades,
                    t.Direction, DTS(t.EntryUtc), DTS(t.ExitUtc), t.Net, t.BalanceAfter, t.Volume, t.EntryPrice, t.ClosePrice, t.Commissions, t.Swaps }.Select(Csv)));
                foreach (string n in o.OptNames)
                {
                    csv.Append(',').Append(s.Parameters[n]);
                }
                csv.Append('\n');
            }
            File.WriteAllText(Path.Combine(o.OutDir, "wfo_trades.csv"), csv.ToString(), new UTF8Encoding(false));
            Console.WriteLine("[WFO-DYN] " + chain.Steps.Count + " step(s), " + chain.Trades.Count + " trade(s), net " + net.ToString("0.00", CultureInfo.InvariantCulture)
                + ", equity drawdown " + chain.MaxFallPct.ToString("0.000", CultureInfo.InvariantCulture) + " % of the high, on the start balance "
                + ddOnStart.ToString("0.00", CultureInfo.InvariantCulture));
        }

        private static string DT(DateTime t)
        {
            return t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        private static string DTS(DateTime t)
        {
            return t.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        }
    }
}
