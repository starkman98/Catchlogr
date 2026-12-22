using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.ViewModels;

namespace Catchlogr.Mobile.Pages;

/// <summary>
/// Code-behind for the add/edit fishing trip form page.
/// </summary>
public partial class AddEditFishingTripPage : ContentPage, IQueryAttributable
{
    private readonly TripAlertPermission _permission;

    /// <summary>Connects the editor to the optional notification permission control.</summary>
    public AddEditFishingTripPage(AddEditFishingTripViewModel viewModel, TripAlertPermission permission)
    {
        _permission = permission;
        InitializeComponent();
        BindingContext = viewModel;
    }

    /// <inheritdoc/>
    protected override async void OnAppearing()
    {
        base.OnAppearing();
        EnableAlerts.IsVisible = await _permission.CanRequestAsync(request: false);
    }

    private async void EnableAlertsClicked(object? sender, EventArgs args)
    {
        EnableAlerts.IsVisible = await _permission.CanRequestAsync(request: true);
    }

    /// <summary>Forwards Shell navigation values to the portable ViewModel.</summary>
    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("localId", out var value))
            ((AddEditFishingTripViewModel)BindingContext).LocalIdQuery = Uri.UnescapeDataString(value.ToString() ?? string.Empty);
    }
}
