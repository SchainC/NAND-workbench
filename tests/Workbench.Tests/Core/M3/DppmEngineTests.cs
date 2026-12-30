using System;
using System.Collections.Generic;
using System.Diagnostics;
using Workbench.Core.Contracts;
using Workbench.Core.Dppm;
using Xunit;

namespace Workbench.Tests.Core.M3
{
    [Trait("Category", "Core")]
    public sealed class DppmEngineTests
    {
        private readonly DppmEngine _engine = new DppmEngine();

        private static void AssertNear(double expected, double? actual, double tolerance, string name)
        {
            Assert.True(actual.HasValue, $"{name}: expected value near {expected}, got null");
            double diff = Math.Abs(actual!.Value - expected);
            Assert.True(diff <= tolerance, $"{name}: expected [{expected}] +/- {tolerance}, got [{actual.Value}] (diff={diff})");
        }

        [Fact]
        public void CalculateBatch_MatchesReferenceSampleAndOneSidedOptimization()
        {
            DppmBatchResult b = _engine.CalculateBatch(301566, 48, 0.60, 500);
            AssertNear(0.000159169137104315, b.Rate, 1e-18, "sample rate as a ratio");
            AssertNear(159.169137104315, b.Dppm, 5e-12, "sample DPPM");
            AssertNear(139.582531302903, b.Lower, 5e-12, "sample lower");
            AssertNear(181.629685096023, b.Upper, 5e-12, "sample upper");
            AssertNear(167.309659948215, b.UpperOne, 5e-12, "sample one-sided upper");
            Assert.Equal("达标", b.PointVerdict);
            Assert.Equal("有把握达标", b.ConfidenceVerdict);
            Assert.False(b.ExceedsMillionWarning);

            DppmBatchResult one = _engine.CalculateBatch(" 301566 ", "48.0", " 0.60 ", target: null, oneSidedOnly: true);
            Assert.Equal(b.UpperOne, one.UpperOne);
            Assert.Null(one.Lower);
            Assert.Null(one.Upper);
            Assert.Null(one.PointVerdict);
            Assert.Null(one.ConfidenceVerdict);
        }

        [Theory]
        [InlineData(11L, 0L, 0.000001, 0.0, 63013.470960040483, 0.090909136363666667, 1e-9)]
        [InlineData(11L, 0L, 0.999999, 0.0, 1318968.8853203836, 1255955.5052694795, 1e-8)]
        [InlineData(1L, 1L, 0.000001, 693146.18056044531, 1678348.5858415227, 1414.880661479343, 3e-8)]
        [InlineData(19L, 1L, 0.999999, 0.026315796052633772, 916958.68487003752, 878337.9363610484, 1e-8)]
        [InlineData(97L, 97L, 0.6, 913699.27342648165, 1095048.0138606191, 1032900.3406766898, 1e-8)]
        [InlineData(1000000000000L, 15L, 0.000001, 0.000014668010967426852, 0.000015667934496433785, 0.000003523467839099154, 3e-19)]
        [InlineData(1000000000000L, 16L, 0.999999, 0.0000033379469491029333, 0.000045252247870137551, 0.000044191641198420648, 3e-19)]
        [InlineData(1000000000000L, 1000000000000L, 0.999999, 999995.10836916701, 1000004.8916471184, 1000004.7534325072, 5e-9)]
        [InlineData(1000000000000L, 999999999999L, 0.000001, 999999.99999741335, 1000000.0000009200, 999995.24658288952, 5e-9)]
        [InlineData(1000000000000L, 500000000000L, 0.6, 499999.40488382133, 500000.59511698423, 500000.17914414268, 5e-9)]
        public void CalculateBatch_MatchesAllExtremeAndAsymptoticFixtures(
            long total,
            long defective,
            double confidence,
            double expectedLower,
            double expectedUpper,
            double expectedUpperOne,
            double tolerance)
        {
            DppmBatchResult actual = _engine.CalculateBatch(total, defective, confidence);
            string label = $"{defective}/{total}, C={confidence}";
            AssertNear(expectedLower, actual.Lower, tolerance, label + " lower");
            AssertNear(expectedUpper, actual.Upper, tolerance, label + " upper");
            AssertNear(expectedUpperOne, actual.UpperOne, tolerance, label + " one-sided upper");
        }

