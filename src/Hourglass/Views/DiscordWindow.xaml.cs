using System.Windows;
using System.Windows.Threading;
using Hourglass.Utilities;
using Hourglass.ViewModels;

namespace Hourglass.Views;

public partial class DiscordWindow : Window
{
    private readonly DiscordViewModel _viewModel;
    private readonly DispatcherTimer _discordCheck;

    public DiscordWindow(DiscordViewModel viewModel)
    {
        InitializeComponent();

        _viewModel = viewModel;
        DataContext = viewModel;

        // Discord gets opened and closed behind this window's back; the label has to keep up.
        _discordCheck = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _discordCheck.Tick += (_, _) => _viewModel.RefreshDiscordState();

        SourceInitialized += (_, _) => DwmHelper.ApplyDarkTitleBar(this);

        Loaded += (_, _) =>
        {
            _viewModel.RefreshDiscordState();
            _discordCheck.Start();
            AsyncHelper.FireAndForget(_viewModel.EnsureLoadedAsync, nameof(_viewModel.EnsureLoadedAsync));
        };

        // The view model outlives this window. A closed window left bound to it stays in
        // the radio groups too, where its buttons fight the ones of the next window.
        Closed += (_, _) =>
        {
            _discordCheck.Stop();
            DataContext = null;
        };
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
