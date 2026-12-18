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
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace WfoCore
{
    /// <summary>
    /// The daily equity P&amp;L of one backtest report (periods cut Monday-Friday 17:00 New York) together with what it was
    /// built from and how exact it is. A host hands it to the engine for a report that carries no series of its own
    /// (<see cref="IWfoDailySeriesSource"/>).
    /// </summary>
    public sealed class WfoDailySeries
    {
        /// <summary>The periods in time order; null when no series could be built (<see cref="Note"/> says why).</summary>
        public List<WfoDailyPnl>? Periods;
        /// <summary>What the series was built from, e.g. "equity.points".</summary>
        public string Source = "";
        /// <summary>The daily cuts inside the run (the equity at each of them closes one period).</summary>
        public int Cuts;
        /// <summary>The cuts whose equity is an estimate (a position was open and the report gives only a range).</summary>
        public int EstimatedCuts;
        /// <summary>The widest estimate: the equity at a cut is at most this far (account currency) from the value taken.</summary>
        public double MaxHalfRange;
        /// <summary>The half ranges of all estimated cuts added up (their mean = SumHalfRange / EstimatedCuts).</summary>
        public double SumHalfRange;
        /// <summary>How the series was built, or why there is none.</summary>
        public string Note = "";
    }

    /// <summary>
    /// The daily equity P&amp;L of a backtest from cTrader's native report fields, for a report without
    /// tradeStatistics.equityRatios.periods.daily[]:
    ///   equity.points[]  one point per chart bar and one at the run's end: timestamp = the instant the period ended,
    ///                    balance = the balance then, minEquity / maxEquity = the range of the account equity over the
    ///                    period that ended there (the first point is the start: balance = min = max);
    ///   history.items[]  the closed trades with entryTime, closeTime and the balance after the close.
    /// The equity at a daily cut (Monday-Friday 17:00 New York, <see cref="EquityPeriodSeries"/>) is
    ///   - the balance, when no position is open at the cut - exact;
    ///   - otherwise the middle of the equity range of the period that holds the cut. The true value lies inside that
    ///     range, so it is at most half the range away (<see cref="WfoDailySeries.MaxHalfRange"/>).
    /// The run starts at the first point with main.startingCapital and ends at the last point with main.endingEquity.
    ///
    /// The engine thins the points out once a run has 50 000 of them (pairs are merged; a merged point keeps the earlier
    /// timestamp and the union of the ranges), so from 25 000 points on a point's range may reach past its timestamp: the
    /// range taken for a cut is then the union of the two points around it, and the run's end is the later of the last
    /// point and the last close.
    ///
    /// Measured against the exact series of reports that carry both (1 317 cuts of 12 test reports): the same periods in
    /// every report; 1 274 cuts without a position, each equal to the exact equity to the cent; 43 cuts with a position,
    /// the exact equity within the reported half range at every one (widest 5.17 at a daily P&amp;L standard deviation of
    /// 7.28); the per-period Sharpe ratio of the two series with a position at every cut 0.1196 instead of 0.1189 and
    /// 0.2570 instead of 0.2614.
    /// </summary>
    public static class EquityPointsSeries
    {
        /// <summary>From this many points on the engine may have merged points (it merges at 50 000, leaving 25 000).</summary>
        public const int PossiblyMergedFrom = 25000;

        /// <summary>The value of <see cref="WfoDailySeries.Source"/>.</summary>
        public const string SourceName = "equity.points";

        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>The daily series of the report at <paramref name="reportPath"/>. Never throws for a report it cannot
        /// use: Periods is null then and Note names the file's defect.</summary>
        public static WfoDailySeries FromReport(string reportPath)
        {
            WfoDailySeries s = new WfoDailySeries { Source = SourceName };
            try
            {
                Build(reportPath, s);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException || ex is InvalidDataException)
            {
                s.Periods = null;
                s.Cuts = 0;
                s.EstimatedCuts = 0;
                s.MaxHalfRange = 0.0;
                s.SumHalfRange = 0.0;
                s.Note = "no daily series from equity.points: " + ex.Message;
            }
            return s;
        }

        private static void Build(string reportPath, WfoDailySeries s)
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(reportPath));
            JsonElement root = doc.RootElement;
            JsonElement main = Obj(root, "main", "the report");
            double startEquity = Num(main, "startingCapital", "main");
            JsonElement equity = Obj(root, "equity", "the report");
            if (!equity.TryGetProperty("points", out JsonElement pts) || pts.ValueKind != JsonValueKind.Array || pts.GetArrayLength() < 2)
                throw new InvalidDataException("equity.points[] is missing or holds fewer than two points");
            int n = pts.GetArrayLength();
            DateTime[] t = new DateTime[n];
            double[] lo = new double[n], hi = new double[n];
            double lastBalance = startEquity;
            int i = 0;
            foreach (JsonElement p in pts.EnumerateArray())
            {
                string where = "equity.points[" + i.ToString(CultureInfo.InvariantCulture) + "]";
                if (p.ValueKind != JsonValueKind.Object) throw new InvalidDataException(where + " is no object");
                t[i] = Epoch.AddTicks((long)Math.Round(Num(p, "timestamp", where) * TimeSpan.TicksPerMillisecond));
                lo[i] = Num(p, "minEquity", where);
                hi[i] = Num(p, "maxEquity", where);
                lastBalance = Num(p, "balance", where);
                if (hi[i] < lo[i]) throw new InvalidDataException(where + ": maxEquity is below minEquity");
                if (i > 0 && t[i] < t[i - 1]) throw new InvalidDataException(where + ": the timestamp lies before the previous point's");
                i++;
            }
            double endEquity = Opt(main, "endingEquity") ?? Opt(main, "endingBalance") ?? lastBalance;

            // the closed trades: entry, close, balance after the close - in the order of their closes
            List<Trade> trades = new List<Trade>();
            bool haveTrades = false;
            if (root.TryGetProperty("history", out JsonElement history) && history.ValueKind == JsonValueKind.Object
                && history.TryGetProperty("items", out JsonElement items) && items.ValueKind == JsonValueKind.Array)
            {
                haveTrades = true;
                int k = 0;
                foreach (JsonElement it in items.EnumerateArray())
                {
                    string where = "history.items[" + k.ToString(CultureInfo.InvariantCulture) + "]";
                    if (it.ValueKind != JsonValueKind.Object) throw new InvalidDataException(where + " is no object");
                    trades.Add(new Trade
                    {
                        Entry = Epoch.AddTicks((long)Math.Round(Num(it, "entryTime", where) * TimeSpan.TicksPerMillisecond)),
                        Close = Epoch.AddTicks((long)Math.Round(Num(it, "closeTime", where) * TimeSpan.TicksPerMillisecond)),
                        BalanceAfter = Num(it, "balance", where),
                        Order = k,
                    });
                    k++;
                }
                trades.Sort((Trade a, Trade b) => a.Close != b.Close ? a.Close.CompareTo(b.Close) : a.Order.CompareTo(b.Order));
            }

            bool merged = n >= PossiblyMergedFrom;
            DateTime end = t[n - 1];
            if (merged && trades.Count > 0 && trades[trades.Count - 1].Close > end) end = trades[trades.Count - 1].Close;

            EquityPeriodSeries series = new EquityPeriodSeries();
            series.Sample(startEquity, t[0]);
            int at = 0;        // the first point at or after the cut
            int closed = 0;    // the trades closed before the cut
            double balance = startEquity;
            for (DateTime cut = EquityPeriodSeries.NextDailyCutUtc(t[0]); cut <= end; cut = EquityPeriodSeries.NextDailyCutUtc(cut))
            {
                while (at < n && t[at] < cut) at++;
                while (closed < trades.Count && trades[closed].Close < cut)
                {
                    balance = trades[closed].BalanceAfter;
                    closed++;
                }
                bool open = false;
                for (int j = closed; j < trades.Count && !open; j++) open = trades[j].Entry < cut;   // closes at or after the cut
                double value;
                if (haveTrades && !open)
                {
                    value = balance;
                }
                else
                {
                    int k = Math.Min(at, n - 1);
                    double a = lo[k], b = hi[k];
                    if (merged && at < n && k > 0)
                    {
                        a = Math.Min(a, lo[k - 1]);
                        b = Math.Max(b, hi[k - 1]);
                    }
                    value = (a + b) / 2.0;
                    double half = (b - a) / 2.0;
                    if (half > 0.0)
                    {
                        s.EstimatedCuts++;
                        s.SumHalfRange += half;
                        if (half > s.MaxHalfRange) s.MaxHalfRange = half;
                    }
                }
                s.Cuts++;
                series.Sample(value, cut.AddTicks(-1));
            }
            series.Sample(endEquity, end);

            List<WfoDailyPnl> periods = new List<WfoDailyPnl>();
            foreach (EquityPeriodSeries.Period p in series.DailyPeriodList())
                periods.Add(new WfoDailyPnl { ToUtc = p.EndUtc, Pnl = p.Pnl, Open = p.Open });
            s.Periods = periods;
            s.Note = "the equity at a daily cut is the balance where no position is open (exact), else the middle of the equity range of the "
                + (merged ? "bars around the cut (the report's points may be merged: " + n.ToString(CultureInfo.InvariantCulture) + " points)" : "bar that holds the cut")
                + (haveTrades ? "" : "; the report has no history.items[], so every cut is taken from the ranges");
        }

        private sealed class Trade
        {
            public DateTime Entry, Close;
            public double BalanceAfter;
            public int Order;
        }

        private static JsonElement Obj(JsonElement parent, string name, string where)
        {
            if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out JsonElement e) || e.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(where + " has no object \"" + name + "\"");
            return e;
        }

        private static double Num(JsonElement parent, string name, string where)
        {
            if (!parent.TryGetProperty(name, out JsonElement e) || e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out double v)
                || double.IsNaN(v) || double.IsInfinity(v))
                throw new InvalidDataException(where + " has no finite number \"" + name + "\"");
            return v;
        }

        private static double? Opt(JsonElement parent, string name)
        {
            if (parent.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out double v)
                && !double.IsNaN(v) && !double.IsInfinity(v))
                return v;
            return null;
        }
    }
}
