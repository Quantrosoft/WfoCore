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
using System.IO;
using System.Linq;
using System.Text.Json;

namespace WfoCore
{
    // The metrics a host optimizer reads back from a backtest report in the shared
    // contract schema (the same WfoEngine.ReadBacktest consumes). Lives in WfoCore so
    // a net48 host needs no System.Text.Json reference of its own.
    // The equity fields follow the shared report schema ("equity" block): they are the
    // host's OWN tick-exact equity measurement, and null when the host measured none.
    public sealed class BacktestMetrics
    {
        public bool Missing;                          // report file absent or unreadable
        public double StartingCapital;
        public double EndingBalance;
        public double NetProfitClosed;                // endingBalance - startingCapital
        public int Trades;
        public double? ProfitFactor;
        public int WinningTrades;                     // tradeStatistics.winningTrades.all
        public int LosingTrades;                      // tradeStatistics.losingTrades.all
        public double? AverageTrade;                  // tradeStatistics.averageTrade.all
        public double? EquityDrawdownOnStart;         // account currency, on the start balance (the Calmar denominator)
        public double? EquityDrawdownOnStartPercent;  // the same in % of the start balance
        // [ENGINE-DRAWDOWN 12.11.2026] tradeStatistics.equityRatios.drawdownOnStart when the report carries it: the engine's
        // own equity drawdown on the start balance (every quote; in bar data each bar's low, high and close). When present it
        // is the EquityDrawdownOnStart above; a report without it keeps equity.equityDrawdownOnStart, and the caller may fall
        // back to the bot's print line.
        public double? EngineDrawdownOnStart;
        // [TRIAL-LEDGER 12.11.2026] tradeStatistics.equityRatios.sharpeDaily (the report's ANNUALIZED Sharpe of the daily
        // equity P&L - the engine's figure, not a per-period value) and the daily equity P&L series
        // (equityRatios.periods.daily[]) when the report carries them; null otherwise (DailyPnlError says why when the
        // series was there but malformed).
        public double? SharpeDailyAnnualized;
        public List<WfoDailyPnl>? DailyPnl;
        public string DailyPnlError = "";
        // [DAILY-SOURCE] set by the engine when the report carried no series and the host built one (IWfoDailySeriesSource):
        // the host's answer with its source and precision; DailyPnl then holds its periods. Null for a report with its own series.
        public WfoDailySeries? DailySeries;
        public double? MaxEquityDrawdown;             // largest fall in account currency (equity.maxEquityDrawdownAbsolute)
        public double? MaxEquityDrawdownPercent;      // largest fall in % of its high (equity.maxEquityDrawdownPercent, 0..100)
        public double? MaxBalanceDrawdown;            // largest balance fall in account currency
        public double? MaxBalanceDrawdownPercent;     // largest balance fall in % of its high (0..100)
        public string DrawdownSource = "";            // e.g. "tick-exact-equity" or "not measured: <why>"
        // [PASS-PARAMETERS 08.10.2026] parameters[] of the report: every parameter the run used,
        // as the host measured it on the strategy (name -> value as text, the way
        // WfoEngine.ReadBacktest reads the same list). Empty when the report carries none.
        public Dictionary<string, string> Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // [HISTORY 11.10.2026] history.items[] of the report (the shared report schema, "history"): the closed trades,
        // one entry per item in the report's order - entryTime / closeTime (milliseconds since 1970-01-01 UTC)
        // and net. HasHistory is true only when the report carries the list AND every item gave all three
        // values; otherwise the arrays are empty and HistoryError says what was missing (no list at all, or
        // which item). A host that ranks on the trade list (--criteria=goal) stops on it.
        public bool HasHistory;
        public string HistoryError = "";
        public DateTime[] TradeEntryUtc = Array.Empty<DateTime>();
        public DateTime[] TradeExitUtc = Array.Empty<DateTime>();
        public double[] TradeNet = Array.Empty<double>();
        // [TRADE-SLOTS 21.11.2026] the closed positions of history.items[] joined into trades (GoalFitnessMath.TradeSlots: the
        // positions with the same symbol, direction, label, entry and close time are one trade - a broker caps the volume per
        // order, so one decision can be several positions). TradeSlots is null when the list could not be read or an item has
        // no symbol / direction (SlotsError says which); the Slot* arrays hold the trades in the order their first position
        // comes. Every trade rule ([MIN-TRADES], winners per month, evenness) takes them; tradeStatistics.totalTrades (Trades)
        // stays the closing deals the report counts.
        public int? TradeSlots;
        public string SlotsError = "";
        public DateTime[] SlotEntryUtc = Array.Empty<DateTime>();
        public DateTime[] SlotExitUtc = Array.Empty<DateTime>();
        public double[] SlotNet = Array.Empty<double>();

