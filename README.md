# WfoCore

Engine-agnostic **walk-forward optimization** orchestrator for trading-strategy backtesters (.NET, `net48` and
`net6.0`). WfoCore owns the walk-forward itself - window geometry, in-sample optimization, out-of-sample tests,
walk-forward efficiency, the result files - and spawns the platform's own `optimize` / `backtest` commands as child
processes. A host supplies only the platform specifics through `IWfoHost`: which executable to run, how the strategy and
its base configuration are named on the command line, and the base parameter values.

A host built on it:

| host | platform | repository |
|---|---|---|
| `ctrader-wfo` | cTrader, Spotware's original `ctrader-cli.exe` | [Quantrosoft/cTraderCliExtensions](https://github.com/Quantrosoft/cTraderCliExtensions) |

MIT License, Copyright (c) 2025-2026 Quantrosoft Pte. Ltd.

## What it does

```
<host> wfo <strategy identity> --opt=<Name:min:max[:step],Name:A|B,...> --start=DD/MM/YYYY --end=DD/MM/YYYY --wfo-out=<folder>
      --wfo-is=<span> --wfo-oos=<span> [--wfo-step=<span>] [--wfo-anchored] [--wfo-final]     (window mode)
    | --wfo-cycles=N | --wfo-period=<span> [--wfo-anchored] [--wfo-split=85]                  (cycle mode)
      [--opt-engine=native|backtest] [--optimizer=grid|genetic --parallel=P --population=N --max-iterations=N --stagnation=N --top=N]
      [--criteria=<Index:max|min,...>|fitness|goal] [--wfo-plan] [--wfo-concurrent] [--wfo-resume] [--wave-gate=<command>]
      <the platform's own backtest options, passed through to every child>
```

Per window with a test segment the engine runs four children of the host executable: the in-sample optimization with the
`--opt` ranges, the in-sample base pass (the base configuration alone), the out-of-sample test with the in-sample winner,
and the out-of-sample test with the base configuration. Every run writes into its own folder
`<--wfo-out>\run_<yyyyMMdd_HHmmss>_<pid>\`: `wfo_summary.json`, `wfo_windows.csv`, the per-window pass reports and the
children's `--report-json` files. A child exit code other than 0, a missing report or a parameter that did not reach the
test run stops the command with exit code 3; usage errors exit 2.

`--wave-gate=<command>` is the hook for the caller's own admission control: the engine runs the command before every wave
of child processes it starts, with `{n}` replaced by the size of that wave (the children started together; for the
native optimize child, one process, its `--parallel`), and waits for it. Exit 0 opens the wave, any other exit code stops
the run with exit 3. A caller can gate a wfo only once, at its start, while the engine starts wave after wave for hours;
a machine-wide core budget that must hold between the waves (a queue, a load check) goes here. The command runs through
the platform shell (`cmd.exe /c` on Windows, `/bin/sh -c` elsewhere) in the engine's console. Without the option nothing
changes.

## Dynamic walk-forward

```
<host> wfo <strategy identity> --wfo-dynamic --wfo-is-bars=N --opt=<ranges> --start=DD/MM/YYYY --end=DD/MM/YYYY --balance=<amount> --wfo-out=<folder>
      [--optimizer=genetic|grid|random] [--criteria=goal|...] [--wfo-seed=S] [--wfo-max-steps=M] [--wfo-keep-passes] [--wfo-resume]
