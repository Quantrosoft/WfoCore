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

namespace WfoCore
{
    /// <summary>
    /// The period P&amp;L of an account's equity. Equity samples arrive one after another in time order and are cut into daily
    /// periods at Monday-Friday 17:00 New York (the end of the forex day; New York time from the US daylight-saving rule, no
    /// time zone data needed) and into an intraday grid inside the trading week (Sunday 17:00 - Friday 17:00 New York). A
    /// Sharpe or Sortino ratio is computed from such a series; <see cref="DailyPeriodList"/> gives every period with the cut
    /// that ends it, so that the series of consecutive runs (the test windows of a walk-forward) can be joined.
    ///
    /// GENERATED FILE - do not edit by hand: the code is taken unchanged from the maintainers' reference implementation
    /// (see GoalFitnessMath.cs), which WfoCore (net48;net6.0, no dependency of its own) cannot reference; only the
    /// namespace and the class name differ.
    /// </summary>
    public sealed class EquityPeriodSeries
    {
        /// <summary>Monday to Friday of the calendar year: 365.25 x 5 / 7 = 260.89.</summary>
        public const double TradingDaysPerYear = 365.25 * 5.0 / 7.0;
        /// <summary>Default grid of the intraday series in minutes.</summary>
        public const int DefaultIntradayMinutes = 60;

        private readonly List<double> _daily = new List<double>();
        private readonly List<double> _intraday = new List<double>();
        private double _last = double.NaN;
        private double _dayBase;
        private double _gridBase;
        private DateTime _lastUtc;
        private DateTime _nextCutUtc;
        private DateTime _nextGridUtc;
        private DateTime _dayOpenFromUtc;
        private DateTime _gridOpenFromUtc;

        /// <summary>The intraday grid has to divide 60 minutes (it must meet the 17:00 New York cut).</summary>
        public EquityPeriodSeries(int intradayMinutes = DefaultIntradayMinutes)
        {
            if (intradayMinutes <= 0 || 60 % intradayMinutes != 0)
                throw new ArgumentOutOfRangeException(nameof(intradayMinutes), intradayMinutes,
                    "the intraday grid must be a divisor of 60 minutes (it has to meet the 17:00 New York cut)");
            IntradayMinutes = intradayMinutes;
        }

        /// <summary>Grid of the intraday series in minutes.</summary>
        public int IntradayMinutes { get; }
        /// <summary>Intraday intervals per year in trading time: <see cref="TradingDaysPerYear"/> x 1440 / minutes.</summary>
        public double IntervalsPerYear => TradingDaysPerYear * 1440.0 / IntradayMinutes;
        /// <summary>The intraday intervals of one trading day (the autocorrelation lags of Lo's correction).</summary>
        public int LoLags => 1440 / IntradayMinutes;
        /// <summary>Samples received with a valid time (a late one included, see <see cref="LateSamples"/>).</summary>
        public long Samples { get; private set; }
        /// <summary>Samples whose time lay outside 1987-2099 - not used.</summary>
        public long InvalidTimeSamples { get; private set; }
        /// <summary>Time of the first used sample.</summary>
        public DateTime FirstUtc { get; private set; }
        /// <summary>Time of the last used sample.</summary>
        public DateTime LastUtc => _lastUtc;
        /// <summary>Equity of the first used sample (NaN before it).</summary>
        public double FirstEquity { get; private set; } = double.NaN;
        /// <summary>Equity of the last used sample (NaN before it).</summary>
        public double LastEquity => _last;

        /// <summary>Samples whose time lay before the last sample's: counted in <see cref="Samples"/>, their value not taken
        /// (see <see cref="Sample"/>).</summary>
        public long LateSamples { get; private set; }

