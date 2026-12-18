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

namespace WfoCore
{
    /// <summary>
    /// Overfitting measures of a chosen strategy configuration: how likely its Sharpe ratio is real, given the number of
    /// trials it was chosen from.
    /// - <see cref="NormalCdf"/> / <see cref="NormalQuantile"/>: the standard normal distribution (Hart 1968 as given by West 2005;
    ///   Acklam's quantile refined by one Halley step on NormalCdf).
    /// - <see cref="SharpeMoments"/>, <see cref="ProbabilisticSharpe"/>, <see cref="MinTrackRecordLength"/>: Bailey and Lopez de
    ///   Prado (2012), "The Sharpe Ratio Efficient Frontier".
    /// - <see cref="SharpeEstimatorVariance"/>, <see cref="TrialSharpeVariance"/>, <see cref="ExpectedMaxSharpe"/>,
    ///   <see cref="DeflatedSharpe"/>: Bailey and Lopez de Prado (2014), "The Deflated Sharpe Ratio".
    /// - <see cref="PboCscv"/>: Bailey, Borwein, Lopez de Prado and Zhu (2017), "The Probability of Backtest Overfitting".
    /// Every Sharpe ratio here is PER PERIOD (not annualized); kurtosis is the non-excess one (3 for normal returns).
    ///
    /// GENERATED FILE - do not edit by hand: the code is taken unchanged from the maintainers' reference implementation
    /// (see GoalFitnessMath.cs), which WfoCore (net48;net6.0, no dependency of its own) cannot reference; only the
    /// namespace, the class declaration and two nullable annotations differ. A host that implements IWfoTrialLedger computes its
    /// WfoOverfit with these functions or with the library it links; the engine itself calls none of them.
    /// </summary>
    public static class OverfitMath
    {
        /// <summary>Euler-Mascheroni constant, used by <see cref="ExpectedMaxSharpe"/>.</summary>
        public const double EulerGamma = 0.57721566490153286;

        /// <summary>Fewer periods than this: no Sharpe moments, no PSR.</summary>
        public const int MinSharpePeriods = 3;

        /// <summary><see cref="PboCscv"/> needs at least blocks x this many periods.</summary>
        public const int PboMinPeriodsPerBlock = 10;

        /// <summary>Standard normal cumulative distribution function (Hart 1968, double precision, as given by West 2005). Measured
        /// against scipy.stats.norm.cdf on [-37, 8]: absolute error at most 2.2e-16, relative at most 1.6e-14 for
        /// x &gt;= -3 and 8.9e-9 below; 0 below -37.</summary>
        public static double NormalCdf(double x)
        {
            if (double.IsNaN(x))
                return double.NaN;
            double xa = Math.Abs(x), c;
            if (xa > 37.0)
                c = 0.0;
            else
            {
                double e = Math.Exp(-xa * xa / 2.0);
                if (xa < 7.07106781186547)
                {
                    double b = 3.52624965998911E-02 * xa + 0.700383064443688;
                    b = b * xa + 6.37396220353165;
                    b = b * xa + 33.912866078383;
                    b = b * xa + 112.079291497871;
                    b = b * xa + 221.213596169931;
                    b = b * xa + 220.206867912376;
                    c = e * b;
                    b = 8.83883476483184E-02 * xa + 1.75566716318264;
                    b = b * xa + 16.064177579207;
                    b = b * xa + 86.7807322029461;
                    b = b * xa + 296.564248779674;
                    b = b * xa + 637.333633378831;
                    b = b * xa + 793.826512519948;
                    b = b * xa + 440.413735824752;
                    c /= b;
                }
                else
                {
                    double b = xa + 0.65;
                    b = xa + 4.0 / b;
                    b = xa + 3.0 / b;
                    b = xa + 2.0 / b;
                    b = xa + 1.0 / b;
                    c = e / b / 2.506628274631;
                }
            }
            return x > 0 ? 1.0 - c : c;
        }

