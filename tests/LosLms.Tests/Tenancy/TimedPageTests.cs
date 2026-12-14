using LosLms.Components;
using Xunit;

namespace LosLms.Tests.Tenancy;

public class TimedPageTests
{
    [Fact]
    public void Every_component_can_be_asked_whether_it_is_a_screen_even_with_two_addresses()
    {
        var screens = typeof(TimedPage).Assembly.GetTypes().Where(TimedPage.IsScreen).Select(t => t.Name).ToList();

        Assert.Contains("CompanySetup", screens);
        Assert.Contains("Error", screens);
    }
}
