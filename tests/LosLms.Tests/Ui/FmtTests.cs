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
