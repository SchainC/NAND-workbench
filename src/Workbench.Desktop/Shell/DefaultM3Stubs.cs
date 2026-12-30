using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Shell
{
    public sealed class DefaultDppmEngine : IDppmEngine
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly Regex NumberRegex = new Regex(
            @"^([+-]?)([0-9]*)(?:\.([0-9]*))?(?:[eE]([+-]?[0-9]+))?$",
            RegexOptions.CultureInvariant);

        private static readonly double[] Nodes =
        {
            -0.9894009349916499, -0.9445750230732326, -0.8656312023878318, -0.7554044083550030,
            -0.6178762444026437, -0.4580167776572274, -0.2816035507792589, -0.09501250983763744,
            0.09501250983763744, 0.2816035507792589, 0.4580167776572274, 0.6178762444026437,
            0.7554044083550030, 0.8656312023878318, 0.9445750230732326, 0.9894009349916499
        };

        private static readonly double[] Weights =
        {
            0.02715245941175409, 0.06225352393864789, 0.09515851168249278, 0.1246289712555339,
            0.1495959888165767, 0.1691565193950025, 0.1826034150449236, 0.1894506104550685,
            0.1894506104550685, 0.1826034150449236, 0.1691565193950025, 0.1495959888165767,
            0.1246289712555339, 0.09515851168249278, 0.06225352393864789, 0.02715245941175409
        };

        public decimal ParseDecimal(object? value, string label)
        {
            string text;
            if (value is string s)
            {
                text = s.Trim();
            }
            else if (value is double d)
            {
                text = d.ToString("R", Inv);
            }
            else if (value is float f)
            {
                text = f.ToString("R", Inv);
            }
            else if (value is decimal or long or ulong or int or uint or short or ushort or byte or sbyte)
            {
                text = Convert.ToString(value, Inv) ?? string.Empty;
            }
            else
            {
                throw new InvalidOperationException(label + " 必须为数字。");
            }

            Match match = NumberRegex.Match(text);
            if (!match.Success || (match.Groups[2].Value.Length == 0 && match.Groups[3].Value.Length == 0))
            {
                throw new InvalidOperationException(label + " 必须为数字。");
            }

            string fraction = match.Groups[3].Value;
            string digits = (match.Groups[2].Value + fraction).TrimStart('0');
            if (digits.Length == 0) return 0m;

            string significand = digits.TrimEnd('0');
            int exponent = 0;
            if (match.Groups[4].Success && !int.TryParse(match.Groups[4].Value, NumberStyles.Integer, Inv, out exponent))
            {
                throw new InvalidOperationException(label + " 超出支持的数值精度。");
            }

            long power = (long)exponent - fraction.Length + digits.Length - significand.Length;
            const string maxDigits = "79228162514264337593543950335";
            if (power < -28L ||
                Math.Max(power, 0L) + significand.Length > 29 ||
                (significand.Length == 29 && string.CompareOrdinal(significand, maxDigits) > 0))
            {
                throw new InvalidOperationException(label + " 超出支持的数值精度。");
            }

            if (!decimal.TryParse(text, NumberStyles.Float, Inv, out decimal number))
            {
                throw new InvalidOperationException(label + " 超出支持的数值范围。");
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
            decimal percent = ParseDecimal(percentText.Trim().TrimEnd('%'), "置信水平");
            return ParseConfidenceRatio(percent / 100m);
        }

        public DppmBatchResult CalculateBatch(
            object? total,
            object? defective,
            object? confidenceRatio,
            object? target = null,
            bool oneSidedOnly = false)
        {
            decimal nDec = ParseDecimal(total, "检验总数");
            if (nDec < 1m || nDec > 1000000000000m || nDec != decimal.Truncate(nDec))
            {
                throw new InvalidOperationException("检验总数须为 1 至 10^12 之间的整数。");
            }

            decimal dDec = ParseDecimal(defective, "不良件数");
            if (dDec < 0m || dDec > nDec || dDec != decimal.Truncate(dDec))
            {
                throw new InvalidOperationException("不良件数须为 0 至检验总数之间的整数。");
            }

            decimal c = ParseConfidenceRatio(confidenceRatio);
            bool hasTarget = target != null && !(target is string ts && string.IsNullOrWhiteSpace(ts));
            decimal t = 0m;
            if (hasTarget)
            {
                t = ParseDecimal(target, "目标 DPPM");
                if (t < 0m || t > 1000000m)
                {
                    throw new InvalidOperationException("目标 DPPM 须为 0 至 1,000,000。");
                }
            }

            long n = (long)nDec;
            long dCount = (long)dDec;
            double rate = (double)dCount / n;
            double scale = 1.0e6 / n;
            double shape = dCount + 1.0;
            double tail = (double)((1m - c) / 2m);

            double? lower = null;
            double? upper = null;
            if (!oneSidedOnly)
            {
                lower = 0.0;
                if (dCount != 0L) lower = GammaQuantile(dCount, tail, rightTail: false) * scale;
                upper = GammaQuantile(shape, tail, rightTail: true) * scale;
            }

            double oneQuantile = c <= 0.5m
                ? GammaQuantile(shape, (double)c, rightTail: false)
                : GammaQuantile(shape, (double)(1m - c), rightTail: true);
            double upperOne = oneQuantile * scale;

            string? pointVerdict = null;
            string? confidenceVerdict = null;
            if (hasTarget)
            {
                pointVerdict = TestPointLimit(n, dCount, t) ? "达标" : "未达标";
                double errorBound = 1.8e-15 * oneQuantile;
                if (shape > 1.0)
                {
                    double deviation = Math.Abs(oneQuantile - shape) / Math.Sqrt(shape);
                    errorBound += (1.0 + deviation) * 4.0e-15 * Math.Sqrt(shape);
                }
                double delta = (double)t - upperOne;
                if (Math.Abs(delta) <= errorBound * scale) confidenceVerdict = "临界，需复核";
                else if (delta > 0.0) confidenceVerdict = "有把握达标";
                else confidenceVerdict = "无法证明达标";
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
            if (t <= 0m || t > 1000000m)
            {
                throw new InvalidOperationException("抽样目标 DPPM 须大于 0 且不超过 1,000,000。");
            }

            decimal c = ParseConfidenceRatio(confidenceRatio);
            decimal q = 1m - c;
            decimal log = 0m;
            decimal uncertainty;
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
                log *= 1000000m;
                uncertainty = 0.00000000000000000002m;
            }
            else
            {
                decimal term = c * 1000000m;
                for (int i = 1; i <= 9 && term != 0m; i++)
                {
                    log += term / i;
                    term *= c;
                }
                uncertainty = 0.000000000000000000000000005m;
            }

            decimal required = log;
            if (t * 1000000000000m < required - uncertainty)
            {
                throw new InvalidOperationException("零不良抽样所需件数超过 10^12。");
            }
            if (t * 1000000000000m <= required + uncertainty)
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
            if (row == null) throw new ArgumentNullException(nameof(row));
            row.Rate = null;
            row.Dppm = null;
            row.UpperOne = null;
            row.PointVerdict = null;
            row.VerdictState = "None";
            row.VerdictText = "—";
            row.Error = null;

            try
            {
                string dateText = row.Date ?? string.Empty;
                if (dateText.Trim().Length > 0)
                {
                    if (!DateTime.TryParseExact(dateText.Trim(), "yyyy-MM-dd", Inv, DateTimeStyles.None, out DateTime parsed) || parsed.Year < 1900)
                    {
                        throw new InvalidOperationException("日期须为 yyyy-MM-dd，且不能早于 1900-01-01。");
                    }
                }

                if (confidenceRatio.HasValue)
                {
                    object? targetArg = string.IsNullOrWhiteSpace(row.Target) ? null : row.Target.Trim();
                    DppmBatchResult result = CalculateBatch(row.Total, row.Defective, confidenceRatio.Value, targetArg, oneSidedOnly: true);
                    row.Rate = result.Rate;
                    row.Dppm = result.Dppm;
                    row.UpperOne = result.UpperOne;
                    row.PointVerdict = result.PointVerdict;
                    if (result.PointVerdict == "达标")
                    {
                        row.VerdictState = "Pass";
                        row.VerdictText = "合格";
                    }
                    else if (result.PointVerdict == "未达标")
                    {
                        row.VerdictState = "Fail";
                        row.VerdictText = "超标";
                    }
                }
            }
            catch (Exception ex)
            {
                row.Error = ex.Message;
            }
        }

        public DppmSummaryResult Summarize(IEnumerable<DppmBatchRow> rows, decimal confidenceRatio)
        {
            long total = 0L;
            long defective = 0L;
            int index = 0;
            int rated = 0;
            int passed = 0;
            bool modelWarning = false;
            string error = string.Empty;

            foreach (DppmBatchRow row in rows ?? Enumerable.Empty<DppmBatchRow>())
            {
                index++;
                if (!string.IsNullOrEmpty(row.Error))
                {
                    error = string.Format(Inv, "第 {0} 批：{1}", index, row.Error);
                    return new DppmSummaryResult { Error = error, Batches = index };
                }

                if (decimal.TryParse(row.Total, NumberStyles.Float, Inv, out decimal tVal) && tVal <= long.MaxValue)
                    total += (long)tVal;
                if (decimal.TryParse(row.Defective, NumberStyles.Float, Inv, out decimal dVal) && dVal <= long.MaxValue)
                    defective += (long)dVal;

                if (row.PointVerdict == "达标" || row.PointVerdict == "未达标") rated++;
                if (row.PointVerdict == "达标") passed++;
                if (row.UpperOne.HasValue && row.UpperOne.Value > 1000000.0) modelWarning = true;
            }

            if (index == 0)
            {
                return new DppmSummaryResult();
            }

            double? rate = total > 0L ? defective / (double)total : (double?)null;
            double? dppm = rate.HasValue ? rate.Value * 1000000.0 : (double?)null;
            double? upperOne = null;
            double? passRate = rated > 0 ? passed / (double)rated : (double?)null;

            if (total <= 1000000000000L && total >= 1L)
            {
                try
                {
                    DppmBatchResult res = CalculateBatch(total, defective, confidenceRatio, null, oneSidedOnly: true);
                    upperOne = res.UpperOne;
                    if (upperOne.Value > 1000000.0) modelWarning = true;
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
            decimal observed = defective * 1000000m;
            decimal allowed = target * total;
            if (observed != allowed) return observed < allowed;

            int[] bits = decimal.GetBits(target);
            BigInteger numerator = BigInteger.Zero;
            for (int i = 2; i >= 0; i--)
            {
                numerator = (numerator << 32) + (long)((uint)bits[i]);
            }
            int scale = (bits[3] >> 16) & 255;
            BigInteger lhs = (BigInteger)defective * 1000000 * BigInteger.Pow(10, scale);
            BigInteger rhs = numerator * total;
            return lhs <= rhs;
        }

        private static double GammaPanel(double from, double to, double a, double root, double peak)
        {
            double half = 0.5 * (to - from);
            double center = from + half;
            double sum = 0.0;
            for (int i = 0; i < 16; i++)
            {
                double z = center + half * Nodes[i];
                double t = z / root;
                double diff;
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
                sum += Weights[i] * Math.Exp((a - 1.0) * diff - t);
            }
            return half * peak * sum;
        }

        private static double GammaQuantile(double a, double probability, bool rightTail)
        {
            if (a == 1.0)
            {
                if (rightTail) return -Math.Log(probability);
                double q = 1.0 - probability;
                return -Math.Log(q) * (probability / (1.0 - q));
            }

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
                double factorial = 1.0;
                for (int i = 2; i < a; i++) factorial *= i;
                peak = root * Math.Pow(a, a - 1.0) * Math.Exp(-a) / factorial;
            }

            double left = -Math.Min(root, 12.0);
            double right = Math.Sqrt(128.0) + 64.0 / root;
            double remaining = probability;
            double edge = rightTail ? right : left;
            double step = rightTail ? -1.0 : 1.0;
            double end = rightTail ? left : right;

            while (edge != end)
            {
                double next = rightTail ? Math.Max(end, edge + step) : Math.Min(end, edge + step);
                double lo = Math.Min(edge, next);
                double hi = Math.Max(edge, next);
                double mass = GammaPanel(lo, hi, a, root, peak);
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
                            mass = GammaPanel(mid, hi, a, root, peak);
                            if (mass < remaining) { hi = mid; remaining -= mass; }
                            else { lo = mid; }
                        }
                        else
                        {
                            mass = GammaPanel(lo, mid, a, root, peak);
                            if (mass < remaining) { lo = mid; remaining -= mass; }
                            else { hi = mid; }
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

    public sealed class DefaultDppmWorkbookStore : IDppmWorkbookStore
    {
        private const string FormatMarker = "wb-dppm-stub-v1";

        private sealed class WorkbookDocument
        {
            public string Format { get; set; } = FormatMarker;
            public decimal Confidence { get; set; } = 0.95m;
            public List<DppmBatchRow>? Rows { get; set; }
        }

        public DppmWorkbookData Read(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("文件路径不能为空。");
            string text = File.ReadAllText(path, Encoding.UTF8);
            WorkbookDocument? doc;
            try
            {
                doc = JsonSerializer.Deserialize<WorkbookDocument>(text);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("无法解析工作簿：" + ex.Message, ex);
            }

            if (doc == null || doc.Rows == null)
            {
                throw new InvalidOperationException("工作簿内容为空或格式不正确。");
            }

            bool owned = string.Equals(doc.Format, FormatMarker, StringComparison.Ordinal);
            var rows = new System.Collections.ObjectModel.ObservableCollection<DppmBatchRow>();
            foreach (DppmBatchRow row in doc.Rows)
            {
                rows.Add(row.Clone());
            }

            return new DppmWorkbookData
            {
                Confidence = doc.Confidence > 0m ? doc.Confidence : 0.95m,
                Rows = rows,
                IsOwned = owned
            };
        }

        public void Write(
            string path,
            decimal confidenceRatio,
            IEnumerable<DppmBatchRow> rows,
            DppmSummaryResult? summary = null,
            bool replace = false)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("文件路径不能为空。");
            string fullPath = Path.GetFullPath(path);
            if (!replace && File.Exists(fullPath))
            {
                throw new IOException("文件已存在：" + fullPath);
            }

            var doc = new WorkbookDocument
            {
                Format = FormatMarker,
                Confidence = confidenceRatio,
                Rows = (rows ?? Enumerable.Empty<DppmBatchRow>()).Select(r => r.Clone()).ToList()
            };

            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(fullPath, json, new UTF8Encoding(false));
        }
    }

    public sealed class DefaultNandPlanParser : INandPlanParser
    {
        public NandPlanModel ParsePlan(string path, byte[]? bytes = null, string? sha256 = null)
        {
            byte[] raw = bytes ?? File.ReadAllBytes(path);
            string hash = sha256 ?? Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
            string name = Path.GetFileNameWithoutExtension(path ?? string.Empty);
            return new NandPlanModel
            {
                Path = path ?? string.Empty,
                Name = name,
                Title = name,
                Sha256 = hash,
                Steps = new List<NandPlanStep>()
            };
        }
    }

    public sealed class DefaultNandSessionParser : INandSessionParser
    {
        public NandSessionHeader ReadHeader(string path)
        {
            var info = new FileInfo(path);
            string? script = null;
            if (info.DirectoryName != null)
            {
                string candidate = Path.Combine(info.DirectoryName, "script.txt");
                if (File.Exists(candidate)) script = candidate;
            }

            return new NandSessionHeader
            {
                Path = info.FullName,
                Name = info.Name,
                Dir = info.DirectoryName ?? string.Empty,
                Script = script,
                Die = ExtractDie(info.Name)
            };
        }

        public NandSessionData ReadSession(string path)
        {
            var info = new FileInfo(path);
            return new NandSessionData
            {
                Path = info.FullName,
                Name = info.Name,
                Dir = info.DirectoryName ?? string.Empty,
                Length = info.Exists ? info.Length : 0L,
                LastWriteTime = info.Exists ? info.LastWriteTime : DateTime.MinValue,
                Script = null,
                Die = ExtractDie(info.Name)
            };
        }

        public string? FindSessionPlanPath(NandSessionHeader header, string? selectedPlanPath, string? planRoot = null)
        {
            if (!string.IsNullOrWhiteSpace(selectedPlanPath)) return selectedPlanPath;
            if (!string.IsNullOrWhiteSpace(header?.Dir) && Directory.Exists(header.Dir))
            {
                string[] jsonFiles = Directory.GetFiles(header.Dir, "*.json", SearchOption.TopDirectoryOnly);
                if (jsonFiles.Length > 0) return jsonFiles[0];
            }
            if (!string.IsNullOrWhiteSpace(planRoot) && Directory.Exists(planRoot))
            {
                string[] rootFiles = Directory.GetFiles(planRoot, "*.json", SearchOption.TopDirectoryOnly);
                if (rootFiles.Length > 0) return rootFiles[0];
            }
            return null;
        }

        private static string? ExtractDie(string fileName)
        {
            Match m = Regex.Match(fileName ?? string.Empty, @"(?:die|Die)[_-]?([A-Za-z0-9]+)", RegexOptions.CultureInvariant);
            return m.Success ? m.Groups[1].Value : null;
        }
    }

    public sealed class DefaultNandTimingEngine : INandTimingEngine
    {
        private readonly INandPlanParser _planParser;
        private readonly INandSessionParser _sessionParser;

        public DefaultNandTimingEngine()
            : this(new DefaultNandPlanParser(), new DefaultNandSessionParser())
        {
        }

        public DefaultNandTimingEngine(INandPlanParser planParser, INandSessionParser sessionParser)
        {
            _planParser = planParser ?? throw new ArgumentNullException(nameof(planParser));
            _sessionParser = sessionParser ?? throw new ArgumentNullException(nameof(sessionParser));
        }

        public NandTimingResult CalculateTiming(
            NandPlanModel plan,
            IReadOnlyList<NandSegmentInput> segments,
            DateTime now,
            IReadOnlyDictionary<string, double>? estimates = null,
            string? flowCode = null,
            double externalWaitMinutes = 0.0,
            string externalWaitLabel = "计划等待")
        {
            plan ??= new NandPlanModel();
            segments ??= Array.Empty<NandSegmentInput>();

            DateTime? firstTime = segments.Select(s => s.Session.FirstEventTime).Where(t => t.HasValue).OrderBy(t => t).FirstOrDefault();
            DateTime? lastTime = segments.Select(s => s.Session.LastEventTime ?? s.Session.FirstEventTime).Where(t => t.HasValue).OrderByDescending(t => t).FirstOrDefault();
            string die = segments.Select(s => s.Session.Die).FirstOrDefault(d => !string.IsNullOrEmpty(d)) ?? "—";

            double observedSeconds = 0.0;
            if (firstTime.HasValue && lastTime.HasValue && lastTime.Value >= firstTime.Value)
            {
                observedSeconds = (lastTime.Value - firstTime.Value).TotalSeconds;
            }

            var stages = new List<NandStageTiming>();
            double remainingSeconds = 0.0;
            bool anyEstimated = false;
            foreach (NandPlanStep step in plan.Steps)
            {
                double? minutes = null;
                if (estimates != null)
                {
                    if (estimates.TryGetValue(step.Key, out double m)) minutes = m;
                    else if (!string.IsNullOrEmpty(step.Folder) && estimates.TryGetValue(step.Folder, out double fm)) minutes = fm;
                }

                double? fixedSeconds = step.FixedSeconds ?? (minutes.HasValue ? minutes.Value * 60.0 : (double?)null);
                string status = fixedSeconds.HasValue ? (minutes.HasValue ? "UserEstimate" : "Estimated") : "Unknown";
                double? rem = fixedSeconds;
                if (rem.HasValue) { remainingSeconds += rem.Value; anyEstimated = true; }

                stages.Add(new NandStageTiming
                {
                    Index = step.Index,
                    Key = step.Key,
                    Folder = step.Folder,
                    Kind = step.Kind,
                    Prefix = step.Prefix,
                    FixedSeconds = fixedSeconds,
                    RemainingSeconds = rem,
                    Status = status,
                    DelayMs = step.DelayMs
                });
            }

            if (plan.Steps.Count == 0)
            {
                foreach (double mins in estimates?.Values ?? Enumerable.Empty<double>())
                {
                    remainingSeconds += mins * 60.0;
                    anyEstimated = true;
                }
            }

            double externalSeconds = Math.Max(0.0, externalWaitMinutes) * 60.0;
            remainingSeconds += externalSeconds;
            bool complete = anyEstimated;
            DateTime reference = lastTime ?? now;
            DateTime? eta = complete ? reference.AddSeconds(remainingSeconds) : (DateTime?)null;
            DateTime? provisionalEta = !complete && anyEstimated ? reference.AddSeconds(remainingSeconds) : (DateTime?)null;
            var unknown = stages.Where(s => s.Status == "Unknown").Select(s => s.Folder).ToList();

            return new NandTimingResult
            {
                Die = die,
                Plan = plan.ToSnapshot(),
                Chain = segments.Select(s => new NandSegmentSnapshot
                {
                    Session = s.Session.ToSnapshot(),
                    Relation = s.Relation,
                    Plan = s.Plan?.ToSnapshot()
                }).ToList(),
                Stages = stages,
                Status = complete ? "Estimated" : (anyEstimated ? "Partial" : "Unknown"),
                Complete = complete,
                Eta = eta,
                ProvisionalEta = provisionalEta,
                ProvisionalSeconds = provisionalEta.HasValue ? remainingSeconds : (double?)null,
                KnownSeconds = observedSeconds,
                RemainingSeconds = complete ? remainingSeconds : (double?)null,
                ObservedSeconds = observedSeconds,
                WallSeconds = observedSeconds,
                ExternalWaitSeconds = externalSeconds,
                ExternalWaitLabel = externalWaitLabel,
                FirstEventTime = firstTime,
                LastEventTime = lastTime,
                LatestSessionName = segments.Count > 0 ? segments[segments.Count - 1].Session.Name : string.Empty,
                Flow = string.IsNullOrEmpty(flowCode) ? GetFlowCode(segments.FirstOrDefault()?.Session.Script ?? string.Empty) : flowCode!,
                FlowName = GetFlowName(string.IsNullOrEmpty(flowCode) ? "Generic" : flowCode!),
                Unknown = unknown,
                ParseTrusted = true
            };
        }

        public Task<List<NandChainResult>> CalculateChainsAsync(
            IReadOnlyList<NandChainWorkItem> chains,
            DateTime now,
            CancellationToken cancellationToken = default)
        {
            var results = new List<NandChainResult>();
            foreach (NandChainWorkItem item in chains ?? Array.Empty<NandChainWorkItem>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var inputs = new List<NandSegmentInput>();
                    NandPlanModel? mainPlan = null;
                    if (!string.IsNullOrWhiteSpace(item.SelectedJsonPath))
                    {
                        mainPlan = _planParser.ParsePlan(item.SelectedJsonPath);
                    }

                    foreach (NandChainSegmentSpec spec in item.Segments)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        NandSessionData session = _sessionParser.ReadSession(spec.SessionPath);
                        NandPlanModel? segPlan = mainPlan;
                        if (segPlan == null && !string.IsNullOrWhiteSpace(spec.JsonPath))
                        {
                            segPlan = _planParser.ParsePlan(spec.JsonPath);
                        }
                        if (mainPlan == null) mainPlan = segPlan;

                        inputs.Add(new NandSegmentInput
                        {
                            Session = session,
                            Relation = spec.Relation,
                            Plan = segPlan
                        });
                    }

                    mainPlan ??= new NandPlanModel();
                    NandTimingResult timing = CalculateTiming(
                        mainPlan,
                        inputs,
                        now,
                        item.Estimates?.Minutes,
                        externalWaitMinutes: item.ExternalWaitMinutes);

                    results.Add(new NandChainResult
                    {
                        ChainId = item.ChainId,
                        Timing = timing,
                        MainPlan = mainPlan.ToSnapshot()
                    });
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    results.Add(new NandChainResult
                    {
                        ChainId = item.ChainId,
                        Error = ex.Message
                    });
                }
            }

            return Task.FromResult(results);
        }

        public string FormatDuration(double? seconds)
        {
            if (!seconds.HasValue || double.IsNaN(seconds.Value) || double.IsInfinity(seconds.Value)) return "—";
            double value = Math.Max(0.0, seconds.Value);
            if (value < 60.0) return string.Format(CultureInfo.InvariantCulture, "{0:F0} 秒", Math.Round(value));
            double minutes = value / 60.0;
            if (minutes < 60.0) return string.Format(CultureInfo.InvariantCulture, "{0:F1} 分", minutes);
            double hours = minutes / 60.0;
            if (hours < 48.0) return string.Format(CultureInfo.InvariantCulture, "{0:F2} 小时", hours);
            return string.Format(CultureInfo.InvariantCulture, "{0:F1} 天", hours / 24.0);
        }

        public string FormatTime(DateTime? time, bool includeSeconds = false)
        {
            if (!time.HasValue) return "—";
            DateTime local = time.Value.Kind == DateTimeKind.Utc ? time.Value.ToLocalTime() : time.Value;
            return local.ToString(includeSeconds ? "MM-dd HH:mm:ss" : "MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        public string GetFlowCode(string text)
        {
            string value = text ?? string.Empty;
            if (value.IndexOf("Burn", StringComparison.OrdinalIgnoreCase) >= 0 || value.Contains("烧机")) return "BurnIn";
            if (value.IndexOf("Cycle", StringComparison.OrdinalIgnoreCase) >= 0) return "Cycle";
            return "Generic";
        }

        public string GetFlowName(string flowCode)
        {
            return (flowCode ?? string.Empty) switch
            {
                "BurnIn" => "烧机流程",
                "Cycle" => "循环流程",
                _ => "通用脚本"
            };
        }
    }

    public sealed class DefaultNandFolderScanner : INandFolderScanner
    {
        private readonly INandSessionParser _sessionParser;

        public DefaultNandFolderScanner()
            : this(new DefaultNandSessionParser())
        {
        }

        public DefaultNandFolderScanner(INandSessionParser sessionParser)
        {
            _sessionParser = sessionParser ?? throw new ArgumentNullException(nameof(sessionParser));
        }

        public Task<NandFolderScanResult> ScanFolderAsync(
            string folderPath,
            IEnumerable<string>? existingPaths,
            string? selectedJsonPath,
            string? planRoot,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (existingPaths != null)
                {
                    foreach (string p in existingPaths)
                    {
                        if (!string.IsNullOrWhiteSpace(p)) existing.Add(Path.GetFullPath(p));
                    }
                }

                var items = new List<NandImportedSegmentItem>();
                int scanned = 0;
                int skipped = 0;
                string? firstJson = null;

                if (!string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath))
                {
                    foreach (string file in Directory.EnumerateFiles(folderPath, "session*.dat", SearchOption.TopDirectoryOnly).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        scanned++;
                        string full = Path.GetFullPath(file);
                        if (existing.Contains(full))
                        {
                            skipped++;
                            continue;
                        }

                        string? die = null;
                        string? scriptName = null;
                        string? jsonPath = null;
                        string? headerError = null;
                        try
                        {
                            NandSessionHeader header = _sessionParser.ReadHeader(full);
                            die = header.Die;
                            scriptName = string.IsNullOrWhiteSpace(header.Script) ? null : Path.GetFileName(header.Script);
                            jsonPath = _sessionParser.FindSessionPlanPath(header, selectedJsonPath, planRoot);
                        }
                        catch (Exception ex)
                        {
                            headerError = ex.Message;
                        }

                        if (firstJson == null && jsonPath != null) firstJson = jsonPath;
                        items.Add(new NandImportedSegmentItem
                        {
                            SessionPath = full,
                            JsonPath = jsonPath,
                            Die = die,
                            ScriptName = scriptName,
                            HeaderError = headerError
                        });
                    }
                }

                return new NandFolderScanResult
                {
                    Items = items,
                    ScannedCount = scanned,
                    SkippedDuplicates = skipped,
                    FirstJsonPath = firstJson,
                    Cancelled = false
                };
            }, cancellationToken);
        }
    }

    public sealed class DefaultRemoteSourceService : IRemoteSourceService
    {
        public RemoteErrorInfo GetRemoteErrorInfo(Exception exception) =>
            new RemoteErrorInfo
            {
                Category = exception is UnauthorizedAccessException ? "AccessDenied" : "Unknown",
                Code = exception?.HResult ?? 0,
                Message = exception?.Message ?? "未知错误"
            };

        public bool TestTcpPort(string hostName, int port, int timeoutMs = 500) => false;

        public RemoteProbeResult TestSource(RemoteSessionSource source) =>
            new RemoteProbeResult { Ok = false, Category = "DefaultStub", Code = 0, Message = "默认存根不访问网络共享。" };

        public RemoteCredentialAction GetCredentialAction(string? user, string? password, bool allowEmptyPassword = false)
        {
            if (!string.IsNullOrWhiteSpace(user))
            {
                return string.IsNullOrEmpty(password) && !allowEmptyPassword
                    ? RemoteCredentialAction.ReuseSaved
                    : RemoteCredentialAction.Write;
            }
            return RemoteCredentialAction.CurrentIdentity;
        }

        public string[] GetCmdkeyArguments(string target, string user)
        {
            string args = string.IsNullOrWhiteSpace(user) ? $"/add:{target}" : $"/add:{target} /user:{user}";
            return new[] { $"/add:{target}", $"/user:{user}", "/pass:" };
        }

        public RemoteCredentialResult SetCredential(string target, string user, string password = "") =>
            new RemoteCredentialResult { Ok = false, Code = 0, Message = "默认存根不写入系统凭据。" };

        public void ClearSession(string hostName)
        {
        }

        public string GetRelativePath(string root, string fullPath)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(fullPath)) return string.Empty;
            string fullRoot = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(fullPath);
            if (full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) return full.Substring(fullRoot.Length);
            return full;
        }

        public string GetHostName(string? uncRoot)
        {
            if (string.IsNullOrWhiteSpace(uncRoot)) return string.Empty;
            string trimmed = uncRoot.Trim();
            Match m = Regex.Match(trimmed, @"^\\\\([^\\]+)", RegexOptions.CultureInvariant);
            if (m.Success) return m.Groups[1].Value;
            return trimmed.Split('\\', '/').FirstOrDefault(s => s.Length > 0) ?? string.Empty;
        }

        public string GetMirrorFolderName(RemoteSessionSource source)
        {
            string baseName = !string.IsNullOrWhiteSpace(source?.Name) ? source.Name.Trim() : GetHostName(source?.UncRoot);
            if (string.IsNullOrEmpty(baseName)) baseName = "source";
            string safe = Regex.Replace(baseName, @"[^A-Za-z0-9._\-\u4e00-\u9fa5]", "_", RegexOptions.CultureInvariant);
            string idPart = source != null && source.Id.Length >= 6 ? source.Id.Substring(0, 6) : "local";
            return safe + "_" + idPart;
        }

        public void MoveLegacyMirrorFolder(string mirrorRoot, string sourceId, string targetFolder)
        {
        }

        public string GetSessionTestComputer(string? path, WorkbenchStateModel state)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            string normalized = path.Replace('/', '\\');
            Match rdp = Regex.Match(normalized, @"\\_wb_rdp\\([^\\]+)", RegexOptions.CultureInvariant);
            if (rdp.Success) return rdp.Groups[1].Value;

            Match mirror = Regex.Match(normalized, @"\\_wb_remote\\([^\\]+)", RegexOptions.CultureInvariant);
            if (mirror.Success && state != null)
            {
                string folder = mirror.Groups[1].Value;
                foreach (RemoteSessionSource source in RemoteSessionSource.ReadFromSettings(state.Settings))
                {
                    if (string.Equals(GetMirrorFolderName(source), folder, StringComparison.OrdinalIgnoreCase))
                    {
                        return source.Name;
                    }
                }
            }
            return string.Empty;
        }

        public RemoteFileCopyResult CopyFileAtomic(string sourcePath, string destinationPath, byte[]? buffer = null)
        {
            throw new InvalidOperationException("默认存根不执行远程文件复制。");
        }

        public RemoteFileCopyResult CopyFileWithRetry(string sourcePath, string destinationPath, int retries = 2, byte[]? buffer = null) =>
            CopyFileAtomic(sourcePath, destinationPath, buffer);

        public RemoteMirrorResult RunMirror(string? root, WorkbenchStateModel state, DateTimeOffset now) =>
            new RemoteMirrorResult { Ok = true, CheckedAt = now.ToString("o", CultureInfo.InvariantCulture) };

        public string BuildRdpFileContent(string hostAddress, string driveLetter)
        {
            string host = (hostAddress ?? string.Empty).Trim();
            if (host.Length == 0) throw new InvalidOperationException("请填写测试机地址。");
            string drive = Regex.Replace((driveLetter ?? string.Empty).Trim(), @"[:\\\s]", string.Empty, RegexOptions.CultureInvariant).ToUpperInvariant();
            if (!Regex.IsMatch(drive, "^[A-Z]$", RegexOptions.CultureInvariant))
            {
                throw new InvalidOperationException("无效的映射盘符：" + (driveLetter ?? string.Empty));
            }

            return "screen mode id:i:2\r\n" +
                   "full address:s:" + host + "\r\n" +
                   "drivestoredirect:s:" + drive + ":\r\n" +
                   "redirectclipboard:i:1\r\n";
        }

        public string GetRdpTargetPath(string logRoot, string hostAddress, string driveLetter = "")
        {
            string fullRoot = Path.GetFullPath(logRoot).TrimEnd('\\', '/');
            Match m = Regex.Match(fullRoot, @"^([A-Za-z]):(?:\\(.*))?$", RegexOptions.CultureInvariant);
            string cleanDrive = Regex.Replace((driveLetter ?? string.Empty).Trim(), @"[:\\\s]", string.Empty, RegexOptions.CultureInvariant).ToUpperInvariant();
            string drive;
            string sub;
            if (m.Success)
            {
                drive = cleanDrive.Length > 0 ? cleanDrive : m.Groups[1].Value.ToUpperInvariant();
                sub = m.Groups[2].Success ? m.Groups[2].Value.Trim('\\', '/') : string.Empty;
            }
            else if (cleanDrive.Length > 0)
            {
                drive = cleanDrive;
                sub = fullRoot.TrimStart('\\', '/');
            }
            else
            {
                throw new InvalidOperationException("统一日志目录必须是带盘符的本地路径，或显式指定盘符。");
            }

            string alias = Regex.Replace((hostAddress ?? string.Empty).Trim(), @"[^A-Za-z0-9._-]", "_", RegexOptions.CultureInvariant).Trim('_');
            if (alias.Length == 0) alias = "tester";
            string result = @"\\tsclient\" + drive;
            if (sub.Length > 0) result += "\\" + sub;
            return result + @"\_wb_rdp\" + alias;
        }

        public string GetRdpRegisterCommand(
            string scriptPathOnTester,
            string sourceDirOnTester,
            string targetUncOnTester,
            int intervalSeconds = 60,
            int maxDepth = 3,
            int recentDays = 14)
        {
            string sPath = (scriptPathOnTester ?? string.Empty).Trim().Replace("'", "''");
            string src = (sourceDirOnTester ?? string.Empty).Trim().Replace("'", "''");
            string dst = (targetUncOnTester ?? string.Empty).Trim().Replace("'", "''");
            if (intervalSeconds < 5) intervalSeconds = 5;
            string argStr = $"-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{sPath}\" -SourceRoots \"{src}\" -TargetRoot \"{dst}\" -IntervalSeconds {intervalSeconds} -MaxDepth {maxDepth} -RecentDays {recentDays}";
            string argEsc = argStr.Replace("'", "''");
            return "$taskName = 'PersonalWorkbench_RdpSync'; " +
                   "$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '" + argEsc + "'; " +
                   "$trigger = New-ScheduledTaskTrigger -AtLogOn; " +
                   "Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Force | Out-Null; " +
                   "Start-ScheduledTask -TaskName $taskName";
        }

        public string GetRdpOnceCommand(string scriptPathOnTester, string sourceDirOnTester, string targetUncOnTester, int maxDepth = 3, int recentDays = 14)
        {
            string sPath = (scriptPathOnTester ?? string.Empty).Trim().Replace("'", "''");
            string src = (sourceDirOnTester ?? string.Empty).Trim().Replace("'", "''");
            string dst = (targetUncOnTester ?? string.Empty).Trim().Replace("'", "''");
            return $"& powershell.exe -NoProfile -ExecutionPolicy Bypass -File '{sPath}' -SourceRoots '{src}' -TargetRoot '{dst}' -MaxDepth {maxDepth} -RecentDays {recentDays} -RunOnce";
        }

        public string GetFileSignature(string path, bool probeOpenHandle = false)
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length.ToString(CultureInfo.InvariantCulture) + ":" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) : string.Empty;
        }

        public string GetPathKey(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            return Path.GetFullPath(path).TrimEnd('\\', '/').ToLowerInvariant();
        }
    }

    public sealed class DefaultSessionSyncService : ISessionSyncService
    {
        private readonly INandPlanParser _planParser;
        private readonly INandSessionParser _sessionParser;
        private readonly INandTimingEngine _timingEngine;
        private readonly IRemoteSourceService _remoteSourceService;

        public DefaultSessionSyncService()
            : this(new DefaultNandPlanParser(), new DefaultNandSessionParser(), new DefaultNandTimingEngine(), new DefaultRemoteSourceService())
        {
        }

        public DefaultSessionSyncService(
            INandPlanParser planParser,
            INandSessionParser sessionParser,
            INandTimingEngine timingEngine,
            IRemoteSourceService remoteSourceService)
        {
            _planParser = planParser ?? throw new ArgumentNullException(nameof(planParser));
            _sessionParser = sessionParser ?? throw new ArgumentNullException(nameof(sessionParser));
            _timingEngine = timingEngine ?? throw new ArgumentNullException(nameof(timingEngine));
            _remoteSourceService = remoteSourceService ?? throw new ArgumentNullException(nameof(remoteSourceService));
        }

        public string ComputeInputFingerprint(WorkbenchStateModel state, IReadOnlyList<string> roots, string? stateDir = null)
        {
            var sb = new StringBuilder();
            sb.Append(stateDir ?? string.Empty).Append('|');
            foreach (string root in roots ?? Array.Empty<string>()) sb.Append(root).Append(';');
            sb.Append('|');
            if (state != null)
            {
                foreach (TaskModel task in (state.Tasks ?? new List<TaskModel>()).OrderBy(t => t.Id, StringComparer.Ordinal))
                {
                    sb.Append(task.Id).Append(':').Append(task.Kind).Append(':').Append(task.Due).Append(':')
                      .Append(task.Binding?.PlanHash).Append(':').Append(task.Binding?.FirstSessionPath).Append(';');
                }
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public SyncCacheData? LoadSyncCache(string dir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir)) return null;
                string file = Path.Combine(dir, "sync-cache.json");
                if (!File.Exists(file)) return null;
                return JsonSerializer.Deserialize<SyncCacheData>(File.ReadAllText(file, Encoding.UTF8));
            }
            catch
            {
                return null;
            }
        }

        public bool SaveSyncCache(string dir, SyncCacheData? cache, string scope = "")
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir) || cache == null) return false;
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "sync-cache.json");
                File.WriteAllText(file, JsonSerializer.Serialize(cache), new UTF8Encoding(false));
                return true;
            }
            catch
            {
                return false;
            }
        }

        public SyncContinuationCheckResult CheckContinuationCandidate(
            TaskModel task,
            NandSessionData session,
            DateTimeOffset now,
            IDictionary<string, NandPlanModel>? planCache = null,
            IDictionary<string, NandSessionData>? parsedSessions = null) =>
            new SyncContinuationCheckResult { Ok = false, Reason = "默认存根不执行续段分析。" };

        public Task<SyncRoundResult> RunSyncRoundAsync(
            IReadOnlyList<string> roots,
            string stateDir,
            WorkbenchStateModel stateSnapshot,
            SyncCacheData cacheSnapshot,
            DateTimeOffset now,
            string sourceFingerprint,
            long generation,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new SyncRoundResult
            {
                Ok = true,
                CheckedAt = now.ToString("o", CultureInfo.InvariantCulture),
                Roots = new List<string>(roots ?? Array.Empty<string>()),
                StateDir = stateDir ?? string.Empty,
                SourceFingerprint = sourceFingerprint ?? string.Empty,
                Generation = generation,
                UpdatedCache = cacheSnapshot?.Clone() ?? new SyncCacheData()
            });
        }

        public SyncApplyResult ApplySyncRound(
            ITaskStateCoordinator coordinator,
            SyncRoundResult round,
            IReadOnlyList<string> currentRoots,
            string currentStateDir,
            string currentFingerprint,
            long currentGeneration,
            ref SyncCacheData activeCache,
            ref string? activeCacheScope,
            ref DateTimeOffset lastSyncSaveUtc)
        {
            if (coordinator == null) throw new ArgumentNullException(nameof(coordinator));
            if (round == null) throw new ArgumentNullException(nameof(round));

            bool fingerprintMismatch = !string.IsNullOrEmpty(round.SourceFingerprint) &&
                !string.Equals(round.SourceFingerprint, currentFingerprint, StringComparison.Ordinal);
            if (round.Generation != currentGeneration || fingerprintMismatch)
            {
                return new SyncApplyResult { IgnoredStale = true };
            }

            WorkbenchStateModel snapshot = coordinator.State.Clone();
            int updatedCount = 0;
            bool sourceStatusChanged = false;
            var notifications = new List<ReminderNotificationItem>();

            try
            {
                foreach (KeyValuePair<string, SyncTaskUpdate> kvp in round.TaskUpdates)
                {
                    TaskModel? task = coordinator.State.Tasks.FirstOrDefault(t => t.Id == kvp.Key);
                    if (task == null) continue;
                    SyncTaskUpdate u = kvp.Value;
                    if (u.Due != null) task.Due = u.Due;
                    if (u.LastAutoUpdate != null) task.LastAutoUpdate = u.LastAutoUpdate;
                    task.Binding ??= new TaskBindingModel();
                    NandBindingData data = NandBindingData.FromModel(task.Binding);
                    if (u.LastEventTime != null) data.LastEventTime = u.LastEventTime;
                    if (u.Eta != null) data.Eta = u.Eta;
                    if (u.EtaKind != null) data.EtaKind = u.EtaKind;
                    if (u.ProvisionalEta != null) data.ProvisionalEta = u.ProvisionalEta;
                    if (u.TimingVersion.HasValue) data.TimingVersion = u.TimingVersion;
                    if (u.UnknownStages != null) data.UnknownStages = new List<string>(u.UnknownStages);
                    if (u.KnownSeconds.HasValue) data.KnownSeconds = u.KnownSeconds;
                    if (u.ExternalWaitSeconds.HasValue) data.ExternalWaitSeconds = u.ExternalWaitSeconds;
                    data.ApplyTo(task.Binding);
                    updatedCount++;
                }

                foreach (KeyValuePair<string, SyncPendingUpdate> kvp in round.Pending)
                {
                    TaskModel? task = coordinator.State.Tasks.FirstOrDefault(t => t.Id == kvp.Key);
                    if (task == null) continue;
                    task.Binding ??= new TaskBindingModel();
                    NandBindingData data = NandBindingData.FromModel(task.Binding);
                    data.Pending = kvp.Value.Pending;
                    data.PendingSession = kvp.Value.PendingSession;
                    data.PendingConflict = kvp.Value.PendingConflict;
                    if (kvp.Value.Segments != null)
                    {
                        data.Segments = kvp.Value.Segments.Select(s => s.Clone()).ToList();
                    }
                    data.ApplyTo(task.Binding);
                }

                if (round.SourceResults.Count > 0)
                {
                    Dictionary<string, RemoteSourceSyncStatus> statuses = RemoteSourceSyncStatus.ReadFromSettings(coordinator.State.Settings);
                    foreach (RemoteSourceSyncStatus sr in round.SourceResults)
                    {
                        statuses[sr.SourceId] = sr;
                    }
                    RemoteSourceSyncStatus.WriteToSettings(coordinator.State.Settings, statuses);
                    sourceStatusChanged = true;
                }

                coordinator.State.LastSync = round.CheckedAt;
                coordinator.State.LastSyncOk = round.Ok;
                foreach (string note in round.Notes) coordinator.State.SyncMessages.Add(note);
                if (!string.IsNullOrWhiteSpace(round.Message)) coordinator.State.SyncMessages.Add(round.Message);
                coordinator.Save();
            }
            catch (Exception ex)
            {
                coordinator.State.Settings = snapshot.Settings.Clone();
                coordinator.State.Tasks = snapshot.Tasks.Select(t => t.Clone()).ToList();
                coordinator.State.LastSync = snapshot.LastSync;
                coordinator.State.LastSyncOk = snapshot.LastSyncOk;
                coordinator.State.SyncMessages = new List<string>(snapshot.SyncMessages);
                try { coordinator.Save(); } catch { }
                return new SyncApplyResult { SaveFailed = true, ErrorMessage = ex.Message };
            }

            if (round.UpdatedCache != null)
            {
                activeCache = round.UpdatedCache.Clone();
                activeCacheScope = currentStateDir;
                lastSyncSaveUtc = DateTimeOffset.Now;
            }

            foreach (SyncCompletedEvent completed in round.Completed)
            {
                notifications.Add(new ReminderNotificationItem
                {
                    TaskId = completed.TaskId,
                    Title = completed.Title,
                    TaskTitle = completed.Title,
                    Detail = completed.Status,
                    Status = completed.Status
                });
            }

            return new SyncApplyResult
            {
                TaskStateChanged = updatedCount > 0 || round.Completed.Count > 0,
                SourceStatusChanged = sourceStatusChanged,
                UpdatedTaskCount = updatedCount,
                CompletionNotifications = notifications
            };
        }
    }
}
