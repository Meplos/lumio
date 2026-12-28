using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Lumio.App.Avalonia;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        try
        {
            var settings = new Lumio.Core.Settings.SettingsService(new Lumio.Core.Settings.SettingsStore());
            Theming.AvaloniaThemeApplier.Apply(settings.Current.ThemeId);
        }
        catch
        {
            // A broken settings file must never prevent the app from starting.
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            singleView.MainView = new Views.MainView();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
