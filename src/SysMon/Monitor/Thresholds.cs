using System.Globalization;

namespace SysMon.Monitor;

public sealed record Thresholds(
    double RamWarnPct = 20,
    double RamCritPct = 10,
    double SwapWarnPct = 15,
    double PsiSomeWarn = 20,
    double PsiFullCrit = 10)
{
    public static Thresholds Default { get; } = new();

    /// <summary>
    /// Parses "ram_warn=20,ram_crit=10,swap_warn=15,psi_some_warn=20,psi_full_crit=10". Never throws: every bad item
    /// adds an error and keeps that key's default.
    /// </summary>
    public static (Thresholds Value, IReadOnlyList<string> Errors) Parse(string? spec)
    {
        var errors = new List<string>();
        var d = Default;
        if (string.IsNullOrWhiteSpace(spec)) return (d, errors);

        double ramWarn = d.RamWarnPct, ramCrit = d.RamCritPct, swapWarn = d.SwapWarnPct,
            psiSome = d.PsiSomeWarn, psiFull = d.PsiFullCrit;

        foreach (var raw in spec.Split(','))
        {
            var item = raw.Trim();
            if (item.Length == 0) continue;

            var eq = item.IndexOf('=');
            if (eq < 0)
            {
                errors.Add($"threshold '{item}': missing '='");
                continue;
            }

            var key = item[..eq].Trim();
            var text = item[(eq + 1)..].Trim();

            if (key is not ("ram_warn" or "ram_crit" or "swap_warn" or "psi_some_warn" or "psi_full_crit"))
            {
                errors.Add($"threshold '{key}': unknown key");
                continue;
            }

            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                || !double.IsFinite(value))
            {
                errors.Add($"threshold '{key}': '{text}' is not a finite number");
                continue;
            }

            if (value is < 0 or > 100)
            {
                errors.Add($"threshold '{key}': {text} is outside 0..100");
                continue;
            }

            switch (key)
            {
                case "ram_warn": ramWarn = value; break;
                case "ram_crit": ramCrit = value; break;
                case "swap_warn": swapWarn = value; break;
                case "psi_some_warn": psiSome = value; break;
                default: psiFull = value; break;
            }
        }

        if (ramCrit >= ramWarn)
        {
            errors.Add($"threshold ram_crit ({Fmt(ramCrit)}) must be below ram_warn ({Fmt(ramWarn)}); RAM thresholds reset to defaults");
            ramWarn = d.RamWarnPct;
            ramCrit = d.RamCritPct;
        }

        return (new Thresholds(ramWarn, ramCrit, swapWarn, psiSome, psiFull), errors);
    }

    internal static string Fmt(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}
