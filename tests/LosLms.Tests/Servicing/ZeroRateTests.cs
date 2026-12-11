using LosLms.Services;
using Xunit;

namespace LosLms.Tests.Servicing;

public sealed class ZeroRateTests
{
    [Fact]
    public void ZeroRate_RepaysThePrincipalInEqualParts()
    {
        var rows = LoanMath.Schedule(120000m, 0m, 12);

        Assert.Equal(10000m, LoanMath.Emi(120000m, 0m, 12));
        Assert.Equal(12, rows.Count);
        Assert.All(rows, r => Assert.Equal(0m, r.Interest));
        Assert.Equal(0m, rows[^1].ClosingBalance);
    }

    [Fact]
    public void BlankOrNegativeRate_GivesNoEmi()
    {
        Assert.Equal(0m, LoanMath.Emi(120000m, null, 12));
        Assert.Equal(0m, LoanMath.Emi(120000m, -1m, 12));
    }
}