        /// <summary>One equity sample at its time (UTC). NaN / infinite equities are ignored. A period closes with the last
        /// sample strictly before its cut. A sample at the last sample's time replaces it (the later delivery of the same
        /// instant); a sample whose time lies BEFORE the last sample's is counted but does not move the series - a stream can
        /// deliver a quote after a later fill, and every cut has to take the equity of the latest sample by time.</summary>
        public void Sample(double equity, DateTime utc)
        {
            if (double.IsNaN(equity) || double.IsInfinity(equity))
                return;
            if (utc.Year < 1987 || utc.Year > 2099)
            {
                InvalidTimeSamples++;
                return;
            }
            if (Samples > 0 && utc < _lastUtc)
            {
                Samples++;
                LateSamples++;
                return;
            }
            if (Samples == 0)
            {
                FirstUtc = utc;
                FirstEquity = equity;
                _dayBase = equity;
                _gridBase = equity;
                _dayOpenFromUtc = utc;
                _gridOpenFromUtc = utc;
                _nextCutUtc = NextDailyCutUtc(utc);
                _nextGridUtc = NextGridUtc(utc, IntradayMinutes);
            }
            else
            {
                while (utc >= _nextCutUtc)
                {
                    _daily.Add(_last - _dayBase);
                    _dayBase = _last;
                    _dayOpenFromUtc = _nextCutUtc;
                    _nextCutUtc = NextDailyCutUtc(_nextCutUtc);
                }
                while (utc >= _nextGridUtc)
                {
                    _intraday.Add(_last - _gridBase);
                    _gridBase = _last;
                    _gridOpenFromUtc = _nextGridUtc;
                    _nextGridUtc = NextGridUtc(_nextGridUtc, IntradayMinutes);
                }
            }
            Samples++;
            _last = equity;
            _lastUtc = utc;
        }

        /// <summary>The number of daily periods (= DailyPnl().Count): the Monday-Friday trading days of the sampled span.</summary>
        public int DailyPeriods => _daily.Count + (Samples > 0 && TradingTimeBetween(_dayOpenFromUtc, _lastUtc) ? 1 : 0);

        /// <summary>The trading days of a window [fromUtc, toUtc] counted as this series counts them for samples at both ends: the
        /// daily cuts in (fromUtc, toUtc], plus one for the open period after the last cut when it holds trading time.</summary>
        public static int TradingDays(DateTime fromUtc, DateTime toUtc)
        {
            if (toUtc <= fromUtc)
                return 0;
            int n = CutsIn(fromUtc, toUtc, out DateTime open);
            return n + (TradingTimeBetween(open, toUtc) ? 1 : 0);
        }

        /// <summary>The daily cuts (Monday-Friday 17:00 New York) in (fromUtc, toUtc]; <paramref name="lastOpenUtc"/> = the start of
        /// the open period after the last of them (<paramref name="fromUtc"/> when there is none).</summary>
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

        /// <summary>The trading days of a window [fromUtc, toUtc] for a Calmar ratio: the daily cuts in (fromUtc, toUtc], plus the
        /// open period after the last cut only when its session ends on or before the New York date of the window's end (the end
        /// read as exclusive). A window that ends after a 17:00 New York cut does not count the next date's session it has only
        /// begun; for a window of whole days the result equals <see cref="TradingDaysOfDays"/>. Windows that meet on a cut add
        /// up to the window they make together.</summary>
        public static int CalmarTradingDays(DateTime fromUtc, DateTime toUtc)
        {
            if (toUtc <= fromUtc)
                return 0;
            int n = CutsIn(fromUtc, toUtc, out DateTime open);
            if (TradingTimeBetween(open, toUtc) && ToNewYork(NextDailyCutUtc(open)).Date <= ToNewYork(toUtc.AddTicks(-1)).Date)
                n++;
            return n;
        }

        /// <summary>The trading days of a window of whole days, both inclusive (a start / end date): the Monday-Friday dates in
        /// [firstDay, lastDay] (a holiday counts as a day, as in the daily series). Not <see cref="TradingDays"/> of [firstDay
        /// 00:00, lastDay + 1 00:00] UTC: that end lies in the next trading day's evening session, whose open period would count
        /// one day too many for a window ending Monday-Thursday.</summary>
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

