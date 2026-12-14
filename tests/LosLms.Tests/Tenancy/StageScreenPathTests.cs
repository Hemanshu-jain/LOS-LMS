using LosLms.Services;
using Xunit;

namespace LosLms.Tests.Tenancy;

public class StageScreenPathTests
{
    [Theory]
    [InlineData("/applications/LN-1/loan-security", "LN-1")]
    [InlineData("/Applications/LN-1/approvals/", "LN-1")]
    [InlineData("/applications", null)]
    [InlineData("/applications/LN-1", null)]
    [InlineData("/loans/for/LN-1", null)]
    public void Only_stage_screens_carry_an_application_to_check(string path, string? id) =>
        Assert.Equal(id, StageScreenPath.ApplicationId(path));
}
