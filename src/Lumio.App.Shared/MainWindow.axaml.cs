using Avalonia.Controls;
using Lumio.App.Avalonia.Views;
using Lumio.Core.Settings;
using Lumio.Printing;

namespace Lumio.App.Avalonia;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            // The virtual Selphy opens its own printer screen as soon as the booth starts with it selected.
            var selectedPrinter = new SettingsStore().Load().SelectedPrinter;
            if (SimulatedSelphyPrinter.IsSimulatedPrinter(selectedPrinter))
                SimulatedPrinterWindow.ShowSingleton(SimulatedSelphyPrinter.Instance, this);
        };
    }
}
