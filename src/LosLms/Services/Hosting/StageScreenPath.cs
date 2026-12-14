namespace LosLms.Services;

/// <summary>Recognises a stage screen's address, /applications/{id}/{stage}, so a missing application can answer 404 before the page renders.</summary>
public static class StageScreenPath
{
    public static string? ApplicationId(PathString path) =>
        path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) is [var root, var id, _]
        && root.Equals("applications", StringComparison.OrdinalIgnoreCase)
            ? id
            : null;
}