        /// <summary>Standard normal quantile (inverse of <see cref="NormalCdf"/>): Acklam's rational approximation refined by one
        /// Halley step, the upper half by symmetry. NaN outside [0, 1], -/+Infinity at 0 / 1. Checked against scipy's ndtri.</summary>
        public static double NormalQuantile(double p)
        {
            if (double.IsNaN(p) || p < 0 || p > 1)
                return double.NaN;
            if (p == 0)
                return double.NegativeInfinity;
            if (p == 1)
                return double.PositiveInfinity;
            // upper half by symmetry: 1 - p is exact for p in [0.5, 1] (Sterbenz), so the Halley step below compares
            // NormalCdf with the lower tail mass instead of losing it in NormalCdf(x) - p near 1 (measured 11.11.2026 against
            // scipy.stats.norm.ppf: relative error 1.1e-9 at p = 1 - 1e-13 without this)
            if (p > 0.5)
                return -NormalQuantile(1.0 - p);
            double[] a = { -3.969683028665376e+01, 2.209460984245205e+02, -2.759285104469687e+02, 1.383577518672690e+02,
                           -3.066479806614716e+01, 2.506628277459239e+00 };
            double[] b = { -5.447609879822406e+01, 1.615858368580409e+02, -1.556989798598866e+02, 6.680131188771972e+01,
                           -1.328068155288572e+01 };
            double[] c = { -7.784894002430293e-03, -3.223964580411365e-01, -2.400758277161838e+00, -2.549732539343734e+00,
                           4.374664141464968e+00, 2.938163982698783e+00 };
            double[] d = { 7.784695709041462e-03, 3.224671290700398e-01, 2.445134137142996e+00, 3.754408661907416e+00 };
            const double plow = 0.02425;
            double x;
            if (p < plow)
            {
                double q = Math.Sqrt(-2 * Math.Log(p));
                x = (((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) / ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1);
            }
            else
            {
                double q = p - 0.5, r = q * q;
                x = (((((a[0] * r + a[1]) * r + a[2]) * r + a[3]) * r + a[4]) * r + a[5]) * q /
                    (((((b[0] * r + b[1]) * r + b[2]) * r + b[3]) * r + b[4]) * r + 1);
            }
            // NormalCdf is 0 below -37 (Hart's cut-off), so no Halley step there: Acklam's own value stands (p below about 5.7e-300)
            if (x < -37.0)
                return x;
            double err = NormalCdf(x) - p;
            double u = err * Math.Sqrt(2 * Math.PI) * Math.Exp(x * x / 2);
            return x - u / (1 + x * u / 2);
        }

        /// <summary>(per-period Sharpe = mean / sample sd (n - 1), skewness m3 / m2^1.5, kurtosis m4 / m2^2 - not excess, n) of a
        /// return series, with the biased sample moments m2..m4. All NaN below <see cref="MinSharpePeriods"/> values; Sharpe,
        /// skewness and kurtosis NaN when the values do not vary.</summary>
        public static (double sharpe, double skew, double kurt, int n) SharpeMoments(IList<double> r)
        {
            int n = r.Count;
            if (n < MinSharpePeriods)
                return (double.NaN, double.NaN, double.NaN, n);
            double mean = 0;
            for (int i = 0; i < n; i++)
                mean += r[i];
            mean /= n;
            double m2 = 0, m3 = 0, m4 = 0;
            for (int i = 0; i < n; i++)
            {
                double d = r[i] - mean, d2 = d * d;
                m2 += d2;
                m3 += d2 * d;
                m4 += d2 * d2;
            }
            double sd = Math.Sqrt(m2 / (n - 1));
            m2 /= n; m3 /= n; m4 /= n;
            if (!(sd > 0) || !(m2 > 0))
                return (double.NaN, double.NaN, double.NaN, n);
            return (mean / sd, m3 / Math.Pow(m2, 1.5), m4 / (m2 * m2), n);
        }

        private static double SharpeVarianceTerm(double sr, double skew, double kurt) => 1.0 - skew * sr + (kurt - 1.0) / 4.0 * sr * sr;

        /// <summary>
        /// Probabilistic Sharpe ratio (Bailey and Lopez de Prado 2012): P(true per-period Sharpe &gt; benchmark) =
        /// NormalCdf((sr - benchmark) sqrt(n - 1) / sqrt(1 - skew sr + (kurt - 1) / 4 sr^2)). NaN below
        /// <see cref="MinSharpePeriods"/> periods, for a NaN input or a non-positive variance term.
        /// </summary>
        public static double ProbabilisticSharpe(double sr, double benchmark, int n, double skew, double kurt)
        {
            if (n < MinSharpePeriods || double.IsNaN(sr) || double.IsNaN(benchmark) || double.IsNaN(skew) || double.IsNaN(kurt))
                return double.NaN;
            double v = SharpeVarianceTerm(sr, skew, kurt);
            if (!(v > 0))
                return double.NaN;
            return NormalCdf((sr - benchmark) * Math.Sqrt(n - 1.0) / Math.Sqrt(v));
        }

        /// <summary>
        /// Minimum track record length in periods (Bailey and Lopez de Prado 2012): the periods needed for
        /// <see cref="ProbabilisticSharpe"/> &gt;= confidence, 1 + (1 - skew sr + (kurt - 1) / 4 sr^2) (Q(confidence) / (sr -
        /// benchmark))^2. +Infinity when sr &lt;= benchmark or an input is NaN (no length suffices); NaN for a non-positive
        /// variance term.
        /// </summary>
        public static double MinTrackRecordLength(double sr, double skew, double kurt, double benchmark = 0.0, double confidence = 0.95)
        {
            if (double.IsNaN(sr) || double.IsNaN(skew) || double.IsNaN(kurt) || double.IsNaN(benchmark) || sr <= benchmark)
                return double.PositiveInfinity;
            double v = SharpeVarianceTerm(sr, skew, kurt);
            if (!(v > 0))
                return double.NaN;
            double z = NormalQuantile(confidence) / (sr - benchmark);
            return 1.0 + v * z * z;
        }

        /// <summary>The estimator variance of a per-period Sharpe ratio, (1 - skew sr + (kurt - 1) / 4 sr^2) / (n - 1): a
        /// stand-in for the variance of <see cref="ExpectedMaxSharpe"/> when the trials' own Sharpe ratios are unknown. NaN
        /// below <see cref="MinSharpePeriods"/> periods or for a NaN input.</summary>
        public static double SharpeEstimatorVariance(double sr, int n, double skew, double kurt)
        {
            if (n < MinSharpePeriods || double.IsNaN(sr) || double.IsNaN(skew) || double.IsNaN(kurt))
                return double.NaN;
            return SharpeVarianceTerm(sr, skew, kurt) / (n - 1.0);
        }

        /// <summary>The V of <see cref="ExpectedMaxSharpe"/> from a trial ledger: the sample variance (n - 1) of the trials'
        /// FINITE per-period Sharpe ratios - NaN / infinite values (a trial without a Sharpe) are left out of V but still
        /// count in N. NaN with fewer than 2 finite values. Computed on the values shifted by the first finite one, so equal
        /// Sharpe ratios give exactly 0 (unshifted, three equal values 0.2020849... gave 1.2e-33).</summary>
        public static double TrialSharpeVariance(IList<double> trialSharpes)
        {
            int n = 0;
            double first = 0, mean = 0;
            foreach (double s in trialSharpes)
                if (!double.IsNaN(s) && !double.IsInfinity(s))
                {
                    if (n == 0)
                        first = s;
                    n++;
                    mean += s - first;
                }
            if (n < 2)
                return double.NaN;
            mean /= n;
            double ss = 0;
            foreach (double s in trialSharpes)
                if (!double.IsNaN(s) && !double.IsInfinity(s))
                {
                    double d = s - first - mean;
                    ss += d * d;
                }
            return ss / (n - 1);
        }

        /// <summary>
        /// Expected maximum per-period Sharpe ratio of <paramref name="trials"/> independent trials without skill (Bailey and Lopez de
        /// Prado 2014): sqrt(variance) ((1 - gamma) Q(1 - 1/N) + gamma Q(1 - 1/(N e))), Q = <see cref="NormalQuantile"/>, gamma =
        /// <see cref="EulerGamma"/>, variance = the variance of the trials' per-period Sharpe ratios. 0 for one trial whatever the
        /// variance (a first procedure: N = 1 and <see cref="TrialSharpeVariance"/> of one value is NaN - the expected maximum of
        /// one trial is 0, so <see cref="DeflatedSharpe"/> = PSR against 0); NaN for none or, with two or more, a negative / NaN
        /// variance.
        /// </summary>
        public static double ExpectedMaxSharpe(int trials, double sharpeVariance)
        {
            if (trials < 1)
                return double.NaN;
            if (trials == 1)
                return 0.0;
            if (double.IsNaN(sharpeVariance) || sharpeVariance < 0)
                return double.NaN;
            return Math.Sqrt(sharpeVariance) * ((1 - EulerGamma) * NormalQuantile(1.0 - 1.0 / trials)
                                                + EulerGamma * NormalQuantile(1.0 - 1.0 / (trials * Math.E)));
        }

        /// <summary>
        /// Deflated Sharpe ratio (Bailey and Lopez de Prado 2014): <see cref="ProbabilisticSharpe"/> of the chosen per-period Sharpe
        /// against <see cref="ExpectedMaxSharpe"/>(trials, sharpeVariance). trials = every parameter set evaluated to reach the
        /// choice, sharpeVariance = the variance of their per-period Sharpe ratios.
        /// </summary>
        public static double DeflatedSharpe(double sr, int n, double skew, double kurt, int trials, double sharpeVariance)
            => ProbabilisticSharpe(sr, ExpectedMaxSharpe(trials, sharpeVariance), n, skew, kurt);

        /// <summary>Result of <see cref="PboCscv"/>.</summary>
        public sealed class PboResult
        {
            /// <summary>Share of splits with lambda &lt;= 0 (the in-sample choice at or below the out-of-sample median).</summary>
            public double Pbo;
            public int Splits, Blocks, Periods, Trials, BlockPeriodsMin, BlockPeriodsMax;
            public double LambdaMedian;
            /// <summary>Share of splits whose choice has an out-of-sample sum below 0.</summary>
            public double OosLossShare;
            /// <summary>Least-squares line of the choice's OOS Sharpe against its IS Sharpe over the splits with both finite
            /// (performance degradation, the paper's figure 6); NaN with fewer than 3 such splits or no spread of IS.</summary>
            public double Slope, Intercept;
            /// <summary>Median of the choice's finite OOS Sharpe ratios (NaN when none is finite).</summary>
            public double OosSharpeMedian;
            /// <summary>lambda = ln(omega / (1 - omega)) per split, splits in lexicographic order of their in-sample blocks.</summary>
            public double[] Logits = new double[0];
        }

        /// <summary>
        /// Probability of backtest overfitting by combinatorially symmetric cross-validation (Bailey, Borwein, Lopez de Prado and
        /// Zhu 2017). perf = per-period P&amp;L, row-major, rows = periods in time order, cols = trials (parameter sets); every
        /// value finite, else ArgumentException. The periods are cut into <paramref name="blocks"/> consecutive blocks whose sizes
        /// differ by at most one (the first rows % blocks blocks one longer, numpy.array_split); every choice of blocks / 2 blocks
        /// is one in-sample half (lexicographic order), the rest its out-of-sample half. Per split: the trial(s) with the best
        /// in-sample Sharpe ratio (mean / sample sd; a series without variance has 0 when its mean is 0 and +/-Infinity otherwise,
        /// never NaN), each one's out-of-sample Sharpe ranked among all trials (1 = lowest, ties at their average rank), omega =
        /// rank / (trials + 1) averaged over the tied choices, lambda = ln(omega / (1 - omega)). PBO = the share of splits with
        /// lambda &lt;= 0. Null below blocks x <see cref="PboMinPeriodsPerBlock"/> periods.
        /// </summary>
        public static PboResult? PboCscv(double[] perf, int rows, int cols, int blocks = 16)
        {
            if (perf == null || rows < 0 || cols < 0 || perf.Length != (long)rows * cols)
                throw new ArgumentException("PboCscv: perf must hold rows x cols values (row-major)");
            if (blocks < 2 || blocks % 2 != 0 || blocks > 30)
                throw new ArgumentException($"PboCscv: blocks must be even and between 2 and 30, got {blocks}");
            if (cols < 1)
                throw new ArgumentException("PboCscv: no trial (cols = 0)");
            for (long i = 0; i < perf.LongLength; i++)
                if (double.IsNaN(perf[i]) || double.IsInfinity(perf[i]))
                    throw new ArgumentException($"PboCscv: value {perf[i]} at row {i / cols}, col {i % cols} is not finite");
            if (rows < blocks * PboMinPeriodsPerBlock)
                return null;

            // block sums per trial (sequential over the rows of a block, as numpy's axis-0 sum), totals over the blocks
            var nb = new double[blocks];
            var sb = new double[cols * blocks];
            var qb = new double[cols * blocks];
            int baseSize = rows / blocks, longer = rows % blocks, row = 0;
            for (int bl = 0; bl < blocks; bl++)
            {
                int size = baseSize + (bl < longer ? 1 : 0);
                nb[bl] = size;
                for (int k = 0; k < size; k++, row++)
                {
                    long off = (long)row * cols;
                    for (int c = 0; c < cols; c++)
                    {
                        double v = perf[off + c];
                        sb[c * blocks + bl] += v;
                        qb[c * blocks + bl] += v * v;
                    }
                }
            }
            var ts = new double[cols];
            var tq = new double[cols];
            double tn = 0;
            for (int bl = 0; bl < blocks; bl++)
                tn += nb[bl];
            for (int c = 0; c < cols; c++)
                for (int bl = 0; bl < blocks; bl++)
                {
                    ts[c] += sb[c * blocks + bl];
                    tq[c] += qb[c * blocks + bl];
                }

            int half = blocks / 2;
            var combo = new int[half];
            for (int i = 0; i < half; i++)
                combo[i] = i;
            var srIs = new double[cols];
            var srOos = new double[cols];
            var sOos = new double[cols];
            var ties = new List<int>();
            var lam = new List<double>();
            var xIs = new List<double>();
            var yOos = new List<double>();
            int losses = 0;
            while (true)
            {
                double nIs = 0;
                for (int i = 0; i < half; i++)
                    nIs += nb[combo[i]];
                double best = double.NegativeInfinity;
                for (int c = 0; c < cols; c++)
                {
                    double s = 0, q = 0;
                    int o = c * blocks;
                    for (int i = 0; i < half; i++)
                    {
                        s += sb[o + combo[i]];
                        q += qb[o + combo[i]];
                    }
                    srIs[c] = BlockSharpe(nIs, s, q);
                    sOos[c] = ts[c] - s;
                    srOos[c] = BlockSharpe(tn - nIs, sOos[c], tq[c] - q);
                    if (srIs[c] > best)
                        best = srIs[c];
                }
                ties.Clear();
                for (int c = 0; c < cols; c++)
                    if (srIs[c] == best)
                        ties.Add(c);
                double omegaSum = 0, oosSrSum = 0, oosSumSum = 0;
                foreach (int j in ties)
                {
                    double v = srOos[j];
                    int less = 0, lessEq = 0;
                    for (int c = 0; c < cols; c++)
                    {
                        if (srOos[c] < v) less++;
                        if (srOos[c] <= v) lessEq++;
                    }
                    omegaSum += (less + 1 + (lessEq - less - 1) / 2.0) / (cols + 1.0);
                    oosSrSum += v;
                    oosSumSum += sOos[j];
                }
                double omega = omegaSum / ties.Count;
                lam.Add(Math.Log(omega / (1.0 - omega)));
                xIs.Add(best);
                yOos.Add(oosSrSum / ties.Count);
                if (oosSumSum / ties.Count < 0)
                    losses++;

                // next combination in lexicographic order (itertools.combinations)
                int p = half - 1;
                while (p >= 0 && combo[p] == blocks - half + p)
                    p--;
                if (p < 0)
                    break;
                combo[p]++;
                for (int i = p + 1; i < half; i++)
                    combo[i] = combo[i - 1] + 1;
            }

            int splits = lam.Count, below = 0;
            foreach (double l in lam)
                if (l <= 0)
                    below++;
            double sx = 0, sy = 0;
            int nf = 0;
            double xMin = double.PositiveInfinity, xMax = double.NegativeInfinity;
            var finiteY = new List<double>();
            for (int i = 0; i < splits; i++)
            {
                if (IsFinite(yOos[i]))
                    finiteY.Add(yOos[i]);
                if (IsFinite(xIs[i]) && IsFinite(yOos[i]))
                {
                    sx += xIs[i]; sy += yOos[i]; nf++;
                    xMin = Math.Min(xMin, xIs[i]); xMax = Math.Max(xMax, xIs[i]);
                }
            }
            double slope = double.NaN, icpt = double.NaN;
            if (nf >= 3 && xMax > xMin)
            {
                double mx = sx / nf, my = sy / nf, sxy = 0, sxx = 0;
                for (int i = 0; i < splits; i++)
                    if (IsFinite(xIs[i]) && IsFinite(yOos[i]))
                    {
                        sxy += (xIs[i] - mx) * (yOos[i] - my);
                        sxx += (xIs[i] - mx) * (xIs[i] - mx);
                    }
                slope = sxy / sxx;
                icpt = my - slope * mx;
            }
            double bMin = double.PositiveInfinity, bMax = 0;
            foreach (double v in nb) { bMin = Math.Min(bMin, v); bMax = Math.Max(bMax, v); }
            return new PboResult
            {
                Pbo = (double)below / splits, Splits = splits, Blocks = blocks, Periods = rows, Trials = cols,
                BlockPeriodsMin = (int)bMin, BlockPeriodsMax = (int)bMax, LambdaMedian = Median(lam),
                OosLossShare = (double)losses / splits, Slope = slope, Intercept = icpt,
                OosSharpeMedian = finiteY.Count > 0 ? Median(finiteY) : double.NaN, Logits = lam.ToArray()
            };
        }

        /// <summary>Sharpe ratio (mean / sample sd) from count n, sum s and sum of squares q; a series without variance (sd at most
        /// 1e-12 x max(1, |mean|)) has 0 when its mean is 0 and +/-Infinity otherwise, never NaN.</summary>
        private static double BlockSharpe(double n, double s, double q)
        {
            double mean = s / n;
            double variance = Math.Max((q - s * s / n) / (n - 1), 0.0);
            double sd = Math.Sqrt(variance);
            if (sd <= 1e-12 * Math.Max(1.0, Math.Abs(mean)))
                return mean == 0 ? 0.0 : (mean > 0 ? double.PositiveInfinity : double.NegativeInfinity);
            return mean / sd;
        }

        private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        private static double Median(List<double> v)
        {
            var a = v.ToArray();
            Array.Sort(a);
            int n = a.Length;
            return n % 2 == 1 ? a[n / 2] : (a[n / 2 - 1] + a[n / 2]) / 2.0;
        }
    }
}
