using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Workbench.Core.Contracts;

namespace Workbench.Core.Dppm
{
    public sealed class DppmEngine : IDppmEngine
    {
        private const string MaxDecimalDigits = "79228162514264337593543950335";
        private static readonly Regex CanonicalDecimalRegex = new Regex(
            @"\A([+-]?)([0-9]*)(?:\.([0-9]*))?(?:[eE]([+-]?[0-9]+))?\z",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // 16-point Gauss-Legendre rule on [-1,1], used only on panels of width <= 1.
        private static readonly double[] GaussNodes =
        {
            -0.9894009349916499, -0.9445750230732326, -0.8656312023878318, -0.7554044083550030,
            -0.6178762444026437, -0.4580167776572274, -0.2816035507792589, -0.09501250983763744,
             0.09501250983763744, 0.2816035507792589,  0.4580167776572274,  0.6178762444026437,
             0.7554044083550030,  0.8656312023878318,  0.9445750230732326,  0.9894009349916499
        };

        private static readonly double[] GaussWeights =
        {
            0.02715245941175409, 0.06225352393864789, 0.09515851168249278, 0.1246289712555339,
            0.1495959888165767,  0.1691565193950025,  0.1826034150449236,  0.1894506104550685,
            0.1894506104550685,  0.1826034150449236,  0.1691565193950025,  0.1495959888165767,
            0.1246289712555339,  0.09515851168249278, 0.06225352393864789, 0.02715245941175409
        };

        public decimal ParseDecimal(object? value, string label)
        {
            CultureInfo culture = CultureInfo.InvariantCulture;
            string text;
            switch (value)
            {
                case string s:
                    text = s.Trim();
                    break;
                case double d:
                    text = d.ToString("R", culture);
                    break;
                case float f:
                    text = f.ToString("R", culture);
                    break;
                case decimal m:
                    text = m.ToString(culture);
                    break;
                case long l:
                    text = l.ToString(culture);
                    break;
                case ulong ul:
                    text = ul.ToString(culture);
                    break;
                case int i:
                    text = i.ToString(culture);
                    break;
                case uint ui:
                    text = ui.ToString(culture);
                    break;
                case short sh:
                    text = sh.ToString(culture);
                    break;
                case ushort ush:
                    text = ush.ToString(culture);
                    break;
                case byte b:
                    text = b.ToString(culture);
                    break;
                case sbyte sb:
                    text = sb.ToString(culture);
                    break;
                default:
                    throw new InvalidOperationException($"{label} 必须为数字。");
            }

            // Decimal.TryParse can round a fraction to an integer or underflow to zero.
            // Check the canonical significand and scale before parsing so neither can pass validation.
            Match match = CanonicalDecimalRegex.Match(text);
            if (!match.Success || (match.Groups[2].Length == 0 && match.Groups[3].Length == 0))
            {
                throw new InvalidOperationException($"{label} 必须为数字。");
            }

            string intPart = match.Groups[2].Value;
            string fracPart = match.Groups[3].Value;
            string digits = (intPart + fracPart).TrimStart('0');
            if (digits.Length == 0)
            {
                return 0m;
            }

            string significand = digits.TrimEnd('0');
            int exponent = 0;
            if (match.Groups[4].Success && match.Groups[4].Length > 0 &&
                !int.TryParse(match.Groups[4].Value, NumberStyles.AllowLeadingSign, culture, out exponent))
            {
                throw new InvalidOperationException($"{label} 超出支持的数值精度。");
            }

            long power = (long)exponent - fracPart.Length + digits.Length - significand.Length;
            if (power < -28 || Math.Max(power, 0L) + significand.Length > 29 ||
                (significand.Length == 29 && string.CompareOrdinal(significand, MaxDecimalDigits) > 0))
            {
                throw new InvalidOperationException($"{label} 超出支持的数值精度。");
            }

            if (!decimal.TryParse(text, NumberStyles.Float, culture, out decimal number))
            {
                throw new InvalidOperationException($"{label} 超出支持的数值范围。");
            }

            return number;
        }

        public decimal ParseConfidenceRatio(object? value)
        {
            decimal ratio = ParseDecimal(value, "置信水平");
            if (ratio < 0.000001m || ratio > 0.999999m)
            {
                throw new InvalidOperationException("置信水平须为 0.0001% 至 99.9999%。");
            }

            return ratio;
        }

        public decimal ParseConfidencePercent(string? percentText)
        {
            if (string.IsNullOrWhiteSpace(percentText))
            {
                throw new InvalidOperationException("请填写置信水平 (%)。");
            }

            decimal percent = ParseDecimal(percentText, "置信水平");
            if (percent < 0.0001m || percent > 99.9999m)
            {
                throw new InvalidOperationException("置信水平须为 0.0001% 至 99.9999%。");
            }

            return percent / 100m;
        }

        public DppmBatchResult CalculateBatch(
            object? total,
            object? defective,
            object? confidenceRatio,
            object? target = null,
            bool oneSidedOnly = false)
        {
            decimal n = ParseDecimal(total, "检验总数");
            if (n < 1m || n > 1_000_000_000_000m || n != decimal.Truncate(n))
            {
                throw new InvalidOperationException("检验总数须为 1 至 10^12 之间的整数。");
            }

            decimal d = ParseDecimal(defective, "不良件数");
            if (d < 0m || d > n || d != decimal.Truncate(d))
            {
                throw new InvalidOperationException("不良件数须为 0 至检验总数之间的整数。");
            }

            decimal c = ParseConfidenceRatio(confidenceRatio);
            bool hasTarget = target != null;
            decimal t = 0m;
            if (hasTarget)
            {
                t = ParseDecimal(target, "目标 DPPM");
                if (t < 0m || t > 1_000_000m)
                {
                    throw new InvalidOperationException("目标 DPPM 须为 0 至 1,000,000。");
                }
            }

            double rate = (double)d / (double)n;
            double scale = 1.0e6 / (double)n;
            double shape = (double)d + 1.0;
            double tail = (double)((1m - c) / 2m);
            double? lower = null;
            double? upper = null;
            if (!oneSidedOnly)
            {
                lower = d != 0m ? GetGammaQuantile((double)d, tail, rightTail: false) * scale : 0.0;
                upper = GetGammaQuantile(shape, tail, rightTail: true) * scale;
            }

            double oneQuantile = c <= 0.5m
                ? GetGammaQuantile(shape, (double)c, rightTail: false)
                : GetGammaQuantile(shape, (double)(1m - c), rightTail: true);
            double upperOne = oneQuantile * scale;

            string? pointVerdict = null;
            string? confidenceVerdict = null;
            if (hasTarget)
            {
                pointVerdict = TestPointLimit((long)n, (long)d, t) ? "达标" : "未达标";
                // For shape 1 the corrected closed form has relative double error.
                // Otherwise account for double rounding plus the standardized integral
                // and bisection error, including a tiny lower-tail root close to x=0.
                double errorBound = 1.8e-15 * oneQuantile;
                if (shape > 1.0)
                {
                    double deviation = Math.Abs(oneQuantile - shape) / Math.Sqrt(shape);
                    errorBound += (1.0 + deviation) * 4.0e-15 * Math.Sqrt(shape);
                }

                double delta = (double)t - upperOne;
                if (Math.Abs(delta) <= errorBound * scale)
                {
                    confidenceVerdict = "临界，需复核";
                }
                else if (delta > 0.0)
                {
                    confidenceVerdict = "有把握达标";
                }
                else
                {
                    confidenceVerdict = "无法证明达标";
                }
            }

            return new DppmBatchResult
            {
                Rate = rate,
                Dppm = rate * 1.0e6,
                Lower = lower,
                Upper = upper,
                UpperOne = upperOne,
                PointVerdict = pointVerdict,
                ConfidenceVerdict = confidenceVerdict
            };
        }

        public long CalculateZeroDefectSample(object? target, object? confidenceRatio)
        {
            decimal t = ParseDecimal(target, "抽样目标 DPPM");
            if (t <= 0m || t > 1_000_000m)
            {
                throw new InvalidOperationException("抽样目标 DPPM 须大于 0 且不超过 1,000,000。");
            }

            decimal c = ParseConfidenceRatio(confidenceRatio);
            decimal q = 1m - c;
            decimal log = 0m;
            decimal required;
            decimal uncertainty;

            // Use decimal precision for the ceiling decision. Scale q into [1/2,1)
            // then evaluate -ln(q) via 2*atanh((1-q)/(1+q)), where the argument is <= 1/3.
            if (c >= 0.0001m)
            {
                while (q < 0.5m)
                {
                    q *= 2m;
                    log += 0.6931471805599453094172321215m;
                }

                decimal term = (1m - q) / (1m + q);
                decimal square = term * term;
                for (int i = 1; i <= 63 && term != 0m; i += 2)
                {
                    log += 2m * term / i;
                    term *= square;
                }

                required = log * 1_000_000m;
                // Bound accumulated decimal roundoff plus the truncated series.
                uncertainty = 0.00000000000000000002m;
            }
            else
            {
                // At tiny confidence, sum -ln(1-c) directly in DPPM units. Scaling
                // first preserves the decimal digits needed near the 10^12 count limit.
                decimal term = c * 1_000_000m;
                for (int i = 1; i <= 9 && term != 0m; i++)
                {
                    log += term / i;
                    term *= c;
                }

                required = log;
                uncertainty = 0.000000000000000000000000005m;
            }

            // Check the accepted ceiling and its predecessor. Reject numerical ties
            // rather than recommending too few parts.
            if (t * 1_000_000_000_000m < required - uncertainty)
            {
                throw new InvalidOperationException("零不良抽样所需件数超过 10^12。");
            }

            if (t * 1_000_000_000_000m <= required + uncertainty)
            {
                throw new InvalidOperationException("零不良抽样的最少件数处于数值临界，无法确认，请复核。");
            }

            decimal m = decimal.Ceiling(required / t);
            if (m * t - required <= uncertainty || required - (m - 1m) * t <= uncertainty)
            {
                throw new InvalidOperationException("零不良抽样的最少件数处于数值临界，无法确认，请复核。");
            }

            return (long)m;
        }

        public void EvaluateRow(DppmBatchRow row, decimal? confidenceRatio)
        {
            if (row == null)
            {
                throw new ArgumentNullException(nameof(row));
            }

            row.Rate = null;
            row.Dppm = null;
            row.UpperOne = null;
            row.PointVerdict = null;
            string? errorText = null;
            string state = "None";
            string verdictText = "—";

            try
            {
                if (!string.IsNullOrWhiteSpace(row.Date))
                {
                    if (!DateTime.TryParseExact(
                            row.Date.Trim(),
                            "yyyy-MM-dd",
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.None,
                            out DateTime date) ||
                        date.Year < 1900)
                    {
                        throw new InvalidOperationException("日期须为 yyyy-MM-dd，且不能早于 1900-01-01。");
                    }
                }

                if (confidenceRatio.HasValue)
                {
                    if (string.IsNullOrWhiteSpace(row.Total))
                    {
                        throw new InvalidOperationException("请填写检验总数。");
                    }

                    if (string.IsNullOrWhiteSpace(row.Defective))
                    {
                        throw new InvalidOperationException("请填写不良件数。");
                    }

                    object? targetArg = string.IsNullOrWhiteSpace(row.Target) ? null : row.Target;
                    DppmBatchResult result = CalculateBatch(
                        row.Total,
                        row.Defective,
                        confidenceRatio.Value,
                        targetArg,
                        oneSidedOnly: true);

                    row.Rate = result.Rate;
                    row.Dppm = result.Dppm;
                    row.UpperOne = result.UpperOne;
                    row.PointVerdict = result.PointVerdict;

                    switch (row.PointVerdict)
                    {
                        case "达标":
                            state = "Pass";
                            verdictText = "合格";
                            break;
                        case "未达标":
                            state = "Fail";
                            verdictText = "超标";
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                errorText = ex.Message;
            }

            row.Error = errorText;
            row.VerdictState = state;
            row.VerdictText = verdictText;
        }

        public DppmSummaryResult Summarize(IEnumerable<DppmBatchRow> rows, decimal confidenceRatio)
        {
            if (rows == null)
            {
                throw new ArgumentNullException(nameof(rows));
            }

            long total = 0L;
            long defective = 0L;
            int index = 0;
            int rated = 0;
            int passed = 0;
            bool modelWarning = false;

            foreach (DppmBatchRow row in rows)
            {
                index++;
                if (!string.IsNullOrEmpty(row.Error))
                {
                    return new DppmSummaryResult
                    {
                        Total = total,
                        Defective = defective,
                        Error = $"第 {index} 批：{row.Error}",
                        ModelWarning = modelWarning
                    };
                }

                total += (long)ParseDecimal(row.Total, "检验总数");
                defective += (long)ParseDecimal(row.Defective, "不良件数");

                if (string.Equals(row.PointVerdict, "达标", StringComparison.Ordinal) ||
                    string.Equals(row.PointVerdict, "未达标", StringComparison.Ordinal))
                {
                    rated++;
                }

                if (string.Equals(row.PointVerdict, "达标", StringComparison.Ordinal))
                {
                    passed++;
                }

                if (row.UpperOne.HasValue && row.UpperOne.Value > 1_000_000.0)
                {
                    modelWarning = true;
                }
            }

            if (index == 0)
            {
                return new DppmSummaryResult();
            }

            double? passRate = rated > 0 ? passed / (double)rated : null;
            double rate = defective / (double)total;
            double dppm = rate * 1_000_000.0;
            double? upperOne = null;
            string error = string.Empty;

            if (total <= 1_000_000_000_000L)
            {
                try
                {
                    upperOne = CalculateBatch(total, defective, confidenceRatio, target: null, oneSidedOnly: true).UpperOne;
                    if (upperOne.Value > 1_000_000.0)
                    {
                        modelWarning = true;
                    }
                }
                catch (Exception ex)
                {
                    error = "无法计算累计单侧上限：" + ex.Message;
                }
            }

            return new DppmSummaryResult
            {
                Total = total,
                Defective = defective,
                Rate = rate,
                Dppm = dppm,
                UpperOne = upperOne,
                PassRate = passRate,
                Batches = index,
                Rated = rated,
                Passed = passed,
                Error = error,
                ModelWarning = modelWarning
            };
        }

        private static bool TestPointLimit(long total, long defective, decimal target)
        {
            decimal observed = (decimal)defective * 1_000_000m;
            decimal allowed = target * (decimal)total;
            if (observed != allowed)
            {
                return observed < allowed;
            }

            // Decimal multiplication itself can round to equality. Resolve ties with the
            // original decimal significand and an exact scaled integer cross product.
            int[] bits = decimal.GetBits(target);
            BigInteger numerator = BigInteger.Zero;
            for (int i = 2; i >= 0; i--)
            {
                numerator = (numerator << 32) + ((uint)bits[i]);
            }

            int scale = (bits[3] >> 16) & 0xFF;
            return (new BigInteger(defective) * 1_000_000 * BigInteger.Pow(10, scale)) <= (numerator * total);
        }

        private static double GetGammaPanel(double from, double to, double a, double root, double peak)
        {
            double half = 0.5 * (to - from);
            double center = from + half;
            double sum = 0.0;
            for (int i = 0; i < 16; i++)
            {
                double z = center + half * GaussNodes[i];
                double t = z / root;
                double diff;
                // log(1+t)-t. A short polynomial avoids cancellation at large shape.
                if (Math.Abs(t) < 0.05)
                {
                    diff = t * t * (-0.5 + t * (0.3333333333333333 + t * (-0.25 + t * (0.2 + t *
                        (-0.1666666666666667 + t * (0.1428571428571429 + t * (-0.125 + t *
                        (0.1111111111111111 + t * (-0.1 + t * (0.09090909090909091 - t / 12.0))))))))));
                }
                else if (t < -0.5)
                {
                    diff = Math.Log((root + z) / root) - t;
                }
                else
                {
                    diff = Math.Log(1.0 + t) - t;
                }

                sum += GaussWeights[i] * Math.Exp((a - 1.0) * diff - t);
            }

            return half * peak * sum;
        }

        private static double GetGammaQuantile(double a, double probability, bool rightTail)
        {
            if (a == 1.0)
            {
                if (rightTail)
                {
                    return -Math.Log(probability);
                }

                double q = 1.0 - probability;
                // Correct the rounding in 1-p when p is small (log1p equivalent).
                return -Math.Log(q) * (probability / (1.0 - q));
            }

            // z = (x-a)/sqrt(a). Compute the standardized density at z=0 without
            // subtracting large log-gamma terms. The Stirling remainder here is < 2e-18.
            double root = Math.Sqrt(a);
            double peak;
            if (a >= 16.0)
            {
                double v = 1.0 / a;
                double v2 = v * v;
                double correction = v * (1.0 / 12.0 + v2 * (-1.0 / 360.0 + v2 * (1.0 / 1260.0 + v2 *
                    (-1.0 / 1680.0 + v2 * (1.0 / 1188.0 - v2 * (691.0 / 360360.0))))));
                peak = 0.3989422804014327 * Math.Exp(-correction);
            }
            else
            {
                // a is an integer; the scaled density at x=a uses (a-1)!.
                double factorial = 1.0;
                for (int i = 2; i < a; i++)
                {
                    factorial *= i;
                }

                peak = root * Math.Pow(a, a - 1.0) * Math.Exp(-a) / factorial;
            }

            // Gamma Chernoff bounds: beyond the left and right integration limits
            // the omitted probability is at most exp(-72) and exp(-64), respectively.
            double left = -Math.Min(root, 12.0);
            double right = Math.Sqrt(128.0) + 64.0 / root;
            double remaining = probability;
            double edge;
            double step;
            double end;
            // From the requested tail inward, integrate complete panels only once.
            if (rightTail)
            {
                edge = right;
                step = -1.0;
                end = left;
            }
            else
            {
                edge = left;
                step = 1.0;
                end = right;
            }

            while (edge != end)
            {
                double next = rightTail ? Math.Max(end, edge + step) : Math.Min(end, edge + step);
                double lo = Math.Min(edge, next);
                double hi = Math.Max(edge, next);
                double mass = GetGammaPanel(lo, hi, a, root, peak);
                if (mass >= remaining)
                {
                    for (int i = 0; i < 64; i++)
                    {
                        double mid = lo + 0.5 * (hi - lo);
                        double x = mid < -0.5 * root ? (root + mid) * root : a + root * mid;
                        if (hi - lo <= 8.0e-15 * Math.Min(1.0, x / root) || mid == lo || mid == hi)
                        {
                            return x;
                        }

                        if (rightTail)
                        {
                            mass = GetGammaPanel(mid, hi, a, root, peak);
                            if (mass < remaining)
                            {
                                hi = mid;
                                remaining -= mass;
                            }
                            else
                            {
                                lo = mid;
                            }
                        }
                        else
                        {
                            mass = GetGammaPanel(lo, mid, a, root, peak);
                            if (mass < remaining)
                            {
                                lo = mid;
                                remaining -= mass;
                            }
                            else
                            {
                                hi = mid;
                            }
                        }
                    }

                    break;
                }

                remaining -= mass;
                edge = next;
            }

            throw new InvalidOperationException("置信区间计算未收敛。");
        }
    }
}
