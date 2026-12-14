using LosLms.Models;
using LosLms.Services;
using Xunit;

namespace LosLms.Tests.Disbursal;

public class MissingFieldTests
{
    /// <summary>Every "still missing" item is a button that jumps to a field: the field has to exist on Post Sanction.</summary>
    [Fact]
    public void Every_missing_item_points_at_an_element_on_post_sanction()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "Dockerfile"))) { dir = dir.Parent!; }
        var page = File.ReadAllText(Path.Combine(dir.FullName, "src", "LosLms", "Pages", "Applications", "Stages", "PostSanction.razor"));

        var missing = DisbursementWorkflow.MissingForSubmit(new Disbursement { Type = "", PaymentMode = "" }, 0m, []);

        Assert.True(missing.Count >= 8);
        Assert.All(missing, m => Assert.Contains($"id=\"{m.FieldId}\"", page));
    }
}
