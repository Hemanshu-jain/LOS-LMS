using System.Globalization;
using LosLms.Services;
using Xunit;

namespace LosLms.Tests;

public class FmtTests
{
    [Theory]
    [InlineData("0", "₹0")]
    [InlineData("1400000", "₹14,00,000")]
    [InlineData("1234.5", "₹1,234.50")]
    [InlineData("1234.004", "₹1,234")]
    [InlineData("-250", "-₹250")]
    public void Money_UsesIndianGrouping_AndPaiseOnlyWhenThereAreAny(string amount, string expected) =>
        Assert.Equal(expected, Fmt.Money(decimal.Parse(amount, CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("07/10/2026", "07/10/2026")]
    [InlineData("7-10-2026", "07/10/2026")]
    [InlineData(" 7.10.2026 ", "07/10/2026")]
    [InlineData("07102026", "07/10/2026")]
    [InlineData("29/02/2024", "29/02/2024")]
    [InlineData("29/02/2026", null)]
    [InlineData("10/13/2026", null)] // month first
    [InlineData("07/10/26", null)]
    [InlineData("07/10/0206", null)]
    [InlineData("tomorrow", null)]
    [InlineData("", null)]
    public void TypedDates_AreReadDayFirst_AndNeverGuessed(string typed, string? expected) =>
        Assert.Equal(expected, Fmt.TryDmy(typed, out var date) ? date.ToDmy() : null);

    [Fact]
    public void Dates_AreDayFirstWithSlashes_WhateverTheServerCulture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("en-IN"); // its own date separator is "-"
            Assert.Equal("07/10/2026", new DateOnly(2026, 10, 7).ToDmy());
            Assert.Equal("07/10/2026 15:04", new DateTime(2026, 10, 7, 15, 4, 0).ToDmyHm());
        }
        finally { CultureInfo.CurrentCulture = before; }
    }
}
