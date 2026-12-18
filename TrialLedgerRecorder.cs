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
    /// A ready <see cref="IWfoTrialLedger"/> on the ledger files of <see cref="TrialLedger"/>, for a host without a library
    /// of its own: every trial the engine reports becomes one row of the strategy's ledger (one file per run, appended and
    /// flushed row by row), and the stitched test path is measured with <see cref="OverfitMath"/>.
    ///
    /// The host gives the fields that are the same in every row of the run - strategy name, code identity, configuration
    /// hash, engine, data mode, symbols, data source, run id - and hands the object's two methods to the engine (it
    /// implements the interface itself and forwards, or returns this object where it resolves its capabilities).
    ///
    /// A row: sharpeDaily = the per-period Sharpe ratio of the trial's daily equity P&amp;L (OverfitMath.SharpeMoments; null
    /// without a series or below three periods), paramsHash over the WHOLE parameter set, the window as the half-open
    /// [first day, day after the last day) in UTC. The measures of the stitched path: N and V over the strategy's
    /// "procedure" rows with the same symbols (the stitched row is written first, so the procedure counts itself), the
    /// expected maximum Sharpe ratio of N trials, PSR against 0, the Deflated Sharpe ratio and the minimum track record
    /// length at 95 %. The first procedure of a strategy and its symbols: N = 1, V undefined, the expected maximum is 0 and
    /// the Deflated Sharpe ratio is the PSR against 0. The probability of backtest overfitting is not computed (no
    /// trials-by-periods matrix here). A row that cannot be written, or a ledger that cannot be read (a malformed row of
    /// any run of the strategy), stops the walk-forward.
    /// </summary>
    public sealed class TrialLedgerRecorder : IWfoTrialLedger
    {
        private readonly object _lock = new object();
        private readonly TrialLedgerRow _fixed;
        // the distinct sets (paramsHash) this run's windows evaluated - WfoOverfit.TrialsSets (information)
        private readonly HashSet<string> _runSets = new HashSet<string>(StringComparer.Ordinal);

        /// <summary><paramref name="runFields"/>: Bot, RunId, Tuple, ConfigSha256, Engine, DataMode, Symbols and DataSource
        /// of the run; the other fields are filled per trial. A strategy name that is no plain folder name, an empty run
        /// id or no symbol is refused here, before the first child runs.</summary>
        public TrialLedgerRecorder(TrialLedgerRow runFields)
        {
            if (runFields == null) throw new ArgumentNullException(nameof(runFields));
            if (runFields.Symbols == null || runFields.Symbols.Length == 0)
                throw new ArgumentException("the trial ledger needs the run's symbol(s)", nameof(runFields));
            File = TrialLedger.FilePath(runFields.Bot, runFields.RunId);   // refuses a name that is no plain file name
            _fixed = runFields;
        }

        /// <summary>The file this run's rows go to.</summary>
        public string File { get; }

        /// <summary>The strategy's ledger folder.</summary>
        public string Folder => TrialLedger.Folder(_fixed.Bot);

        public void Trial(WfoTrial trial)
        {
            try
            {
                lock (_lock)
                {
                    double? sharpe = null;
                    int periods = 0;
                    if (trial.DailyPnl != null)
                    {
                        List<double> pnl = new List<double>(trial.DailyPnl.Count);
                        foreach (WfoDailyPnl p in trial.DailyPnl) pnl.Add(p.Pnl);
                        (double sr, double _, double _, int n) = OverfitMath.SharpeMoments(pnl);
                        periods = n;
                        if (!double.IsNaN(sr) && !double.IsInfinity(sr)) sharpe = sr;
                    }
                    TrialLedgerRow row = new TrialLedgerRow
                    {
                        Level = trial.Level,
                        Bot = _fixed.Bot,
                        RunId = _fixed.RunId,
                        Tuple = new Dictionary<string, string>(_fixed.Tuple),
                        ConfigSha256 = _fixed.ConfigSha256,
                        Engine = _fixed.Engine,
                        DataMode = _fixed.DataMode,
                        Symbols = _fixed.Symbols,
                        DataSource = _fixed.DataSource,
                        ProcedureText = trial.ProcedureText,
                        ProcedureId = TrialLedger.ProcedureId(trial.ProcedureText),
                        WindowIndex = trial.WindowIndex,
                        WindowPart = trial.WindowPart,
                        WindowFromUtc = DateTime.SpecifyKind(trial.WindowFromDay.Date, DateTimeKind.Utc),
                        WindowToUtc = DateTime.SpecifyKind(trial.WindowToDayExclusive.Date, DateTimeKind.Utc),
                        ParamsHash = TrialLedger.ParamsHash(trial.Parameters),
                        Fitness = trial.Fitness,
                        SharpeDaily = sharpe,
                        Periods = periods,
                        Trades = trial.Trades,
                        WrittenUtc = DateTime.UtcNow,
                    };
                    TrialLedger.Append(row);
                    if (string.Equals(row.Level, "set", StringComparison.Ordinal)) _runSets.Add(row.ParamsHash);
                }
            }
            catch (Exception ex) when (!(ex is WfoStopException))
            {
                throw new WfoStopException("trial ledger: the row of " + trial.Level + " " + trial.WindowPart + " w" + trial.WindowIndex.ToString(CultureInfo.InvariantCulture)
                    + " cannot be written - " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        public WfoOverfit? Overfit(WfoTrial stitched)
        {
            try
            {
                lock (_lock)
                {
                    List<TrialLedgerRow> rows = TrialLedger.ReadBot(_fixed.Bot, out int files);
                    (int n, double v) = TrialLedger.CountProcedures(rows, _fixed.Symbols);
                    List<double> pnl = new List<double>();
                    if (stitched.DailyPnl != null)
                        foreach (WfoDailyPnl p in stitched.DailyPnl) pnl.Add(p.Pnl);
                    (double sr, double skew, double kurt, int periods) = OverfitMath.SharpeMoments(pnl);
                    bool single = n == 1 && double.IsNaN(v);
                    double vUsed = single ? 0.0 : v;
                    List<string> notes = new List<string> { "PBO not computed (the walk-forward builds no trials-by-periods matrix)" };
                    if (single) notes.Add("the first procedure of this strategy and these symbols: the expected maximum Sharpe is 0, the DSR is the PSR against 0");
                    if (stitched.DailyPnl == null) notes.Add("no daily equity P&L of the test windows");
                    return new WfoOverfit
                    {
                        TrialsProcedures = n,
                        TrialsSets = _runSets.Count,
                        SharpeVariance = v,
                        Periods = periods,
                        SharpeDaily = sr,
                        Skew = skew,
                        Kurt = kurt,
                        ExpectedMaxSharpe = OverfitMath.ExpectedMaxSharpe(n, vUsed),
                        Psr0 = OverfitMath.ProbabilisticSharpe(sr, 0.0, periods, skew, kurt),
                        Dsr = OverfitMath.DeflatedSharpe(sr, periods, skew, kurt, n, vUsed),
                        MinTrackRecordLength = OverfitMath.MinTrackRecordLength(sr, skew, kurt, 0.0, 0.95),
                        Pbo = null,
                        Ledger = new WfoLedgerInfo { Folder = TrialLedger.Folder(_fixed.Bot), Files = files, Rows = rows.Count, Malformed = 0 },
                        Note = string.Join("; ", notes),
                    };
                }
            }
            catch (Exception ex) when (!(ex is WfoStopException))
            {
                throw new WfoStopException("trial ledger: the overfit of the stitched path cannot be computed - " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }
}
