using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Lumio.Core.Localization;
using Lumio.Printing;

namespace Lumio.App.Avalonia.Views;

/// <summary>
/// Separate live screen for the simulated Canon SELPHY CP1500: mirrors its state (ready, printing, fault,
/// paper/ink levels) and offers the same refill/reset actions as the admin panel.
/// </summary>
public partial class SimulatedPrinterWindow : Window
{
    private static SimulatedPrinterWindow? _instance;

    private readonly SimulatedSelphyPrinter _printer;
    private IReadOnlyList<SimFaultOption> _faultOptions = [];
    private bool _updatingFault;
    private string _languageCode = string.Empty;

    public SimulatedPrinterWindow() : this(SimulatedSelphyPrinter.Instance)
    {
    }

    public SimulatedPrinterWindow(SimulatedSelphyPrinter printer)
    {
        _printer = printer;
        InitializeComponent();
        BuildFaultOptions();
        _printer.Changed += OnPrinterChanged;
        Localizer.Instance.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) =>
        {
            _printer.Changed -= OnPrinterChanged;
            Localizer.Instance.LanguageChanged -= OnLanguageChanged;
            if (ReferenceEquals(_instance, this))
                _instance = null;
        };
        RefreshUi();
    }

    /// <summary>Opens the screen once; later calls bring the existing window back to the front.</summary>
    public static void ShowSingleton(SimulatedSelphyPrinter printer, Window? owner = null)
    {
        if (_instance is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new SimulatedPrinterWindow(printer);
        if (owner is not null)
        {
            try { window.Owner = owner; } catch { /* keep it as an independent window */ }
        }
        _instance = window;
        window.Show();
    }

    private void BuildFaultOptions()
    {
        _languageCode = Localizer.Instance.CurrentCode;
        var selectedFault = _printer.GetStatus().Fault;
        _faultOptions =
        [
            new(L.T("Admin.SimFaultNone"), SimulatedPrinterFault.None),
            new(L.T("Admin.SimFaultOffline"), SimulatedPrinterFault.Offline),
            new(L.T("Admin.SimFaultPaperJam"), SimulatedPrinterFault.PaperJam),
            new(L.T("Admin.SimFaultCoverOpen"), SimulatedPrinterFault.CoverOpen),
        ];
        _updatingFault = true;
        FaultComboBox.ItemsSource = _faultOptions;
        FaultComboBox.SelectedItem = _faultOptions.FirstOrDefault(option => option.Fault == selectedFault) ?? _faultOptions[0];
        _updatingFault = false;
    }

    private void OnPrinterChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(RefreshUi);

    private void OnLanguageChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(RefreshUi);

    private void RefreshUi()
    {
        if (StatusText is null)
            return;
        if (_languageCode != Localizer.Instance.CurrentCode)
            BuildFaultOptions();

        var status = _printer.GetStatus();
        Title = L.T("Admin.SimWindowTitle");
        WindowTitleText.Text = L.T("Admin.SimWindowTitle");
        WindowSubtitleText.Text = L.T("Admin.SimWindowSubtitle");

        PrintingProgress.IsVisible = status.IsPrinting;
        PrintingProgress.IsIndeterminate = status.IsPrinting;
        StatusText.Text = status.IsPrinting
            ? L.F("Print.SimPrintingCopies", status.PrintingCopies)
            : L.F("Admin.SimStatus", StatusLabel(status));

        PaperBar.Maximum = SimulatedSelphyPrinter.PaperCapacity;
        PaperBar.Value = status.PaperRemaining;
        InkBar.Maximum = SimulatedSelphyPrinter.InkCapacity;
        InkBar.Value = status.InkRemaining;
        PaperText.Text = L.F("Admin.SimPaper", status.PaperRemaining, SimulatedSelphyPrinter.PaperCapacity);
        InkText.Text = L.F("Admin.SimInk", status.InkRemaining, SimulatedSelphyPrinter.InkCapacity);
        TotalText.Text = L.F("Admin.SimTotal", status.TotalPrinted);

        var expectedFault = _faultOptions.FirstOrDefault(option => option.Fault == status.Fault);
        if (expectedFault is not null && !Equals(FaultComboBox.SelectedItem, expectedFault))
        {
            _updatingFault = true;
            FaultComboBox.SelectedItem = expectedFault;
            _updatingFault = false;
        }
    }

    private static string StatusLabel(SimulatedPrinterStatus status)
    {
        if (status.Fault == SimulatedPrinterFault.Offline)
            return L.T("Admin.SimStatusOffline");
        if (status.Fault == SimulatedPrinterFault.PaperJam)
            return L.T("Admin.SimStatusPaperJam");
        if (status.Fault == SimulatedPrinterFault.CoverOpen)
            return L.T("Admin.SimStatusCoverOpen");
        if (status.PaperRemaining <= 0)
            return L.T("Admin.SimStatusNoPaper");
        if (status.InkRemaining <= 0)
            return L.T("Admin.SimStatusNoInk");
        return L.T("Admin.SimStatusReady");
    }

    private void ShowMessage(string message)
    {
        if (MessageText is null)
            return;
        MessageText.Text = message;
        MessageText.IsVisible = !string.IsNullOrEmpty(message);
    }

    private void OnFaultSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingFault)
            return;
        if (FaultComboBox.SelectedItem is SimFaultOption option)
        {
            _printer.SetFault(option.Fault);
            ShowMessage(string.Empty);
        }
    }

    private void OnRefillPaperClick(object? sender, RoutedEventArgs e)
    {
        _printer.RefillPaper();
        ShowMessage(L.T("Admin.SimPaperRefilled"));
    }

    private void OnRefillInkClick(object? sender, RoutedEventArgs e)
    {
        _printer.RefillInk();
        ShowMessage(L.T("Admin.SimInkRefilled"));
    }

    private void OnResetClick(object? sender, RoutedEventArgs e)
    {
        _printer.Reset();
        ShowMessage(L.T("Admin.SimResetDone"));
    }

    private void OnOpenPrintsClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_printer.PrintsDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _printer.PrintsDirectory,
                UseShellExecute = true,
            });
        }
        catch { }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
