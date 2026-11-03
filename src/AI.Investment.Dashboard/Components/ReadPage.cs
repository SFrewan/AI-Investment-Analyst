using AI.Investment.Dashboard.Localization;
using AI.Investment.Dashboard.Services;
using Microsoft.AspNetCore.Components;

namespace AI.Investment.Dashboard.Components;

/// <summary>
/// The shared lifecycle of a DASHBOARD-OPS-1 page: load on open, reload on the shell's manual refresh,
/// re-render on a language change.
/// </summary>
/// <remarks>
/// A refresh re-reads the platform's stored state through <see cref="PlatformClient"/> - the only HTTP path
/// in this application, and a GET-only one. Nothing here acquires data from a provider or a broker, and
/// nothing polls.
/// </remarks>
public abstract class ReadPage : ComponentBase, IDisposable
{
    [Inject] protected LocalizationState L { get; set; } = default!;

    [Inject] protected PlatformClient Client { get; set; } = default!;

    [Inject] protected RefreshState Refresh { get; set; } = default!;

    protected bool Loading { get; private set; } = true;

    protected override async Task OnInitializedAsync()
    {
        Refresh.Requested += ReloadAsync;
        L.Changed += OnChanged;

        await ReloadAsync().ConfigureAwait(false);
    }

    /// <summary>Reads this page's endpoints. Every failure is kept as an <see cref="ApiFailure"/>, never thrown.</summary>
    protected abstract Task LoadAsync();

    private async Task ReloadAsync()
    {
        Loading = true;

        await InvokeAsync(StateHasChanged).ConfigureAwait(false);
        await LoadAsync().ConfigureAwait(false);

        Loading = false;

        await InvokeAsync(StateHasChanged).ConfigureAwait(false);
    }

    private void OnChanged() => InvokeAsync(StateHasChanged);

    public void Dispose()
    {
        Refresh.Requested -= ReloadAsync;
        L.Changed -= OnChanged;
        GC.SuppressFinalize(this);
    }
}