```

No time grid: the trades set the rhythm. Optimize every `--opt` parameter over the last N bars before the moment t, run the winner from
t until its first trade is closed and the account is flat, take the open of the first bar after that close as the next t. `--start..--end`
is the range of the trades; the bars of the first optimization lie before `--start`. A window in which no pass can be ranked keeps
the parameters of the step before and says so. `--optimizer=random` draws the parameters per step instead: the control group. One
continuous backtest of the base configuration runs along for comparison; with a one-point `--opt` the chain must show exactly its trades.
Output: `wfo_summary.json`, `wfo_trades.csv` (one row per trade with the parameters it ran with), per step the optimization report and the
test report. A host offers the mode by implementing `IWfoDynamicHost`; the others refuse it as a usage error.

## Ranking

The in-sample winner is the pass with the best `--criteria`: the platform optimizer's own indices (net profit, profit
factor, trade counts, drawdowns), the strategy's own fitness function (`fitness`, native engine), or `goal`
(`GoalFitnessMath.cs`): evenness of the balance curve (Pearson r against time, linear or logarithmic), Calmar on the
equity drawdown (the engine's own measurement where the report carries it, else the strategy's
`[EQDD-CALMAR] dd_on_start=...` print line), and winning trades per calendar month, folded into one fitness. Missing
inputs fail loud; nothing is substituted silently.

A pass with fewer than one trade per month of its window is never ranked, under any criterion. A trade is one decision
of the strategy: positions with the same symbol, direction, label, entry and close time count as one trade (a broker's
volume cap splits one order into several positions). The trades come from the trade list of each backtest report
(`history.items[]`). A native optimizer's pass has no such list: the host hands the count when its optimizer tells it
(`WfoRawPass.TradeSlots`), otherwise the closing deals are counted and the run says so. The reports keep both numbers
(`totalTrades`, `tradeSlots`).

## Overfitting measures

`OverfitMath.cs` holds the measures that say how much of a chosen configuration's Sharpe ratio survives the number of
trials behind the choice: the per-period Sharpe moments of a P&L series, the probabilistic Sharpe ratio and the minimum
track record length (Bailey and Lopez de Prado 2012), the expected maximum Sharpe ratio of N trials and the Deflated
Sharpe ratio (Bailey and Lopez de Prado 2014), the probability of backtest overfitting by combinatorially symmetric
cross-validation (Bailey, Borwein, Lopez de Prado and Zhu 2017), and the normal distribution functions they need. Every
Sharpe ratio there is per period, not annualized.

The engine calls none of them. It hands every evaluated parameter set and, after the last window, the stitched test path
to a host that implements `IWfoTrialLedger`; the host counts the trials across its runs and returns the measures, which
`wfo_summary.json` carries as `overfit`. Without such a host the block is null and `overfitNote` says why.

A host needs no library of its own for that:

* `TrialLedger.cs` - the trial ledger: one folder per strategy under `%LOCALAPPDATA%\Quantrosoft\OosGuard\trials`, one
  JSON-lines file per run, the row format, the parameter hash, the procedure id, and the counts N (distinct procedures
  tried on the strategy and its symbols) and V (the variance of their Sharpe ratios).
* `TrialLedgerRecorder.cs` - a ready `IWfoTrialLedger` on those files: the host gives the fields every row of the run
  carries and forwards the two calls.
* `EquityPeriodSeries.cs` - equity samples cut into daily periods at Monday-Friday 17:00 New York; each period with the
  cut that ends it, so the series of consecutive test windows join.
* `EquityPointsSeries.cs` - the daily series of a report without one, from cTrader's native `equity.points[]` and
  `history.items[]`: at a cut the balance where no position is open (exact), else the middle of the equity range of the
  bar that holds the cut. A host offers it through `IWfoDailySeriesSource`; the summary then names the source and how
  many cuts are estimates (`overfit.dailySeries`).

## Host interface

`IWfoHost.cs`:

* `IWfoHost` - executable, tool name, usage text, identity options, positional count, the print-log environment variable,
  `Resolve()` for the strategy identity and base parameters.
* `IWfoOptimizeTranslator` (optional) - run one in-sample optimization with the platform's native optimizer
  (`--opt-engine=native`) and return its passes.
* `IWfoTradingCalendar` (optional) - refuse test windows without a trading day.
* `IWfoChildMonitor` (optional) - capture the children's console lines and bound their lifetime.
* `IWfoChildExitMonitor` (optional) - told every child's exit code before the engine prints the child's `<<<` line.
* `IWfoDynamicHost` (optional) - the dynamic walk-forward: exact windows, a run that ends after one trade, the bars of the chart series.
* `IWfoConfigWriter` (optional) - write each window's chosen set as a configuration file of the platform; the engine puts a
  provenance sidecar next to it.
* `IWfoTrialLedger` (optional) - count the trials: receives every evaluated set and the stitched test path and returns the
  overfitting measures of that path.
* `IWfoDailySeriesSource` (optional) - the daily equity P&L of a child report that carries none.

## Building

```
dotnet build WfoCore.csproj -c Release
```

Targets `net48` and `net6.0`. The `net48` build references `System.Text.Json` compile-only; the host ships the package.

## Using it as a submodule

```
git submodule add https://github.com/Quantrosoft/WfoCore.git WfoCore
```

and reference `WfoCore\WfoCore.csproj` from the host project.
