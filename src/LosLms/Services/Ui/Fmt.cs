using System.Globalization;

namespace LosLms.Services;

/// <summary>
/// The one way dates and money are written for people, on screen and in documents: 07/10/2026, 07/10/2026 15:04 and
/// ₹14,00,000 (paise only when there are any: ₹1,234.50). CSV exports, the partner API and Digio keep their own formats.
/// </summary>
public static class Fmt
{
    private static readonly CultureInfo India = CultureInfo.GetCultureInfo("en-IN");

    // Invariant on purpose: "/" in a .NET date format means "the culture's separator", which is "-" in en-IN.
    public static string ToDmy(this DateOnly d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
    public static string ToDmy(this DateTime d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
    public static string ToDmy(this DateTimeOffset d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
    public static string ToDmyHm(this DateTime d) => d.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads a typed date: day first, with or without separators (7/10/2026, 07-10-2026, 07102026). The year needs all four
    /// digits, so "26" is never guessed, and 1900 to 2100 catches a slip such as 0206.
    /// </summary>
    public static bool TryDmy(string? text, out DateOnly date) =>
        DateOnly.TryParseExact((text ?? "").Trim().Replace('-', '/').Replace('.', '/').Replace(' ', '/'), ["d/M/yyyy", "ddMMyyyy"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out date) && date.Year is >= 1900 and <= 2100;

    public static string Money(decimal amount)
    {
        var paise = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
        return (paise < 0 ? "-₹" : "₹") + Math.Abs(paise).ToString(paise == Math.Truncate(paise) ? "N0" : "N2", India);
    }

    /// <summary>For worked-out figures such as an EMI estimate, where paise would suggest accuracy that is not there.</summary>
    public static string WholeRupees(decimal amount) => Money(Math.Round(amount, MidpointRounding.AwayFromZero));
}
