using LosLms.Services;
using Xunit;

namespace LosLms.Tests.Documents;

public class IstTimeTests
{
    [Fact]
    public void File_name_carries_the_india_date_after_midnight()
    {
        // 20:00 UTC on 15 Oct is 01:30 IST on 16 Oct.
        var name = DocumentNames.For("A-1", "X", new DateTime(2026, 10, 15, 20, 0, 0), DocumentNames.Cam);

        Assert.Contains("2026-10-16", name);
    }

    [Fact]
    public void Container_runs_in_india_time()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "Dockerfile"))) { dir = dir.Parent!; }

        Assert.Contains("TZ=Asia/Kolkata", File.ReadAllText(Path.Combine(dir.FullName, "Dockerfile")));
    }
}