        /// <summary>The daily P&amp;L in order: the closed days and, when it holds trading time, the open day after the last cut.</summary>
        public List<double> DailyPnl()
        {
            var r = new List<double>(_daily);
            if (Samples > 0 && TradingTimeBetween(_dayOpenFromUtc, _lastUtc))
                r.Add(_last - _dayBase);
            return r;
        }

        /// <summary>The equity at the daily cuts: <see cref="FirstEquity"/>, then the equity at the end of every period of
        /// <see cref="DailyPnl"/> (the open period ends at the last sample). Empty before the first sample.</summary>
        public List<double> DailyEquity()
        {
            var r = new List<double>();
            if (Samples == 0)
                return r;
            double e = FirstEquity;
            r.Add(e);
            foreach (double pnl in DailyPnl())
            {
                e += pnl;
                r.Add(e);
            }
            return r;
        }

        /// <summary>The intraday P&amp;L in order: the closed intervals and, when it holds trading time, the open one.</summary>
        public List<double> IntradayPnl()
        {
            var r = new List<double>(_intraday);
            if (Samples > 0 && TradingTimeBetween(_gridOpenFromUtc, _lastUtc))
                r.Add(_last - _gridBase);
            return r;
        }

        /// <summary>One period of <see cref="DailyPnl"/> / <see cref="IntradayPnl"/> with the cut that ends it.</summary>
        public readonly struct Period
        {
            public Period(DateTime endUtc, double pnl, bool open)
            {
                EndUtc = endUtc;
                Pnl = pnl;
                Open = open;
            }

            /// <summary>The cut that closes the period (daily: Monday-Friday 17:00 New York; intraday: the grid point). The open
            /// period after the last cut carries the cut it would close at.</summary>
            public DateTime EndUtc { get; }
            /// <summary>The equity at the period's end minus the equity at its start.</summary>
            public double Pnl { get; }
            /// <summary>True for the open period after the last cut: its P&amp;L runs to <see cref="LastUtc"/>, not to EndUtc.</summary>
            public bool Open { get; }
        }

        /// <summary><see cref="DailyPnl"/> element for element with each period's end cut. A period starts at the end of the one
        /// before it, the first at <see cref="FirstUtc"/>. Joining two runs: the last period of the earlier and the first of the
        /// later with the same <see cref="Period.EndUtc"/> are one period, their P&amp;L adds up.</summary>
        public List<Period> DailyPeriodList() => PeriodList(_daily, _dayBase, _dayOpenFromUtc, NextDailyCutUtc);

        /// <summary><see cref="IntradayPnl"/> element for element with each interval's end grid point.</summary>
        public List<Period> IntradayPeriodList() => PeriodList(_intraday, _gridBase, _gridOpenFromUtc, t => NextGridUtc(t, IntradayMinutes));

        private List<Period> PeriodList(List<double> closed, double openBase, DateTime openFromUtc, Func<DateTime, DateTime> nextCut)
        {
            var r = new List<Period>(closed.Count + 1);
            if (Samples == 0)
                return r;
            DateTime from = FirstUtc;
            foreach (double pnl in closed)
            {
                DateTime end = nextCut(from);
                r.Add(new Period(end, pnl, false));
                from = end;
            }
            if (from != openFromUtc)
                throw new InvalidOperationException("the period cuts computed from the first sample (" + FirstUtc.ToString("o", CultureInfo.InvariantCulture)
                    + ") end at " + from.ToString("o", CultureInfo.InvariantCulture) + ", the series stands at "
                    + openFromUtc.ToString("o", CultureInfo.InvariantCulture));
            if (TradingTimeBetween(openFromUtc, _lastUtc))
                r.Add(new Period(nextCut(openFromUtc), _last - openBase, true));
            return r;
        }

        // ---- New York time from the US daylight-saving rule (no time zone data) ----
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

        /// <summary>The Sundays (dates) on which New York daylight saving time starts and ends in <paramref name="year"/>.</summary>
        public static void DstSundays(int year, out DateTime startSunday, out DateTime endSunday)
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

