using System.Diagnostics;
using System.Reflection;
using Microsoft.AspNetCore.Components;

namespace LosLms.Components;

/// <summary>
/// Logs how long each routed screen takes to load its data on the server: screen name and milliseconds only, no ids or user data.
/// Applied to everything under Pages by Pages/_Imports.razor. Does not include network time or child components that load later.
/// </summary>
public class TimedPage : ComponentBase
{
    [Inject] private ILogger<TimedPage> Log { get; set; } = default!;

    private bool _timed;

    // IsDefined, not GetCustomAttribute: a screen with two addresses has two RouteAttributes, and asking for one throws.
    internal static bool IsScreen(Type type) => type.IsDefined(typeof(RouteAttribute));

    public override async Task SetParametersAsync(ParameterView parameters)
    {
        if (_timed || !IsScreen(GetType()))
        {
            await base.SetParametersAsync(parameters);
            return;
        }

        _timed = true;
        var timer = Stopwatch.StartNew();
        await base.SetParametersAsync(parameters);
        Log.LogInformation("Screen {Screen} loaded in {Ms} ms", GetType().Name, timer.ElapsedMilliseconds);
    }
}
