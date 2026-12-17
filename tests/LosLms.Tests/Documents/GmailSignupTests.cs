using LosLms.Services;
using Microsoft.Extensions.Options;
using Xunit;

namespace LosLms.Tests;

/// <summary>The optional Connect Gmail step after sign-up, and the return path that must never leave this site.</summary>
public sealed class GmailSignupTests
{
    [Theory]
    [InlineData("/settings", "/settings")]
    [InlineData("/applications/LN-1/post-sanction?x=1", "/applications/LN-1/post-sanction?x=1")]
    [InlineData("https://evil.example/", null)]
    [InlineData("//evil.example/", null)]
    [InlineData("/\\evil.example", null)]
    [InlineData("/ok\r\nSet-Cookie: a=b", null)]
    [InlineData("settings", null)]
    [InlineData("/", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void OnlyASamePathIsAcceptedAsTheReturnPlace(string? next, string? expected) =>
        Assert.Equal(expected, GmailSender.SafeNext(next));

    [Theory]
    [InlineData(true, "/account/email?welcome=1&next=%2Fsettings")]
    [InlineData(false, "/settings")] // no Google keys: sign-up lands where it always did
    public void SignupOffersGmailOnlyWhenItIsSetUp(bool enabled, string expected)
    {
        var google = new GoogleLoginOptions { ClientId = enabled ? "id" : null, ClientSecret = enabled ? "secret" : null };
        var gmail = new GmailSender(null!, null!, Options.Create(google));

        Assert.Equal(expected, gmail.AfterSignup("/settings"));
    }
}
