using BetterLocalSend.App.Services;
using BetterLocalSend.App.ViewModels;
using BetterLocalSend.App.Views;
using Wpf.Ui.Abstractions;

namespace BetterLocalSend.App.Services;

/// <summary>
/// Resolves WPF-UI <c>NavigationView</c> pages with their ViewModels cleanly via <see cref="INavigationViewPageProvider"/>.
/// </summary>
public sealed class AppPageProvider : INavigationViewPageProvider
{
    private readonly TransferCoordinatorService _coordinator;
    private readonly Dictionary<Type, object> _cachedPages = new();

    public AppPageProvider(TransferCoordinatorService coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
    }

    public object? GetPage(Type pageType)
    {
        if (_cachedPages.TryGetValue(pageType, out object? existing))
        {
            if (existing is ReceiveView receiveView && receiveView.DataContext is ReceiveViewModel rvm)
            {
                rvm.Refresh();
            }
            else if (existing is SettingsView settingsView && settingsView.DataContext is SettingsViewModel svm)
            {
                svm.LoadFromSettings();
            }

            return existing;
        }

        object page = pageType switch
        {
            _ when pageType == typeof(SendView) => new SendView(new SendViewModel(_coordinator)),
            _ when pageType == typeof(TransfersView) => new TransfersView(new TransfersViewModel(_coordinator)),
            _ when pageType == typeof(ReceiveView) => new ReceiveView(new ReceiveViewModel(_coordinator)),
            _ when pageType == typeof(WebShareView) => new WebShareView(new WebShareViewModel(_coordinator)),
            _ when pageType == typeof(SettingsView) => new SettingsView(new SettingsViewModel(_coordinator)),
            _ => throw new InvalidOperationException($"Unsupported navigation page type: {pageType.FullName}")
        };

        _cachedPages[pageType] = page;
        return page;
    }
}