        // [TRADE-SLOTS] The count of the trade rules: the trades when history.items[] gave them, else the closing deals
        // (a report without the list, e.g. a native optimizer's pass).
        public int RuleTrades => TradeSlots ?? Trades;
    }

    public static class BacktestReportReader
    {
        public static BacktestMetrics Read(string path)
        {
            var m = new BacktestMetrics();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                m.Missing = true;
                return m;
            }
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
                JsonElement root = doc.RootElement;
                JsonElement main = root.GetProperty("main");
                m.StartingCapital = NumOr(main, "startingCapital", 0);
                m.EndingBalance = NumOr(main, "endingBalance", m.StartingCapital);
                m.NetProfitClosed = m.EndingBalance - m.StartingCapital;
                if (root.TryGetProperty("tradeStatistics", out JsonElement stats))
                {
                    // Each statistic is an { all, long, short } object; the optimizer fitness uses the "all" value.
                    m.Trades = AllInt(stats, "totalTrades") ?? 0;
                    m.ProfitFactor = AllOf(stats, "profitFactor");
                    m.WinningTrades = AllInt(stats, "winningTrades") ?? 0;
                    m.LosingTrades = AllInt(stats, "losingTrades") ?? 0;
                    m.AverageTrade = AllOf(stats, "averageTrade");
                    // [ENGINE-DRAWDOWN 12.11.2026] tradeStatistics.equityRatios.drawdownOnStart: the engine's own equity
                    // drawdown on the start balance (a plain number, not an { all, long, short } object), sampled after every
                    // quote and, in bar data, at each bar's low, high and close. A bot's own watermark sees only the quotes
                    // its handlers run on (bar opens in bar data), so this value is never shallower than the bot's line.
                    if (stats.TryGetProperty("equityRatios", out JsonElement ratios) && ratios.ValueKind == JsonValueKind.Object)
                    {
                        m.EngineDrawdownOnStart = Nullable(ratios, "drawdownOnStart");
                        // [TRIAL-LEDGER 12.11.2026] the report's annualized Sharpe of the daily equity P&L and, when the engine
                        // was asked for it, the series itself (equityRatios.periods.daily[]: {toUtcMs, pnl[, open]}, a period runs
                        // to its cut; the open last one to the run's end). All or nothing: one malformed period leaves the list
                        // null and names it in DailyPnlError.
                        m.SharpeDailyAnnualized = Nullable(ratios, "sharpeDaily");
                        if (ratios.TryGetProperty("periods", out JsonElement periods) && periods.ValueKind == JsonValueKind.Object
                            && periods.TryGetProperty("daily", out JsonElement daily) && daily.ValueKind == JsonValueKind.Array)
                        {
                            var list = new List<WfoDailyPnl>();
                            int k = 0;
                            foreach (JsonElement d in daily.EnumerateArray())
                            {
                                k++;
                                double? to = d.ValueKind == JsonValueKind.Object ? Nullable(d, "toUtcMs") : null;
                                double? pnl = d.ValueKind == JsonValueKind.Object ? Nullable(d, "pnl") : null;
                                if (!to.HasValue || !pnl.HasValue)
                                {
                                    m.DailyPnlError = "equityRatios.periods.daily[] item " + k + " has no numeric " + (!to.HasValue ? "toUtcMs" : "pnl");
                                    list = null;
                                    break;
                                }
                                bool open = d.TryGetProperty("open", out JsonElement o) && o.ValueKind == JsonValueKind.True;
                                list.Add(new WfoDailyPnl { ToUtc = Epoch.AddMilliseconds(to.Value), Pnl = pnl.Value, Open = open });
                            }
                            m.DailyPnl = list;
                        }
                    }
                }
                if (root.TryGetProperty("equity", out JsonElement eq) && eq.ValueKind == JsonValueKind.Object)
                {
                    m.EquityDrawdownOnStart = Nullable(eq, "equityDrawdownOnStart");
                    m.EquityDrawdownOnStartPercent = Nullable(eq, "equityDrawdownOnStartPercent");
                    // The report key is "maxEquityDrawdownAbsolute" (the old "maxEquityDrawdown" never matched -> null);
                    // keep reading the old name too in case a different writer uses it.
                    m.MaxEquityDrawdown = Nullable(eq, "maxEquityDrawdownAbsolute") ?? Nullable(eq, "maxEquityDrawdown");
                    m.MaxEquityDrawdownPercent = Nullable(eq, "maxEquityDrawdownPercent");
                    m.MaxBalanceDrawdown = Nullable(eq, "maxBalanceDrawdownAbsolute") ?? Nullable(eq, "maxBalanceDrawdown");
                    m.MaxBalanceDrawdownPercent = Nullable(eq, "maxBalanceDrawdownPercent");
                    if (eq.TryGetProperty("drawdownSource", out JsonElement src) && src.ValueKind == JsonValueKind.String)
                        m.DrawdownSource = src.GetString() ?? "";
                }
                // [ENGINE-DRAWDOWN 12.11.2026] the engine's measurement wins over the equity block (and over a bot print line
                // the caller would read only when this value is missing).
                if (m.EngineDrawdownOnStart.HasValue)
                {
                    m.EquityDrawdownOnStart = m.EngineDrawdownOnStart;
                    m.EquityDrawdownOnStartPercent = m.StartingCapital > 0.0 ? m.EngineDrawdownOnStart.Value / m.StartingCapital * 100.0 : (double?)null;
                    m.DrawdownSource = "engine: tradeStatistics.equityRatios.drawdownOnStart";
                }
                if (root.TryGetProperty("parameters", out JsonElement ps) && ps.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement p in ps.EnumerateArray())
                        m.Parameters[p.GetProperty("propertyName").GetString() ?? ""] = JsonText(p.GetProperty("value"));
                }
                // The trade list is read on its own: whatever goes wrong inside it (a value no date can hold,
                // an unexpected shape) is recorded in HistoryError and never makes the rest of the report
                // unreadable - a host that ranks by net, profit factor or Calmar does not need the list.
                try
                {
                    ReadHistory(root, m);
                }
                catch (Exception ex)
                {
                    m.HasHistory = false;
                    m.TradeEntryUtc = Array.Empty<DateTime>();
                    m.TradeExitUtc = Array.Empty<DateTime>();
                    m.TradeNet = Array.Empty<double>();
                    m.HistoryError = "history.items[] could not be read: " + ex.Message;
                    m.TradeSlots = null;
                    m.SlotEntryUtc = Array.Empty<DateTime>();
                    m.SlotExitUtc = Array.Empty<DateTime>();
                    m.SlotNet = Array.Empty<double>();
                    m.SlotsError = m.HistoryError;
                }
            }
            catch (Exception)
            {
                m.Missing = true;
            }
            return m;
        }

        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // history.items[] -> the three trade arrays, all or nothing: one item without a numeric entryTime,
        // closeTime or net leaves the arrays empty and names the item, so no caller ranks on a partial list.
        private static void ReadHistory(JsonElement root, BacktestMetrics m)
        {
            if (!root.TryGetProperty("history", out JsonElement h) || h.ValueKind != JsonValueKind.Object
                || !h.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            {
                m.HistoryError = "the report carries no history.items[]";
                m.SlotsError = m.HistoryError;
                return;
            }
            var entries = new List<DateTime>();
            var exits = new List<DateTime>();
            var nets = new List<double>();
            var symbols = new List<string?>();
            var directions = new List<string?>();
            var labels = new List<string?>();
            int i = 0;
            foreach (JsonElement item in items.EnumerateArray())
            {
                i++;
                double? entry = item.ValueKind == JsonValueKind.Object ? Nullable(item, "entryTime") : null;
                double? close = item.ValueKind == JsonValueKind.Object ? Nullable(item, "closeTime") : null;
                double? net = item.ValueKind == JsonValueKind.Object ? Nullable(item, "net") : null;
                if (!entry.HasValue || !close.HasValue || !net.HasValue)
                {
                    m.HistoryError = "history.items[] item " + i + " has no numeric "
                        + (!entry.HasValue ? "entryTime" : !close.HasValue ? "closeTime" : "net");
                    m.SlotsError = m.HistoryError;
                    return;
                }
                entries.Add(Epoch.AddMilliseconds(entry.Value));
                exits.Add(Epoch.AddMilliseconds(close.Value));
                nets.Add(net.Value);
                symbols.Add(Text(item, "symbol"));
                directions.Add(Text(item, "direction"));
                labels.Add(Text(item, "label"));
            }
            m.TradeEntryUtc = entries.ToArray();
            m.TradeExitUtc = exits.ToArray();
            m.TradeNet = nets.ToArray();
            m.HasHistory = true;
            // [TRADE-SLOTS 21.11.2026] the trades of the list; an item without symbol or direction leaves them unknown and
            // names the item (a trade rule that needs them stops on SlotsError, never counts positions in their place)
            int missing = symbols.FindIndex(s => s == null);
            if (missing < 0) missing = directions.FindIndex(d => d == null);
            if (missing >= 0)
            {
                m.SlotsError = "history.items[] item " + (missing + 1) + " has no "
                    + (symbols[missing] == null ? "symbol" : "direction") + " - its trades cannot be told apart";
                return;
            }
            WfoTradeSlots slots = GoalFitnessMath.TradeSlots(symbols.Select(s => s!).ToArray(), directions.Select(d => d!).ToArray(),
                labels.Select(l => l ?? "").ToArray(),
                m.TradeEntryUtc.Select(t => t.Ticks).ToArray(), m.TradeExitUtc.Select(t => t.Ticks).ToArray(), m.TradeNet);
            m.TradeSlots = slots.Count;
            m.SlotEntryUtc = GoalFitnessMath.SlotTimesUtc(slots.EntryTicksUtc);
            m.SlotExitUtc = GoalFitnessMath.SlotTimesUtc(slots.ExitTicksUtc);
            m.SlotNet = slots.Pnls;
        }

        // A string field of a history item; null when absent, JSON null or not a string.
        private static string? Text(JsonElement item, string name)
            => item.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static double NumOr(JsonElement parent, string name, double fallback)
            => parent.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

        // A report value as text, the same rendering as WfoEngine.JsonText (numbers as written).
        private static string JsonText(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.String => e.GetString() ?? "",
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => e.GetRawText(),
        };

        private static double? Nullable(JsonElement parent, string name)
            => parent.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : (double?)null;

        // A tradeStatistics entry is an { all, long, short } object; the optimizer uses the "all" value.
        private static double? AllOf(JsonElement stats, string name)
            => stats.TryGetProperty(name, out JsonElement s) && s.ValueKind == JsonValueKind.Object ? Nullable(s, "all") : (double?)null;

        private static int? AllInt(JsonElement stats, string name)
        {
            double? v = AllOf(stats, name);
            return v.HasValue ? (int?)(int)Math.Round(v.Value) : null;
        }
    }
}
