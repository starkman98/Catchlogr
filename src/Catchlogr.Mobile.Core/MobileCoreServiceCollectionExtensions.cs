using Catchlogr.Mobile.Core.Configuration;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Data.Repositories;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Authentication;
using Catchlogr.Mobile.Core.Services.Photos;
using Catchlogr.Mobile.Core.ViewModels;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Catchlogr.Mobile.Core;

/// <summary>Registers mobile logic shared by platform and development hosts.</summary>
public static class MobileCoreServiceCollectionExtensions
{
    /// <summary>Registers persistence, authentication, clients, synchronization, and ViewModels.</summary>
    /// <remarks>The host supplies device, navigation, dialog, interaction, and secret-storage adapters.</remarks>
    public static IServiceCollection AddMobileCore(this IServiceCollection services, AppSettings settings, Uri apiBaseUri)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(apiBaseUri);
        services.AddLogging();
        services.AddSingleton(settings);
        services.AddSingleton(settings.Api);
        services.AddSingleton(settings.Sync);
        services.AddSingleton(settings.Database);
        services.AddSingleton<AccountSession>();
        services.AddSingleton<TripRefresh>();
        services.AddSingleton<LocalDatabase>();
        services.AddSingleton<ILocalDatabase>(provider => provider.GetRequiredService<LocalDatabase>());
        services.AddSingleton<IAccountStorageContext>(provider => provider.GetRequiredService<LocalDatabase>());
        services.AddTransient<IFishingTripLocalRepository, FishingTripLocalRepository>();
        services.AddTransient<ICatchTripRepository, FishingTripLocalRepository>();
        services.AddTransient<ICatchLocalRepository, CatchLocalRepository>();
        services.AddTransient<ICustomSpeciesStore, CustomSpeciesStore>();
        services.AddTransient<ISpeciesPreferences, SpeciesPreferences>();
        services.AddTransient<CustomSpeciesSync>();
        services.AddTransient<ITallyStore, TallyStore>();
        services.AddTransient<TallySync>();
        services.AddTransient<SpeciesPickerViewModel>();
        services.AddTransient<TallyPanel>();
        services.AddTransient<ISyncMetadataRepository, SyncMetadataRepository>();
        services.AddSingleton<IPhotoCaptureService, PhotoCaptureService>();
        services.AddSingleton<ITokenStore, SecureTokenStore>();
        services.AddTransient<ILogoutService, LogoutService>();
        services.AddSingleton(TimeProvider.System);
        AddClients(services, settings, apiBaseUri);
        AddSynchronization(services);
        services.AddTransient<CountedFishEditor>();
        services.AddTransient(sp => new CatchEditorData(sp.GetRequiredService<ICatchLocalRepository>(),
            sp.GetRequiredService<ICatchTripRepository>(), sp.GetRequiredService<ICustomSpeciesStore>(),
            sp.GetRequiredService<ISpeciesPreferences>())
        {
            Counted = sp.GetRequiredService<CountedFishEditor>(),
            Session = sp.GetRequiredService<AccountSession>()
        });
        AddEditors(services);
        return services;
    }

    private static void AddClients(IServiceCollection services, AppSettings settings, Uri apiBaseUri)
    {
        services.AddTransient<AuthenticationMessageHandler>();
        services.AddHttpClient<IAuthenticationService, AuthenticationService>(client =>
        {
            client.BaseAddress = apiBaseUri;
            client.Timeout = TimeSpan.FromSeconds(settings.Api.Timeout);
        });
        services.AddHttpClient<IFishingTripApiClient, FishingTripApiClient>(client =>
        {
            client.BaseAddress = apiBaseUri;
            client.Timeout = TimeSpan.FromSeconds(settings.Api.Timeout);
        }).AddHttpMessageHandler<AuthenticationMessageHandler>();
        services.AddHttpClient<ITallyApi, TallyApi>(client =>
        {
            client.BaseAddress = apiBaseUri;
            client.Timeout = TimeSpan.FromSeconds(settings.Api.Timeout);
        }).AddHttpMessageHandler<AuthenticationMessageHandler>();
        services.AddHttpClient<ICustomSpeciesApi, CustomSpeciesApi>(client =>
        {
            client.BaseAddress = apiBaseUri;
            client.Timeout = TimeSpan.FromSeconds(settings.Api.Timeout);
        }).AddHttpMessageHandler<AuthenticationMessageHandler>();
        services.AddHttpClient<ICatchApiClient, CatchApiClient>(client =>
        {
            client.BaseAddress = apiBaseUri;
            client.Timeout = TimeSpan.FromSeconds(settings.Api.Timeout);
        }).AddHttpMessageHandler<AuthenticationMessageHandler>();
        services.AddHttpClient<IPhotoApiClient, PhotoApiClient>(client =>
        {
            client.BaseAddress = apiBaseUri;
            client.Timeout = TimeSpan.FromSeconds(settings.Api.Timeout);
        }).AddHttpMessageHandler<AuthenticationMessageHandler>();
        services.AddHttpClient<ILocationSearchApiClient, LocationSearchApiClient>(client =>
        {
            client.BaseAddress = apiBaseUri;
            client.Timeout = TimeSpan.FromSeconds(settings.Api.Timeout);
        }).AddHttpMessageHandler<AuthenticationMessageHandler>();
        services.AddHttpClient<IApiHealthClient, ApiHealthClient>(client =>
        {
            client.BaseAddress = apiBaseUri;
            client.Timeout = TimeSpan.FromSeconds(10);
        });
    }

    private static void AddEditors(IServiceCollection services)
    {
        services.AddTransient<TripHistory>();
        services.AddTransient<FishingTripsViewModel>();
        services.AddTransient<TripEditorData>();
        services.AddTransient<AddEditFishingTripViewModel>();
        services.AddTransient<FishingTripDetailsViewModel>();
        services.AddTransient<AddEditCatchViewModel>();
        services.AddTransient<LoginViewModel>();
        services.AddTransient<RegisterViewModel>();
        services.AddTransient<CheckEmailViewModel>();
        services.AddTransient<ForgotPasswordViewModel>();
        services.AddTransient<ResetPasswordViewModel>();
    }

    private static void AddSynchronization(IServiceCollection services)
    {
        services.AddTransient<IFishingTripSyncService, FishingTripSyncService>();
        services.AddTransient<CatchSyncClients>();
        services.AddTransient<ICatchSyncService, CatchSyncService>();
        services.AddTransient<SyncOrchestrator>();
        services.AddSingleton<IUploadPolicy, AccountUploadPolicy>();
        services.AddTransient<AccountSyncOrchestrator>();
        services.AddTransient<ISyncOrchestrator>(provider => provider.GetRequiredService<AccountSyncOrchestrator>());
        services.AddSingleton(provider => new SaveRetry(
            provider.GetRequiredService<AccountSession>(),
            provider.GetRequiredService<AccountSyncOrchestrator>,
            provider.GetRequiredService<IAppInteraction>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SaveRetry>>()));
    }
}