        [Fact]
        public void CalculateBatch_HandlesTinyLeftTailRoundingAndVerdictEdgeCases()
        {
            AssertNear(0.090909136363666667, _engine.CalculateBatch(11, 0, 0.000001).UpperOne, 5e-17, "shape 1 tiny left tail");
            AssertNear(0.026315796052633772, _engine.CalculateBatch(19, 1, 0.999999).Lower, 1e-16, "shape 1 tiny lower bound");
            AssertNear(1.0003334861907853, _engine.CalculateBatch(1000, 2, 0.999999).Lower, 4e-13, "shape 2 tiny lower bound");

            DppmBatchResult all = _engine.CalculateBatch(97, 97, 0.6, 1_000_000);
            Assert.Equal(1.0, all.Rate);
            Assert.Equal("达标", all.PointVerdict);
            Assert.Equal("无法证明达标", all.ConfidenceVerdict);
            Assert.True(all.ExceedsMillionWarning);

            DppmBatchResult none = _engine.CalculateBatch(37, 0, 0.95, 0);
            Assert.Equal(0.0, none.Dppm);
            Assert.Equal("达标", none.PointVerdict);
            Assert.Equal("无法证明达标", none.ConfidenceVerdict);

            DppmBatchResult ordinary = _engine.CalculateBatch(12500, 5, 0.95, 400);
            Assert.Equal("达标", ordinary.PointVerdict);
            Assert.Equal("无法证明达标", ordinary.ConfidenceVerdict);

            DppmBatchResult below = _engine.CalculateBatch(12500, 5, 0.95, 399.999999);
            Assert.Equal(Math.Round(399.999999, 3), Math.Round(below.Dppm, 3));
            Assert.Equal("未达标", below.PointVerdict);

            // Two targets indistinguishable as doubles; exact BigInteger cross-product resolves them.
            const string lo = "123456.78901112345678901112345";
            const string hi = "123456.78901112345678901112346";
            Assert.Equal(
                double.Parse(lo, System.Globalization.CultureInfo.InvariantCulture),
                double.Parse(hi, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal("未达标", _engine.CalculateBatch(999_999_999_999L, 123_456_789_011L, 0.5, lo, oneSidedOnly: true).PointVerdict);
            Assert.Equal("达标", _engine.CalculateBatch(999_999_999_999L, 123_456_789_011L, 0.5, hi, oneSidedOnly: true).PointVerdict);

            Assert.Equal("临界，需复核", _engine.CalculateBatch(301566, 48, 0.6, "167.30965994821542333360534", oneSidedOnly: true).ConfidenceVerdict);
            Assert.Equal("无法证明达标", _engine.CalculateBatch(301566, 48, 0.6, 167.30965994, oneSidedOnly: true).ConfidenceVerdict);
            Assert.Equal("有把握达标", _engine.CalculateBatch(301566, 48, 0.6, 167.30965995, oneSidedOnly: true).ConfidenceVerdict);
        }

        [Fact]
        public void CalculateZeroDefectSample_MatchesDecimalPrecisionAndBoundaryRejections()
        {
            long sample60 = _engine.CalculateZeroDefectSample(500, 0.6);
            Assert.Equal(1833L, sample60);
            Assert.Equal(5992L, _engine.CalculateZeroDefectSample(500, 0.95));
            Assert.True(Math.Exp(-1833 * 0.0005) < 0.4 && Math.Exp(-1832 * 0.0005) > 0.4);
            Assert.Equal(1834L, _engine.CalculateZeroDefectSample("499.88583299190126005039606138", 0.6));
            Assert.Equal(1_000_000_000_000L, _engine.CalculateZeroDefectSample("1.0000005000003334e-12", 0.000001));
            Assert.Equal(1_000_000_000_000L, _engine.CalculateZeroDefectSample("1.0000005000004e-12", 0.000001));
            Assert.Equal(999_999_999_999L, _engine.CalculateZeroDefectSample("1.0000005000014e-12", 0.000001));

            Exception ex1 = Assert.Throws<InvalidOperationException>(() => _engine.CalculateZeroDefectSample("1.0000005000003333e-12", 0.000001));
            Assert.Contains("超过 10^12", ex1.Message);

            Exception ex2 = Assert.Throws<InvalidOperationException>(() => _engine.CalculateZeroDefectSample("1.0000005000003e-12", 0.000001));
            Assert.Contains("超过 10^12", ex2.Message);

            Exception ex3 = Assert.Throws<InvalidOperationException>(() => _engine.CalculateZeroDefectSample("693147.1805599453094172321215", 0.5));
            Assert.Contains("无法确认", ex3.Message);

            Exception ex4 = Assert.Throws<InvalidOperationException>(() => _engine.CalculateZeroDefectSample("476396.91579187152083130857684", 0.999999));
            Assert.Contains("无法确认", ex4.Message);

            Exception ex5 = Assert.Throws<InvalidOperationException>(() => _engine.CalculateZeroDefectSample(0, 0.6));
            Assert.Contains("大于 0", ex5.Message);
        }

        [Fact]
        public void Validation_RejectsMalformedOrRoundedInputs()
        {
            object?[] badTotals =
            {
                null, "", "  ", "1,000", "foo", "1.5", 1.5m,
                "999999999999.99999999999999999", true, 0, -1, 1_000_000_000_001L, double.PositiveInfinity
            };
            foreach (object? bad in badTotals)
            {
                Exception ex = Assert.Throws<InvalidOperationException>(() => _engine.CalculateBatch(bad, 0, 0.6));
                Assert.Contains("检验总数", ex.Message);
            }

            object?[] badDefects =
            {
                null, " ", 0.1, -1, 11, "1e-999", "0.00000000000000000000000000001", new[] { "0", "1" }
            };
            foreach (object? bad in badDefects)
            {
                Exception ex = Assert.Throws<InvalidOperationException>(() => _engine.CalculateBatch(10, bad, 0.6));
                Assert.Contains("不良件数", ex.Message);
            }

            object?[] badConfidences =
            {
                null, " ", double.NaN, 0, -1, 0.0000009, 0.9999991, 1, "60%"
            };
            foreach (object? bad in badConfidences)
            {
                Exception exBatch = Assert.Throws<InvalidOperationException>(() => _engine.CalculateBatch(10, 0, bad));
                Assert.Contains("置信水平", exBatch.Message);
                Exception exSample = Assert.Throws<InvalidOperationException>(() => _engine.CalculateZeroDefectSample(500, bad));
                Assert.Contains("置信水平", exSample.Message);
            }

            object?[] badTargets =
            {
                "", " ", -1, 1_000_000.001, "1,000", double.NegativeInfinity, "1000000.000000000000000000000001"
            };
            foreach (object? bad in badTargets)
            {
                Exception exBatch = Assert.Throws<InvalidOperationException>(() => _engine.CalculateBatch(10, 0, 0.6, bad));
                Assert.Contains("目标 DPPM", exBatch.Message);
                Exception exSample = Assert.Throws<InvalidOperationException>(() => _engine.CalculateZeroDefectSample(bad, 0.6));
                Assert.Contains("抽样目标 DPPM", exSample.Message);
            }

            Exception nullSampleTarget = Assert.Throws<InvalidOperationException>(() => _engine.CalculateZeroDefectSample(null, 0.6));
            Assert.Contains("抽样目标 DPPM", nullSampleTarget.Message);

            Assert.Equal(0.95m, _engine.ParseConfidencePercent("95"));
            Assert.Equal(0.000001m, _engine.ParseConfidencePercent("0.0001"));
            Assert.Throws<InvalidOperationException>(() => _engine.ParseConfidencePercent(" "));
            Assert.Throws<InvalidOperationException>(() => _engine.ParseConfidencePercent("100"));
            Assert.Throws<InvalidOperationException>(() => _engine.ParseConfidencePercent("0"));
        }

        [Fact]
        public void EvaluateRow_AndSummarize_ComputeTotalsPassRateAndWarnings()
        {
            var passRow = new DppmBatchRow { Date = "2025-07-06", Lot = "0001", Total = "10000", Defective = "2", Target = "500" };
            var failRow = new DppmBatchRow { Date = "2025-07-07", Lot = "0002", Total = "10000", Defective = "10", Target = "500" };
            var unratedRow = new DppmBatchRow { Date = "", Lot = "0003", Total = "5000", Defective = "0", Target = "" };
            var badDateRow = new DppmBatchRow { Date = "1899-12-31", Lot = "0004", Total = "100", Defective = "0" };

            _engine.EvaluateRow(passRow, 0.95m);
            _engine.EvaluateRow(failRow, 0.95m);
            _engine.EvaluateRow(unratedRow, 0.95m);
            _engine.EvaluateRow(badDateRow, 0.95m);

            Assert.Null(passRow.Error);
            Assert.Equal("Pass", passRow.VerdictState);
            Assert.Equal("合格", passRow.VerdictText);
            Assert.Equal("达标", passRow.PointVerdict);

            Assert.Null(failRow.Error);
            Assert.Equal("Fail", failRow.VerdictState);
            Assert.Equal("超标", failRow.VerdictText);
            Assert.Equal("未达标", failRow.PointVerdict);

            Assert.Null(unratedRow.Error);
            Assert.Equal("None", unratedRow.VerdictState);
            Assert.Equal("—", unratedRow.VerdictText);
            Assert.Null(unratedRow.PointVerdict);

            Assert.NotNull(badDateRow.Error);
            Assert.Contains("1900-01-01", badDateRow.Error);

            DppmSummaryResult summary = _engine.Summarize(new[] { passRow, failRow, unratedRow }, 0.95m);
            Assert.Equal(string.Empty, summary.Error);
            Assert.Equal(25000L, summary.Total);
            Assert.Equal(12L, summary.Defective);
            Assert.Equal(3, summary.Batches);
            Assert.Equal(2, summary.Rated);
            Assert.Equal(1, summary.Passed);
            Assert.Equal(0.5, summary.PassRate);
            AssertNear(12.0 / 25000.0, summary.Rate, 1e-18, "summary rate");
            AssertNear(480.0, summary.Dppm, 1e-12, "summary dppm");
            Assert.True(summary.UpperOne.HasValue && summary.UpperOne.Value > 480.0);
            Assert.False(summary.ModelWarning);

            DppmSummaryResult errSummary = _engine.Summarize(new[] { passRow, badDateRow }, 0.95m);
            Assert.StartsWith("第 2 批：", errSummary.Error);

            var tinyRow = new DppmBatchRow { Total = "1", Defective = "1" };
            _engine.EvaluateRow(tinyRow, 0.95m);
            DppmSummaryResult warningSummary = _engine.Summarize(new[] { tinyRow }, 0.95m);
            Assert.True(warningSummary.ModelWarning);

            DppmSummaryResult overLimit = _engine.Summarize(new[]
            {
                new DppmBatchRow { Total = "600000000000", Defective = "0" },
                new DppmBatchRow { Total = "600000000000", Defective = "0" }
            }, 0.95m);
            Assert.Equal(1_200_000_000_000L, overLimit.Total);
            Assert.Null(overLimit.UpperOne);
        }

        [Fact]
        public void Performance_TypicalExtremeAndOneSidedStayFast()
        {
            const int trials = 25;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < trials; i++) _engine.CalculateBatch(301566, 48, 0.6, 500);
            double ordinaryMs = sw.Elapsed.TotalMilliseconds / trials;

            sw.Restart();
            for (int i = 0; i < trials; i++) _engine.CalculateBatch(1_000_000_000_000L, 1_000_000_000_000L, 0.999999);
            double extremeMs = sw.Elapsed.TotalMilliseconds / trials;

            sw.Restart();
            for (int i = 0; i < trials; i++) _engine.CalculateBatch(301566, 48, 0.6, 500, oneSidedOnly: true);
            double oneMs = sw.Elapsed.TotalMilliseconds / trials;

            Assert.True(ordinaryMs < 100 && extremeMs < 100 && oneMs < 100,
                $"Mean timings exceeded 100ms: typical={ordinaryMs:F2}ms extreme={extremeMs:F2}ms one={oneMs:F2}ms");
        }
    }
}