        /// <summary>New York's offset to UTC in hours (-4 or -5) at the UTC instant <paramref name="utc"/> (the switch at 02:00 local).</summary>
        public static int NewYorkOffsetHours(DateTime utc)
        {
            DstSundays(utc.Year, out DateTime s, out DateTime e);
            DateTime startUtc = s.AddHours(7);   // 02:00 EST
            DateTime endUtc = e.AddHours(6);     // 02:00 EDT
            return utc >= startUtc && utc < endUtc ? -4 : -5;
        }

        /// <summary>17:00 New York of the local date <paramref name="localDate"/> as a UTC instant.</summary>
        public static DateTime NewYork1700Utc(DateTime localDate)
        {
            DstSundays(localDate.Year, out DateTime s, out DateTime e);
            bool dst = localDate.Date >= s && localDate.Date < e;
            return localDate.Date.AddHours(17 + (dst ? 4 : 5));
        }

        private static DateTime ToNewYork(DateTime utc) => utc.AddHours(NewYorkOffsetHours(utc));

        /// <summary>The first daily cut (Monday-Friday 17:00 New York) strictly after <paramref name="utc"/>.</summary>
        public static DateTime NextDailyCutUtc(DateTime utc)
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
            throw new InvalidOperationException("no daily cut found after " + utc.ToString("o", CultureInfo.InvariantCulture));
        }

        /// <summary>The first 17:00 New York strictly after <paramref name="utc"/>, on ANY day of the week (the end of a daily bar
        /// that opens at 17:00 New York; no weekend is skipped as in <see cref="NextDailyCutUtc"/>).</summary>
        public static DateTime NextNewYork1700Utc(DateTime utc)
        {
            DateTime d = ToNewYork(utc).Date;
            DateTime cut = NewYork1700Utc(d);
            return cut > utc ? cut : NewYork1700Utc(d.AddDays(1));
        }

        /// <summary>True when the market is in trading time right after <paramref name="utc"/>: New York local time in
        /// [Sunday 17:00, Friday 17:00).</summary>
        public static bool TradingRightAfter(DateTime utc)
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

        /// <summary>The next Sunday 17:00 New York at or after the New York local date of <paramref name="utc"/>, as UTC.</summary>
        private static DateTime NextSundayOpenUtc(DateTime utc)
        {
            DateTime d = ToNewYork(utc).Date;
            d = d.AddDays(((int)DayOfWeek.Sunday - (int)d.DayOfWeek + 7) % 7);
            DateTime open = NewYork1700Utc(d);
            return open > utc ? open : NewYork1700Utc(d.AddDays(7));
        }

        /// <summary>True when trading time lies in (a, b].</summary>
        public static bool TradingTimeBetween(DateTime a, DateTime b)
        {
            if (b <= a)
                return false;
            return TradingRightAfter(a) || NextSundayOpenUtc(a) < b;
        }

        /// <summary>The first grid point strictly after <paramref name="utc"/>: a multiple of <paramref name="minutes"/> since
        /// 0001-01-01 UTC (a divisor of 60, so on whole New York hours too) in (Sunday 17:00, Friday 17:00] New York.</summary>
        public static DateTime NextGridUtc(DateTime utc, int minutes)
        {
            long step = minutes * TimeSpan.TicksPerMinute;
            var t = new DateTime((utc.Ticks / step + 1) * step);
            for (int k = 0; k < 3; k++)
            {
                DateTime l = ToNewYork(t);
                double h = l.TimeOfDay.TotalHours;
                bool closed = l.DayOfWeek == DayOfWeek.Saturday || (l.DayOfWeek == DayOfWeek.Friday && h > 17.0)
                    || (l.DayOfWeek == DayOfWeek.Sunday && h <= 17.0);
                if (!closed)
                    return t;
                DateTime d = l.Date.AddDays(((int)DayOfWeek.Sunday - (int)l.DayOfWeek + 7) % 7);
                t = NewYork1700Utc(d).AddTicks(step);
            }
            throw new InvalidOperationException("no grid point found after " + utc.ToString("o", CultureInfo.InvariantCulture));
        }
    }
}
