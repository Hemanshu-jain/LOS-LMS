using System.Text.RegularExpressions;
using Xunit;

namespace LosLms.Tests.Tenancy;

public class BootNoteCssTests
{
    [Fact]
    public void The_loading_placeholder_rule_hides_nothing_else()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "Dockerfile"))) { dir = dir.Parent!; }
        var css = File.ReadAllText(Path.Combine(dir.FullName, "src", "LosLms", "wwwroot", "app.css"));

        Assert.Matches(new Regex(@"\}\s*\.boot-note:not\(:first-child\)\s*\{\s*display: none;\s*\}"), css);
        Assert.Matches(new Regex(@"\.not-authorised,\s*\.loading-note\s*\{"), css);
    }
}
