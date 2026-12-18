// MIT License
//
// Copyright (c) 2026 Quantrosoft Pte. Ltd.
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
using System.Linq;

namespace WfoCore
{
    // [GOAL-CRITERION 21.10.2026] Quantrosoft's three goals of every strategy evaluation and optimization, folded into
    // the one number an optimizer ranks by (1. evenness of the balance curve - Pearson r against time, 2. Calmar on the
    // bot's own equity drawdown, 3. winning trades per calendar month).
    //
    // The formulas here (PearsonR, EvennessPearson, WinnersPerMonth, Calmar, GoalFitness, the four weights/scales and
    // the minimum trades of a window) are restated from the maintainers' reference implementation, which WfoCore
    // (net48;net6.0, no dependency of its own) cannot reference. They are kept identical to it: a change is made there
    // first and restated here unchanged.
    internal static class GoalFitnessMath
    {
        // Pearson correlation coefficient of two equally long series; NaN with fewer than 3 points or a flat series
        // (never 0: "could not measure" must stay distinguishable from "measured zero").
        public static double PearsonR(double[] x, double[] y)
        {
            int n = x.Length;
            if (n < 3 || y.Length != n)
                return double.NaN;
            double xm = x.Average(), ym = y.Average();
            double sxx = 0, syy = 0, sxy = 0;
            for (int k = 0; k < n; k++)
            {
                sxx += (x[k] - xm) * (x[k] - xm);
                syy += (y[k] - ym) * (y[k] - ym);
                sxy += (x[k] - xm) * (y[k] - ym);
            }
            if (sxx <= 0 || syy <= 0)
                return double.NaN;
            return sxy / Math.Sqrt(sxx * syy);
        }

        // Goal 1, evenness of the balance curve: the closed-trade balance (cumulative pnl at the exit times, in exit
        // order, anchored at balance 0 at the first entry) against time, as the larger of the linear Pearson r and
        // the Pearson r of ln(startBalance + balance) - an evenly COMPOUNDING curve is a straight line in the log and
        // must not be punished by the linear r. The log variant needs a start balance > 0 and every point above
        // -startBalance; a NaN start balance means the linear r only. NaN with fewer than 3 points (the anchor
        // counts), no elapsed time or a flat curve.
        // [EVEN-TIES 10.11.2026] ONE point per distinct exit time: the balance after every close at that time; within
        // one exit time the pnls are summed in (entry time, pnl) order. Before, trades closing at the same time entered
        // as several points at one t in input order (OrderBy is stable), so the same trades in another report order
        // gave another r (375 identical trades: -0.640610 vs -0.639532). Without shared exit times
        // nothing changes.
        public static double EvennessPearson(DateTime[] entryTimesUtc, DateTime[] exitTimesUtc, double[] pnls,
                                             double startBalance)
        {
            int n = pnls.Length;
            if (n == 0 || entryTimesUtc.Length != n || exitTimesUtc.Length != n)
                return double.NaN;
            long[] entryTicks = entryTimesUtc.Select(d => d.Ticks).ToArray();
            long[] exitTicks = exitTimesUtc.Select(d => d.Ticks).ToArray();
            var order = Enumerable.Range(0, n).OrderBy(i => exitTicks[i]).ThenBy(i => entryTicks[i])
                                  .ThenBy(i => pnls[i]).ToArray();
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Func<long, double> days = ticks => (new DateTime(ticks, DateTimeKind.Utc) - epoch).TotalSeconds / 86400.0;
            var t = new List<double>(n + 1) { days(entryTicks.Min()) };
            var bal = new List<double>(n + 1) { 0.0 };
            double cum = 0;
            for (int k = 0; k < n; k++)
            {
                cum += pnls[order[k]];
                if (k == n - 1 || exitTicks[order[k + 1]] != exitTicks[order[k]])
                {
                    t.Add(days(exitTicks[order[k]]));
                    bal.Add(cum);
                }
            }
            if (t[t.Count - 1] - t[0] <= 0)
                return double.NaN;
            double[] ta = t.ToArray(), ba = bal.ToArray();
            double linear = PearsonR(ta, ba);
            double log = double.NaN;
            if (!double.IsNaN(startBalance) && startBalance > 0 && ba.All(b => startBalance + b > 0))
                log = PearsonR(ta, ba.Select(b => Math.Log(startBalance + b)).ToArray());
            if (double.IsNaN(linear))
                return log;
            return double.IsNaN(log) ? linear : Math.Max(linear, log);
        }

