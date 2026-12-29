using System;
using Workbench.Core.Bake;
using Workbench.Core.Contracts;
using Xunit;

namespace Workbench.Tests.Core.M2
{
    [Trait("Category", "Core")]
    public sealed class BakeEngineTests
    {
        private readonly BakeEngine _engine = new BakeEngine();

        [Fact]
        public void GetPresets_LoadsAllEightEmbeddedPresets()
        {
            var presets = _engine.GetPresets();
            Assert.Equal(8, presets.Count);

            BakePreset? p125 = _engine.FindPreset(125, "40°C，1 年");
            Assert.NotNull(p125);
            Assert.Equal(193, p125!.Minutes);
            Assert.Equal("3.21", p125.DecimalHours);

            BakePreset? p100 = _engine.FindPreset(100, "30°C，3 年");
            Assert.NotNull(p100);
            Assert.Equal(1192, p100!.Minutes);

            Assert.Null(_engine.FindPreset(999, "40°C，1 年"));
        }

        [Fact]
        public void CalculateEquivalentMinutes_MatchesArrheniusFormula()
        {
            double ea = 0.8;
            double fromC = 40.0;
            double toC = 125.0;
            double minutes = 365.0 * 1440.0;

            double expected = minutes * Math.Exp((ea / 8.617333262145e-5) * (1.0 / (toC + 273.15) - 1.0 / (fromC + 273.15)));
            double actual = _engine.CalculateEquivalentMinutes(minutes, fromC, toC, ea);

            Assert.Equal(expected, actual, precision: 10);
            Assert.Equal(minutes, _engine.CalculateEquivalentMinutes(minutes, 125.0, 125.0, ea), precision: 10);
        }

        [Fact]
        public void CalculateStage_HandlesCreditDeductionAndTailClamp()
        {
            var target = new BakeConditionSpec { TempC = 40, Duration = 1, Unit = "年" };
            var sameAsEq = new BakeConditionSpec
            {
                TempC = 125,
                Duration = _engine.CalculateEquivalentMinutes(525600, 40, 125, 0.8),
                Unit = "分钟"
            };

            BakeStageResult exactZero = _engine.CalculateStage(target, sameAsEq, 125, 0.8);
            Assert.Equal(0.0, exactZero.RemainingMinutes);
            Assert.Equal(0, exactZero.RoundedMinutes);

            var partialPrev = new BakeConditionSpec { TempC = 125, Duration = 1, Unit = "小时" };
            BakeStageResult partial = _engine.CalculateStage(target, partialPrev, 125, 0.8);
            Assert.True(partial.RemainingMinutes > 0);
            Assert.Equal((int)Math.Ceiling(partial.RemainingMinutes), partial.RoundedMinutes);
            Assert.Equal(60.0, partial.CreditedMinutes, precision: 10);
        }

        [Fact]
        public void CalculateDue_AddsMinutesCorrectly()
        {
            var putIn = new DateTimeOffset(2026, 12, 30, 8, 15, 0, TimeSpan.FromHours(8));
            Assert.Equal(putIn.AddMinutes(193), _engine.CalculateDue(putIn, 193));
        }

        [Fact]
        public void ValidationErrors_MatchSpec()
        {
            Assert.Equal(1.25, _engine.ParseNumber(" 1.25 ", "Ea "), precision: 12);
            Assert.Throws<FormatException>(() => _engine.ParseNumber("1,25", "Ea "));
            Assert.Throws<FormatException>(() => _engine.ParseNumber("NaN", "Ea "));
            Assert.Throws<FormatException>(() => _engine.ParseNumber("Infinity", "Ea "));

            Assert.Throws<ArgumentException>(() => _engine.ToMinutes(1, "周"));
            Assert.Throws<ArgumentOutOfRangeException>(() => _engine.ToMinutes(0, "小时"));
            Assert.Throws<ArgumentOutOfRangeException>(() => _engine.ToMinutes(-2, "分钟"));

            Assert.Throws<ArgumentOutOfRangeException>(() => _engine.CalculateEquivalentMinutes(10, -273.15, 125, 0.8));
            Assert.Throws<ArgumentOutOfRangeException>(() => _engine.CalculateEquivalentMinutes(10, 40, -300, 0.8));
            Assert.Throws<ArgumentOutOfRangeException>(() => _engine.CalculateEquivalentMinutes(10, 40, 125, 0));
            Assert.Throws<OverflowException>(() => _engine.CalculateEquivalentMinutes(1e300, 125, 25, 10.0));
        }

        [Theory]
        [InlineData("3", "13", true, 193, null)]
        [InlineData("0", "59", true, 59, null)]
        [InlineData("0", "0", false, 0, "烘烤时长必须大于零")]
        [InlineData("-1", "10", false, 0, "分钟范围 0–59，小时不能为负")]
        [InlineData("1", "60", false, 0, "分钟范围 0–59，小时不能为负")]
        [InlineData("1.5", "0", false, 0, "小时和分钟必须为整数")]
        [InlineData("1", "abc", false, 0, "小时和分钟必须为整数")]
        public void ParseDuration_MatchesConvertToBakeDuration(string hours, string minutes, bool expectedOk, int expectedMinutes, string? expectedError)
        {
            BakeDurationParseResult result = _engine.ParseDuration(hours, minutes);
            Assert.Equal(expectedOk, result.Ok);
            Assert.Equal(expectedMinutes, result.Minutes);
            Assert.Equal(expectedError, result.Error);
        }
    }
}
