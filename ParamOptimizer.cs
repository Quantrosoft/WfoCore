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
    // One parameter combination to evaluate.
    public sealed class PassInput
    {
        public int Pass;
        public IReadOnlyDictionary<string, string> Parameters = new Dictionary<string, string>();
    }

    // The result of evaluating one combination. Fitness is computed by the host
    // evaluator from the backtest report according to --criteria, so this optimizer
    // stays criteria-agnostic. A crashed pass is kept (ranked last), never dropped.
    // Parameters: every parameter the pass ran with, as the host measured it (the child
    // report's parameters[]), so the report lists the whole configuration as a platform's own
    // optimize report does; a crashed pass carries only its combination.
    public sealed class PassResult
    {
        public int Pass;
        public IReadOnlyDictionary<string, string> Parameters = new Dictionary<string, string>();
        public bool Crashed;
        public double? Fitness;
        public double? NetProfit;
        public int? TotalTrades;
        // [TRADE-SLOTS 21.11.2026] the pass's trades (BacktestMetrics.TradeSlots: positions with the same symbol, direction,
        // label, entry and close time = one trade; on the native engine WfoRawPass.TradeSlots, when the host's optimizer tells
        // them); null when the engine told no trades - then the trade rules count TotalTrades, the closing deals. Written as
        // "tradeSlots" into the passes[] report.
        public int? TradeSlots;
        // [GOAL 11.10.2026] The three goals a host scored the pass by (--criteria=goal: evenness of the
        // balance curve, Calmar on the equity drawdown, winners per month, and the goal fitness
        // of the three, GoalFitnessMath). HasGoal says the host computed them; a value it could not measure is NaN
        // here and null in the report. A pass without a measurable goal fitness has Fitness == null and ranks
        // last. Hosts that do not score by the goals leave HasGoal false and their report is unchanged.
        public bool HasGoal;
        public double Evenness = double.NaN;
        public double Calmar = double.NaN;
        public double WinnersPerMonth = double.NaN;
        public double GoalFitness = double.NaN;
    }

    // Runs a batch of combinations (the host decides how many in parallel) and
    // returns one result per input, in the same order.
    public interface IPassEvaluator
    {
        IReadOnlyList<PassResult> Evaluate(IReadOnlyList<PassInput> batch);
    }

    public sealed class OptimizerOptions
    {
        public int Population = 30;      // genetic: individuals per generation
        public int MaxIterations = 20;   // genetic: generations
        public int Stagnation = 5;       // genetic: stop after this many generations without improvement
        public int Top = 0;              // console table size (0 = all); the report always keeps every pass
        public int Seed = 12345;         // genetic: deterministic RNG seed
        public long MaxGridCombos = 100000;  // grid: hard cap, fail loud above it
    }

    // Grid and genetic parameter search over a host evaluator, writing the passes[]
    // report that WfoCore.WfoEngine.ReadPasses consumes - the same schema ctrader's
    // optimize command produces. The parameter space comes from the --opt spec:
    //   Name:min:max[:step]   numeric range (step default 1)
    //   Name:A|B|C            discrete set of values
    // (The engine-driven "Name:*" of the desktop optimizer is not available headless -
    //  it needs the engine's own declared range - so an explicit range is required.)
    public static class ParamOptimizer
    {
        public sealed class OptException : Exception
        {
            public OptException(string message) : base(message) { }
        }

        private sealed class Dimension
        {
            public string Name = "";
            public List<string> Values = new List<string>();  // candidate values as text (the child's --Name=value)
        }

        // method: "grid" | "genetic". Returns 0 on success, writes optReportPath.
        public static int Run(string optSpec, string method, OptimizerOptions opts,
            IPassEvaluator evaluator, string optReportPath, Action<string> log)
        {
            List<Dimension> space = ParseSpace(optSpec);
            long combos = 1;
            foreach (Dimension d in space) combos *= d.Values.Count;
            log($"[OPT] {method} over {space.Count} parameter(s), {combos} grid combination(s): "
                + string.Join(", ", space.Select(d => d.Name + "[" + d.Values.Count + "]")));

            List<PassResult> results;
            if (string.Equals(method, "genetic", StringComparison.OrdinalIgnoreCase))
            {
                results = RunGenetic(space, opts, evaluator, log);
            }
            else if (string.Equals(method, "grid", StringComparison.OrdinalIgnoreCase)
                || string.Equals(method, "default", StringComparison.OrdinalIgnoreCase))
            {
                if (combos > opts.MaxGridCombos)
                {
                    throw new OptException($"grid has {combos} combinations, above the cap {opts.MaxGridCombos}; "
                        + "narrow the --opt ranges or use --optimizer=genetic");
                }
                results = RunGrid(space, evaluator, log);
            }
            else
            {
                throw new OptException("--optimizer=" + method + " is not known (grid | genetic)");
            }

            // [WFO-EXPECTED-PASSES] the grid must deliver every combination; a genetic run has no fixed pass count
            bool genetic = string.Equals(method, "genetic", StringComparison.OrdinalIgnoreCase);
            WriteReport(optReportPath, optSpec, method, space, results, genetic ? (long?)null : combos);
            PrintTable(results, space, opts.Top, log);
            int ranked = results.Count(r => !r.Crashed);
            log($"[OPT] {results.Count} pass(es), {ranked} completed, report: {optReportPath}");
            return ranked > 0 ? 0 : 3;
        }

        private static List<Dimension> ParseSpace(string optSpec)
        {
            if (string.IsNullOrWhiteSpace(optSpec))
                throw new OptException("--opt is required (Name:min:max[:step] or Name:A|B|C, comma-separated)");
            List<Dimension> space = new List<Dimension>();
            foreach (string partRaw in optSpec.Split(','))
            {
                string part = partRaw.Trim();
                if (part.Length == 0) continue;
                int c = part.IndexOf(':');
                if (c < 0)
                    throw new OptException("--opt entry '" + part + "' needs Name:min:max[:step] or Name:A|B|C");
                string name = part.Substring(0, c).Trim();
                string rest = part.Substring(c + 1).Trim();
                if (name.Length == 0)
                    throw new OptException("--opt entry '" + part + "' has an empty parameter name");
                Dimension d = new Dimension { Name = name };
                if (rest == "*")
                {
                    throw new OptException("--opt " + name + ":* (the engine's full declared range) is not available "
                        + "headless; give Name:min:max[:step] or Name:A|B|C");
                }
                if (rest.IndexOf('|') >= 0)
                {
                    foreach (string v in rest.Split('|'))
                    {
                        string vt = v.Trim();
                        if (vt.Length > 0) d.Values.Add(vt);
                    }
                    if (d.Values.Count == 0)
                        throw new OptException("--opt " + name + ": empty value list");
                }
                else
                {
                    string[] f = rest.Split(':');
                    if (f.Length < 2 || f.Length > 3)
                        throw new OptException("--opt " + name + " numeric range needs min:max[:step], got '" + rest + "'");
                    double min = Dbl(f[0], name), max = Dbl(f[1], name);
                    double step = f.Length == 3 ? Dbl(f[2], name) : 1.0;
                    if (step <= 0) throw new OptException("--opt " + name + " step must be > 0");
                    if (max < min) throw new OptException("--opt " + name + " max < min");
                    // [OPT-DOUBLE-EXACT] count the grid in decimal (min + n*step), not by accumulating a double, so a
                    // fractional step gives clean values (0.1, 0.2, 0.3 - never 0.30000000000000004). Matches the
                    // native optimize's exactness; the child runs with the exact value.
                    bool whole = IsWhole(min) && IsWhole(max) && IsWhole(step);
                    decimal dmin = (decimal)min, dmax = (decimal)max, dstep = (decimal)step;
                    for (decimal dv = dmin; dv <= dmax + dstep / 1000m; dv += dstep)
                    {
                        d.Values.Add(whole
                            ? ((long)Math.Round(dv)).ToString(CultureInfo.InvariantCulture)
                            : dv.ToString(CultureInfo.InvariantCulture));
                    }
                }
                space.Add(d);
            }
            if (space.Count == 0)
                throw new OptException("--opt holds no parameter");
            return space;
        }

        private static double Dbl(string s, string name)
        {
            if (!double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                throw new OptException("--opt " + name + ": '" + s + "' is not a number");
            return v;
        }

        private static bool IsWhole(double v) => Math.Abs(v - Math.Round(v)) < 1e-9;

        private static List<PassResult> RunGrid(List<Dimension> space, IPassEvaluator evaluator, Action<string> log)
        {
            List<PassInput> all = new List<PassInput>();
            int[] idx = new int[space.Count];
            int pass = 0;
            while (true)
            {
                Dictionary<string, string> combo = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < space.Count; i++) combo[space[i].Name] = space[i].Values[idx[i]];
                all.Add(new PassInput { Pass = pass++, Parameters = combo });
                int k = space.Count - 1;
                while (k >= 0)
                {
                    if (++idx[k] < space[k].Values.Count) break;
                    idx[k] = 0;
                    k--;
                }
                if (k < 0) break;
            }
            log($"[OPT] grid: evaluating {all.Count} combination(s)");
            return new List<PassResult>(evaluator.Evaluate(all));
        }

        private static List<PassResult> RunGenetic(List<Dimension> space, OptimizerOptions opts,
            IPassEvaluator evaluator, Action<string> log)
        {
            Random rng = new Random(opts.Seed);
            int dims = space.Count;
            Dictionary<string, PassResult> cache = new Dictionary<string, PassResult>();  // combo key -> result
            int passCounter = 0;

            int[] RandomGenome()
            {
                int[] g = new int[dims];
                for (int i = 0; i < dims; i++) g[i] = rng.Next(space[i].Values.Count);
                return g;
            }
            string KeyOf(int[] g) => string.Join("|", g);
            Dictionary<string, string> ComboOf(int[] g)
            {
                var c = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < dims; i++) c[space[i].Name] = space[i].Values[g[i]];
                return c;
            }

            // Evaluate a generation's not-yet-cached genomes in one batch.
            void Evaluate(List<int[]> genomes)
            {
                var todo = new List<PassInput>();
                var todoKeys = new List<string>();
                foreach (int[] g in genomes)
                {
                    string key = KeyOf(g);
                    if (cache.ContainsKey(key) || todoKeys.Contains(key)) continue;
                    todoKeys.Add(key);
                    todo.Add(new PassInput { Pass = passCounter++, Parameters = ComboOf(g) });
                }
                if (todo.Count == 0) return;
                IReadOnlyList<PassResult> res = evaluator.Evaluate(todo);
                for (int i = 0; i < todo.Count; i++) cache[todoKeys[i]] = res[i];
            }
            double Score(int[] g) => cache.TryGetValue(KeyOf(g), out PassResult r) && !r.Crashed
                ? (r.Fitness ?? double.NegativeInfinity) : double.NegativeInfinity;

            int pop = Math.Max(2, opts.Population);
            List<int[]> population = new List<int[]>();
            HashSet<string> seen = new HashSet<string>();
            while (population.Count < pop)
            {
                int[] g = RandomGenome();
                if (seen.Add(KeyOf(g))) population.Add(g);
                if (seen.Count >= GridSize(space)) break;   // space smaller than population
            }
            Evaluate(population);

            double best = population.Count > 0 ? population.Max(Score) : double.NegativeInfinity;
            int stagnation = 0;
            for (int gen = 1; gen <= opts.MaxIterations; gen++)
            {
                population.Sort((a, b) => Score(b).CompareTo(Score(a)));
                int elite = Math.Max(1, pop / 5);
                List<int[]> next = new List<int[]>();
                for (int i = 0; i < elite && i < population.Count; i++) next.Add(population[i]);
                while (next.Count < pop)
                {
                    int[] p1 = Tournament(population, rng), p2 = Tournament(population, rng);
                    int[] child = new int[dims];
                    for (int i = 0; i < dims; i++) child[i] = (rng.NextDouble() < 0.5 ? p1 : p2)[i];
                    // mutation
                    for (int i = 0; i < dims; i++)
                        if (rng.NextDouble() < 0.15) child[i] = rng.Next(space[i].Values.Count);
                    next.Add(child);
                }
                population = next;
                Evaluate(population);
                double genBest = population.Max(Score);
                if (genBest > best + 1e-12) { best = genBest; stagnation = 0; }
                else stagnation++;
                log($"[OPT] genetic generation {gen}/{opts.MaxIterations}: best fitness {FmtD(best)} "
                    + $"(evaluated {cache.Count} unique)");
                if (stagnation >= opts.Stagnation)
                {
                    log($"[OPT] genetic: {stagnation} generations without improvement - stop");
                    break;
                }
            }
            // All uniquely evaluated passes, renumbered.
            List<PassResult> results = cache.Values.OrderBy(r => r.Pass).ToList();
            return results;
        }

        private static long GridSize(List<Dimension> space)
        {
            long n = 1;
            foreach (Dimension d in space) n *= d.Values.Count;
            return n;
        }

        private static int[] Tournament(List<int[]> pop, Random rng)
        {
            // pop is sorted best-first; pick the better of two random indices.
            int a = rng.Next(pop.Count), b = rng.Next(pop.Count);
            return pop[Math.Min(a, b)];
        }

        private static void WriteReport(string path, string optSpec, string method,
            List<Dimension> space, List<PassResult> results, long? expectedPasses)
        {
            WritePassesReport(path, optSpec, method, space.Select(d => d.Name).ToList(), results, expectedPasses);
        }

        // [WFO-EXPECTED-PASSES 30.10.2026] The number of grid combinations of an --opt spec (the product of the dimension
        // sizes): the pass count a complete grid optimization must deliver. WfoEngine's native --opt-engine checks the
        // native optimizer's result against it and writes it into the report as expectedPasses.
        internal static long GridCombinations(string optSpec)
        {
            long combos = 1;
            foreach (Dimension d in ParseSpace(optSpec)) combos *= d.Values.Count;
            return combos;
        }

        // [WFO-DYNAMIC 30.10.2026] One combination of the --opt space, every dimension drawn uniformly (the control group of the
        // dynamic walk-forward); the same seed gives the same combination.
        internal static Dictionary<string, string> RandomCombination(string optSpec, int seed)
        {
            Random rng = new Random(seed);
            Dictionary<string, string> combo = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Dimension d in ParseSpace(optSpec)) combo[d.Name] = d.Values[rng.Next(d.Values.Count)];
            return combo;
        }

        // [WFO-OPT-ENGINE 13.10.2026] The passes[] report writer, reused by WfoEngine's native --opt-engine: it builds
        // the same schema from passes the native optimizer produced (parameter names given directly, no Dimension space).
        // [WFO-EXPECTED-PASSES 30.10.2026] expectedPasses (the grid size; omitted for genetic, whose pass count is open)
        // lets --wfo-resume tell a complete report from the report of an optimization that was cut (WfoEngine.ReportComplete:
        // fewer passes than expected = incomplete = the window is run again). Measured 30.10.2026: a native optimize
        // cut by a system restart ended with exit 0 and 34 of 36 grid passes, the report carried only passCount = 34
        // and the resume skipped the window as complete.
        internal static void WritePassesReport(string path, string optSpec, string method,
            IReadOnlyList<string> paramNames, IReadOnlyList<PassResult> results, long? expectedPasses = null)
        {
            var passes = new List<Dictionary<string, object?>>();
            foreach (PassResult r in results)
            {
                var pass = new Dictionary<string, object?>
                {
                    ["pass"] = r.Pass,
                    ["crashed"] = r.Crashed,
                    ["fitness"] = r.Crashed ? null : r.Fitness,
                    ["netProfit"] = r.Crashed ? null : r.NetProfit,
                    ["totalTrades"] = r.Crashed ? null : (object?)r.TotalTrades,
                    ["tradeSlots"] = r.Crashed ? null : (object?)r.TradeSlots,
                };
                if (r.HasGoal && !r.Crashed)
                {
                    pass["evenness"] = JsonNumber(r.Evenness);
                    pass["calmar"] = JsonNumber(r.Calmar);
                    pass["winnersPerMonth"] = JsonNumber(r.WinnersPerMonth);
                    pass["goalFitness"] = JsonNumber(r.GoalFitness);
                }
                pass["parameters"] = r.Parameters.ToDictionary(kv => kv.Key, kv => kv.Value);
                passes.Add(pass);
            }
            var root = new Dictionary<string, object?>
            {
                ["command"] = "optimize",
                ["optimizer"] = method,
                ["opt"] = optSpec,
                ["parameters"] = paramNames.ToList(),
                ["passCount"] = results.Count,
                ["passes"] = passes,
            };
            if (expectedPasses.HasValue) root["expectedPasses"] = expectedPasses.Value;
            string json = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            File.WriteAllText(path + ".tmp", json, new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(path + ".tmp", path);
        }

        // JSON has no NaN: a value the host could not measure is written as null.
        private static object? JsonNumber(double v) => double.IsNaN(v) || double.IsInfinity(v) ? null : (object?)v;

        // The table shows the optimized parameters only; the report keeps the whole configuration.
        private static void PrintTable(List<PassResult> results, List<Dimension> space, int top, Action<string> log)
        {
            var ranked = results.Where(r => !r.Crashed)
                .OrderByDescending(r => r.Fitness ?? double.NegativeInfinity)
                .ThenByDescending(r => r.NetProfit ?? double.NegativeInfinity)
                .ToList();
            int n = top > 0 ? Math.Min(top, ranked.Count) : ranked.Count;
            log("[OPT] | rank | fitness | net | trades | parameters");
            for (int i = 0; i < n; i++)
            {
                PassResult r = ranked[i];
                // [TRADE-SLOTS] the trades column shows the trades when known (the count the minimum-trades rule takes)
                log($"[OPT] | {i + 1,4} | {FmtD(r.Fitness),9} | {FmtD(r.NetProfit),9} | {((r.TradeSlots ?? r.TotalTrades)?.ToString() ?? "-"),6} | "
                    + string.Join(" ", space.Select(d => d.Name + "=" + Lookup(r.Parameters, d.Name))));
            }
            int crashed = results.Count(r => r.Crashed);
            if (crashed > 0) log($"[OPT] {crashed} pass(es) crashed (kept in the report, ranked last)");
        }

        // A parameter value by name, case-insensitive (the host may report its platform's own spelling).
        private static string Lookup(IReadOnlyDictionary<string, string> parameters, string name)
        {
            foreach (KeyValuePair<string, string> kv in parameters)
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return kv.Value;
            return "-";
        }

        private static string FmtD(double? v)
            => v.HasValue && !double.IsNegativeInfinity(v.Value)
                ? v.Value.ToString("0.####", CultureInfo.InvariantCulture) : "-";
    }
}
