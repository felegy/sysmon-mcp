using SysMon.Monitor;

namespace SysMon.Tests.Monitor;

public sealed class ThresholdsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_input_gives_defaults_and_no_errors(string? spec)
    {
        var (value, errors) = Thresholds.Parse(spec);
        Assert.Equal(Thresholds.Default, value);
        Assert.Empty(errors);
    }

    [Fact]
    public void Defaults_match_the_spec()
    {
        var d = Thresholds.Default;
        Assert.Equal([20, 10, 15, 20, 10], [d.RamWarnPct, d.RamCritPct, d.SwapWarnPct, d.PsiSomeWarn, d.PsiFullCrit]);
    }

    [Fact]
    public void Parses_all_keys_with_whitespace()
    {
        var (v, errors) = Thresholds.Parse(" ram_warn = 30 , ram_crit=5,swap_warn=25.5, psi_some_warn=40,psi_full_crit =12 ");
        Assert.Empty(errors);
        Assert.Equal(new Thresholds(30, 5, 25.5, 40, 12), v);
    }

    [Fact]
    public void Unknown_key_is_an_error_and_others_still_apply()
    {
        var (v, errors) = Thresholds.Parse("bogus=1,swap_warn=30");
        Assert.Single(errors);
        Assert.Contains("bogus", errors[0]);
        Assert.Equal(30, v.SwapWarnPct);
    }

    [Theory]
    [InlineData("swap_warn=abc")]
    [InlineData("swap_warn=")]
    [InlineData("swap_warn=NaN")]
    [InlineData("swap_warn=Infinity")]
    [InlineData("swap_warn=1e999")]
    public void Unparsable_or_non_finite_value_keeps_default(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Single(errors);
        Assert.Equal(15, v.SwapWarnPct);
    }

    [Theory]
    [InlineData("swap_warn=-1")]
    [InlineData("swap_warn=100.1")]
    public void Out_of_range_value_keeps_default(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Single(errors);
        Assert.Equal(15, v.SwapWarnPct);
    }

    [Theory]
    [InlineData("swap_warn=0", 0)]
    [InlineData("swap_warn=100", 100)]
    public void Range_bounds_are_inclusive(string spec, double expected)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Empty(errors);
        Assert.Equal(expected, v.SwapWarnPct);
    }

    [Fact]
    public void Missing_equals_is_an_error()
    {
        var (v, errors) = Thresholds.Parse("ram_warn");
        Assert.Single(errors);
        Assert.Equal(Thresholds.Default, v);
    }

    [Fact]
    public void Decimal_comma_is_not_accepted_in_invariant_culture()
    {
        var (_, errors) = Thresholds.Parse("swap_warn=1,5");
        Assert.Single(errors); // "swap_warn=1" is valid; "5" has no '='
        Assert.Contains("missing '='", errors[0]);
    }

    [Theory]
    [InlineData("ram_crit=25")]
    [InlineData("ram_crit=20")]
    [InlineData("ram_warn=5")]
    public void Inverted_ram_thresholds_reset_both_to_defaults(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Single(errors);
        Assert.Equal(20, v.RamWarnPct);
        Assert.Equal(10, v.RamCritPct);
    }

    [Fact]
    public void Inverted_ram_reset_keeps_other_valid_values()
    {
        var (v, errors) = Thresholds.Parse("ram_warn=5,ram_crit=8,psi_full_crit=33");
        Assert.Single(errors);
        Assert.Equal(20, v.RamWarnPct);
        Assert.Equal(33, v.PsiFullCrit);
    }

    [Fact]
    public void Garbage_never_throws()
    {
        var (v, errors) = Thresholds.Parse(",,=,=5,a=b=c,\t,ram_warn==");
        Assert.NotEmpty(errors);
        Assert.Equal(Thresholds.Default, v);
    }
}