        // Goal 3: trades with pnl > 0 per calendar month, months = days / (365.25 / 12) with days = first entry to
        // last exit (days <= 0 count as 1, as the other time metrics do).
        public static double WinnersPerMonth(DateTime[] entryTimesUtc, DateTime[] exitTimesUtc, double[] pnls)
        {
            int n = pnls.Length;
            if (n == 0)
                return 0.0;
            if (entryTimesUtc.Length != n || exitTimesUtc.Length != n)
                return double.NaN;
            double days = (exitTimesUtc.Max() - entryTimesUtc.Min()).TotalDays;
            if (days <= 0) days = 1.0;
            return pnls.Count(p => p > 0) / (days / (365.25 / 12.0));
        }

        // [TRADE-SLOTS 21.11.2026] The closed positions of a run joined into its trades: the positions with the same symbol,
        // direction, label, entry time and close time are ONE trade (one slot). A broker caps the volume per order, so one
        // decision of a strategy can open several positions that live and close together (measured on a strategy with such a
        // cap: up to 64 positions per decision); counted one by one they passed the window's minimum trades and counted every
        // winning position as a winner (one in-sample pass: 64 positions of one decision, 273.94 "winners per month").
        // Every count of trades (MinTrades, WinnersPerMonth, EvennessPearson) takes the slots; the positions stay the basis
        // of balance and equity.
        // Restated from the reference implementation (class comment), unchanged but for the result type (WfoTradeSlots).
        // The times are DateTime.Ticks (UTC); a label of null counts
        // as empty; the slots are numbered in the order their first position comes; a slot's pnl is the sum of its positions'
        // pnls in input order. Arrays of different lengths throw.
        public static WfoTradeSlots TradeSlots(string[] symbols, string[] directions, string[] labels, long[] entryTicksUtc,
                                               long[] exitTicksUtc, double[] pnls)
        {
            int n = pnls.Length;
            if (symbols.Length != n || directions.Length != n || labels.Length != n || entryTicksUtc.Length != n
                || exitTicksUtc.Length != n)
                throw new ArgumentException(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "[TRADE-SLOTS] arrays of different lengths: symbols {0}, directions {1}, labels {2}, entries {3}, exits {4}, "
                    + "pnls {5}", symbols.Length, directions.Length, labels.Length, entryTicksUtc.Length, exitTicksUtc.Length, n));
            var slotOf = new int[n];
            var index = new Dictionary<(string, string, string, long, long), int>();
            var entries = new List<long>();
            var exits = new List<long>();
            var sums = new List<double>();
            for (int k = 0; k < n; k++)
            {
                if (symbols[k] == null || directions[k] == null)
                    throw new ArgumentException(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "[TRADE-SLOTS] position {0} has no symbol or no direction", k));
                var key = (symbols[k], directions[k], labels[k] ?? "", entryTicksUtc[k], exitTicksUtc[k]);
                if (!index.TryGetValue(key, out int s))
                {
                    s = sums.Count;
                    index.Add(key, s);
                    entries.Add(entryTicksUtc[k]);
                    exits.Add(exitTicksUtc[k]);
                    sums.Add(0.0);
                }
                sums[s] += pnls[k];
                slotOf[k] = s;
            }
            return new WfoTradeSlots(slotOf, entries.ToArray(), exits.ToArray(), sums.ToArray());
        }

        // [TRADE-SLOTS] WfoTradeSlots.EntryTicksUtc / ExitTicksUtc as DateTime (UTC), the form WinnersPerMonth and
        // EvennessPearson take.
        public static DateTime[] SlotTimesUtc(long[] ticksUtc)
        {
            return ticksUtc.Select(t => new DateTime(t, DateTimeKind.Utc)).ToArray();
        }

        // Weights and scales of GoalFitness (restated unchanged from the reference implementation).
        public const double GoalCalmarWeight = 0.05;
        public const double GoalCalmarScale = 3.0;
        public const double GoalWinnersWeight = 0.02;
        public const double GoalWinnersScale = 5.0;

        // [MIN-TRADES 09.11.2026] Minimum trades of a window: a parameter set with fewer than 1 closed trade per month of
        // the evaluated window gets no fitness in an optimization or walk-forward - it stays unranked (fitness null).
        // Month = the window's Monday-Friday trading days / (260.89 / 12), the year of Calmar, Sharpe and Sortino.
        // MinTradesPerMonth / WindowMonths / MinTrades / HasMinTrades are restated unchanged from the reference
        // implementation, for the reason given in the class comment.
        public const double MinTradesPerMonth = 1.0;

        // The months of a window of tradingDays Monday-Friday trading days; 0 for no trading day.
        public static double WindowMonths(int tradingDays)
        {
            return tradingDays <= 0 ? 0.0 : tradingDays / (TradingDaysPerYear / 12.0);
        }

        // The fewest closed trades a set needs in the window to get a fitness: MinTradesPerMonth per whole month of the
        // window (WindowMonths rounded half up), at least 1 - a 24-month window of 522 trading days (24.01 months of 21.74
        // trading days) needs 24 trades.
        public static int MinTrades(int tradingDays)
        {
            return Math.Max(1, (int)Math.Floor(MinTradesPerMonth * WindowMonths(tradingDays) + 0.5));
        }

        public static bool HasMinTrades(int trades, int tradingDays)
        {
            return trades >= MinTrades(tradingDays);
        }

        // The one number an optimizer ranks by: evenness r (-1..1) + 0.05 x (1 - e^(-calmar / 3)) + 0.02 x
        // (1 - e^(-winners per month / 5)). For Calmar >= 0 the bonuses together never exceed 0.07, so the evenness
        // decides whenever two candidates differ by more than 0.07 in r; a negative Calmar is an unbounded penalty.
        // NaN when the evenness or the Calmar is NaN (fewer than 2 trades, no measured equity drawdown), and
        // [MIN-TRADES] when the set has fewer than MinTrades(tradingDays) closed trades in its window.
        public static double GoalFitness(double evenness, double calmar, double winnersPerMonth, int trades, int tradingDays)
        {
            if (!HasMinTrades(trades, tradingDays))
                return double.NaN;
            if (double.IsNaN(evenness) || double.IsNaN(calmar) || double.IsNaN(winnersPerMonth))
                return double.NaN;
            return evenness
                + GoalCalmarWeight * (1.0 - Math.Exp(-calmar / GoalCalmarScale))
                + GoalWinnersWeight * (1.0 - Math.Exp(-winnersPerMonth / GoalWinnersScale));
        }

        // Trading days per year: Monday to Friday of the calendar year, 365.25 x 5 / 7 = 260.89 - the one year of Calmar, Sharpe
        // and Sortino (the reference implementation's value, unchanged).
        public const double TradingDaysPerYear = 365.25 * 5.0 / 7.0;

        // THE Calmar ratio of the fitness system over the measured equity drawdown in account currency on the start balance
        // (the largest fall of the equity, open positions included). [MTM-RATIOS 09.11.2026] This is the reference
        // implementation's Calmar, unchanged: the ratios are computed the one way it computes them, no second formula; a
        // CALL is not possible here (see the class comment).
        // net / (tradingDays / 260.89) / drawdown, tradingDays = the Monday-Friday trading days of the test period
        // (TradingDays below); NaN (not measured) -> NaN; drawdown 0 or below, or no trading day -> 0. An int, so a caller that
        // still passes calendar days (a double) does not compile. Until 09.11.2026 ~10:00: net / (calendar days / 365.25);
        // before that net / (days / 365), days <= 0 counted as 1.
        public static double Calmar(double netProfit, int tradingDays, double maxEquityDrawdown)
        {
            if (double.IsNaN(maxEquityDrawdown))
                return double.NaN;
            if (tradingDays <= 0 || !(maxEquityDrawdown > 0))
                return 0;
            return netProfit / (tradingDays / TradingDaysPerYear) / maxEquityDrawdown;
        }

        // The trading days of a window [fromUtc, toUtc]: the daily cuts (Monday-Friday 17:00 New York) in (fromUtc, toUtc], plus
        // one for the open period after the last cut when it holds trading time - the daily periods of the equity series
        // (EquityPeriodSeries.cs, TradingDays and the New York helpers below it),
        // restated unchanged for the reason given at Calmar; New York time from the US daylight-saving rule (2007 on: second
        // Sunday of March to first Sunday of November; before: first Sunday of April to last Sunday of October).
        public static int TradingDays(DateTime fromUtc, DateTime toUtc)
        {
            if (toUtc <= fromUtc)
                return 0;
            int n = CutsIn(fromUtc, toUtc, out DateTime open);
            return n + (TradingTimeBetween(open, toUtc) ? 1 : 0);
        }

        // The daily cuts in (fromUtc, toUtc]; lastOpenUtc = the start of the open period after the last of them.
        private static int CutsIn(DateTime fromUtc, DateTime toUtc, out DateTime lastOpenUtc)
        {
            int n = 0;
            lastOpenUtc = fromUtc;
            for (DateTime c = NextDailyCutUtc(fromUtc); c <= toUtc; c = NextDailyCutUtc(c))
            {
                n++;
                lastOpenUtc = c;
            }
            return n;
        }

        // [CALMAR-DAYS] The trading days of a window of two instants for Calmar, winners per month and minimum trades: the
        // daily cuts in (fromUtc, toUtc], plus the open period after the last cut only when its session ends on or before
        // the New York date of the window's end (the end read as exclusive) - the evening session a window ending after
        // 17:00 New York has only begun is no trading day of it. EquityPeriodSeries.CalmarTradingDays, restated
        // unchanged; for a window of whole days it equals TradingDaysOfDays below.
        public static int CalmarTradingDays(DateTime fromUtc, DateTime toUtc)
        {
            if (toUtc <= fromUtc)
                return 0;
            int n = CutsIn(fromUtc, toUtc, out DateTime open);
            if (TradingTimeBetween(open, toUtc) && ToNewYork(NextDailyCutUtc(open)).Date <= ToNewYork(toUtc.AddTicks(-1)).Date)
                n++;
            return n;
        }

        // The trading days of a window of whole days, both inclusive (WfoEngine's --start/--end days): the Monday-Friday dates
        // in [firstDay, lastDay] - EquityPeriodSeries.TradingDaysOfDays, restated unchanged. Not TradingDays of
        // [firstDay 00:00, lastDay + 1 00:00] UTC: that end lies in the next trading day's evening session and would count one
        // day too many for a window ending Monday-Thursday.
        public static int TradingDaysOfDays(DateTime firstDay, DateTime lastDay)
        {
            DateTime a = firstDay.Date, b = lastDay.Date;
            if (b < a)
                return 0;
            int days = (int)(b - a).TotalDays + 1;
            int n = days / 7 * 5;
            DateTime d = a.AddDays(days / 7 * 7);
            for (; d <= b; d = d.AddDays(1))
                if (d.DayOfWeek != DayOfWeek.Saturday && d.DayOfWeek != DayOfWeek.Sunday)
                    n++;
            return n;
        }

        private static DateTime NthSunday(int year, int month, int n)
        {
            var d = new DateTime(year, month, 1);
            int add = ((int)DayOfWeek.Sunday - (int)d.DayOfWeek + 7) % 7;
            return d.AddDays(add + 7 * (n - 1));
        }

        private static DateTime LastSunday(int year, int month)
        {
            var d = new DateTime(year, month, DateTime.DaysInMonth(year, month));
            return d.AddDays(-(((int)d.DayOfWeek - (int)DayOfWeek.Sunday + 7) % 7));
        }

        private static void DstSundays(int year, out DateTime startSunday, out DateTime endSunday)
        {
            if (year >= 2007)
            {
                startSunday = NthSunday(year, 3, 2);
                endSunday = NthSunday(year, 11, 1);
            }
            else
            {
                startSunday = NthSunday(year, 4, 1);
                endSunday = LastSunday(year, 10);
            }
        }

        private static int NewYorkOffsetHours(DateTime utc)
        {
            DstSundays(utc.Year, out DateTime s, out DateTime e);
            DateTime startUtc = s.AddHours(7);   // 02:00 EST
            DateTime endUtc = e.AddHours(6);     // 02:00 EDT
            return utc >= startUtc && utc < endUtc ? -4 : -5;
        }

        private static DateTime NewYork1700Utc(DateTime localDate)
        {
            DstSundays(localDate.Year, out DateTime s, out DateTime e);
            bool dst = localDate.Date >= s && localDate.Date < e;
            return localDate.Date.AddHours(17 + (dst ? 4 : 5));
        }

        private static DateTime ToNewYork(DateTime utc) => utc.AddHours(NewYorkOffsetHours(utc));

        private static DateTime NextDailyCutUtc(DateTime utc)
        {
            DateTime d = ToNewYork(utc).Date;
            for (int k = 0; k < 10; k++, d = d.AddDays(1))
            {
                if (d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday)
                    continue;
                DateTime cut = NewYork1700Utc(d);
                if (cut > utc)
                    return cut;
            }
            throw new InvalidOperationException("no daily cut found after " + utc.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
        }

        private static bool TradingRightAfter(DateTime utc)
        {
            DateTime l = ToNewYork(utc);
            double h = l.TimeOfDay.TotalHours;
            switch (l.DayOfWeek)
            {
                case DayOfWeek.Saturday: return false;
                case DayOfWeek.Friday: return h < 17.0;
                case DayOfWeek.Sunday: return h >= 17.0;
                default: return true;
            }
        }

        private static DateTime NextSundayOpenUtc(DateTime utc)
        {
            DateTime d = ToNewYork(utc).Date;
            d = d.AddDays(((int)DayOfWeek.Sunday - (int)d.DayOfWeek + 7) % 7);
            DateTime open = NewYork1700Utc(d);
            return open > utc ? open : NewYork1700Utc(d.AddDays(7));
        }

        private static bool TradingTimeBetween(DateTime a, DateTime b)
        {
            if (b <= a)
                return false;
            return TradingRightAfter(a) || NextSundayOpenUtc(a) < b;
        }
    }

    // [TRADE-SLOTS 21.11.2026] The result of GoalFitnessMath.TradeSlots:
    // per input position its slot, per slot its entry and exit time (DateTime.Ticks, UTC) and its summed pnl. Count = the trades.
    internal sealed class WfoTradeSlots
    {
        public WfoTradeSlots(int[] slotOfPosition, long[] entryTicksUtc, long[] exitTicksUtc, double[] pnls)
        {
            SlotOfPosition = slotOfPosition;
            EntryTicksUtc = entryTicksUtc;
            ExitTicksUtc = exitTicksUtc;
            Pnls = pnls;
        }

        public int[] SlotOfPosition { get; }
        public long[] EntryTicksUtc { get; }
        public long[] ExitTicksUtc { get; }
        public double[] Pnls { get; }
        public int Count => Pnls.Length;
    }
}
