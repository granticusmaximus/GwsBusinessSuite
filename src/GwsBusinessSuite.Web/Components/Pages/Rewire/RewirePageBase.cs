using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Rewire;
using Microsoft.AspNetCore.Components;

namespace GwsBusinessSuite.Web.Components.Pages.Rewire;

// What every Project Rewire page shares: the signed-in person (every service call is scoped to them),
// and one way of showing validation messages. Exceptions other than validation ones are shown as a
// generic message, never with their text, which could hold journal content.
public abstract class RewirePageBase : ComponentBase
{
    [Inject] protected ICurrentUserAccessor CurrentUser { get; set; } = default!;
    [Inject] protected RewireService Rewire { get; set; } = default!;
    [Inject] protected ILogger<RewirePageBase> Log { get; set; } = default!;

    protected string Username { get; private set; } = string.Empty;
    protected DateOnly Today { get; set; }
    protected string? Error { get; set; }
    protected string? Status { get; set; }
    protected bool Busy { get; set; }
    protected bool Loaded { get; set; }

    protected sealed override async Task OnInitializedAsync()
    {
        Username = await CurrentUser.GetCurrentUsernameAsync();
        await RunAsync(async () =>
        {
            Today = await Rewire.TodayAsync(Username);
            await LoadAsync();
        });
        Loaded = true;
    }

    protected abstract Task LoadAsync();

    protected async Task RunAsync(Func<Task> action, string? success = null)
    {
        Busy = true;
        Error = null;
        Status = null;
        try
        {
            await action();
            Status = success;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException)
        {
            Error = ex.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.LogError("Project Rewire action failed ({Error}).", ex.GetType().Name);
            Error = "Something went wrong and nothing was saved. Please try again.";
        }
        finally
        {
            Busy = false;
        }
    }

    protected static string Pct(double? rate) => RewireAnalytics.Percent(rate);
}
