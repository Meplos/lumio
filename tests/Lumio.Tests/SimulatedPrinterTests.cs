using Lumio.Printing;
using Xunit;

namespace Lumio.Tests;

public sealed class SimulatedPrinterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lumio-sim-printer-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 0xFF, 0xD9];

    private string StatePath => Path.Combine(_root, "state.json");

    private string PrintsPath => Path.Combine(_root, "prints");

    private SimulatedSelphyPrinter CreatePrinter() => new(StatePath, PrintsPath)
    {
        PrintDelay = TimeSpan.Zero,
        PerSheetDelay = TimeSpan.Zero,
    };

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public void NewPrinter_StartsWithFreshKit()
    {
        var status = CreatePrinter().GetStatus();

        Assert.Equal(SimulatedSelphyPrinter.PaperCapacity, status.PaperRemaining);
        Assert.Equal(SimulatedSelphyPrinter.InkCapacity, status.InkRemaining);
        Assert.Equal(0, status.TotalPrinted);
        Assert.Equal(SimulatedPrinterFault.None, status.Fault);
    }

    [Fact]
    public async Task Print_ConsumesPaperAndInkAndSavesOneJpegPerSheet()
    {
        var printer = CreatePrinter();

        await printer.PrintPhotoAsync(_jpeg, copies: 2);

        var status = printer.GetStatus();
        Assert.Equal(SimulatedSelphyPrinter.PaperCapacity - 2, status.PaperRemaining);
        Assert.Equal(SimulatedSelphyPrinter.InkCapacity - 2, status.InkRemaining);
        Assert.Equal(2, status.TotalPrinted);
        var files = Directory.GetFiles(PrintsPath, "*.jpg");
        Assert.Equal(2, files.Length);
        foreach (var file in files)
            Assert.Equal(_jpeg, await File.ReadAllBytesAsync(file));
    }

    [Fact]
    public async Task Print_PersistsAcrossRestart()
    {
        await CreatePrinter().PrintPhotoAsync(_jpeg);

        var reloaded = CreatePrinter().GetStatus();

        Assert.Equal(SimulatedSelphyPrinter.PaperCapacity - 1, reloaded.PaperRemaining);
        Assert.Equal(SimulatedSelphyPrinter.InkCapacity - 1, reloaded.InkRemaining);
        Assert.Equal(1, reloaded.TotalPrinted);
    }

    [Fact]
    public async Task BackupFile_IsUsedWhenMainStateIsMissing()
    {
        await CreatePrinter().PrintPhotoAsync(_jpeg);
        File.Delete(StatePath);

        var reloaded = CreatePrinter().GetStatus();

        Assert.Equal(SimulatedSelphyPrinter.PaperCapacity - 1, reloaded.PaperRemaining);
        Assert.Equal(1, reloaded.TotalPrinted);
    }

    [Fact]
    public async Task Print_OutOfPaper_ThrowsAndChangesNothing()
    {
        var printer = CreatePrinter();
        printer.SetStateForTesting(paperRemaining: 1, inkRemaining: 5);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => printer.PrintPhotoAsync(_jpeg, copies: 2));

        Assert.Contains("1", ex.Message);
        Assert.Contains("2", ex.Message);
        var status = printer.GetStatus();
        Assert.Equal(1, status.PaperRemaining);
        Assert.Equal(5, status.InkRemaining);
        Assert.Equal(0, status.TotalPrinted);
        Assert.False(Directory.Exists(PrintsPath) && Directory.GetFiles(PrintsPath).Length > 0);
    }

    [Fact]
    public async Task Print_OutOfInk_ThrowsAndChangesNothing()
    {
        var printer = CreatePrinter();
        printer.SetStateForTesting(paperRemaining: 5, inkRemaining: 1);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => printer.PrintPhotoAsync(_jpeg, copies: 2));

        Assert.Contains("1", ex.Message);
        Assert.Contains("2", ex.Message);
        var status = printer.GetStatus();
        Assert.Equal(5, status.PaperRemaining);
        Assert.Equal(1, status.InkRemaining);
        Assert.Equal(0, status.TotalPrinted);
    }

    [Theory]
    [InlineData(SimulatedPrinterFault.Offline)]
    [InlineData(SimulatedPrinterFault.PaperJam)]
    [InlineData(SimulatedPrinterFault.CoverOpen)]
    public async Task Print_BlockedByFault(SimulatedPrinterFault fault)
    {
        var printer = CreatePrinter();
        printer.SetFault(fault);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => printer.PrintPhotoAsync(_jpeg));

        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        var status = printer.GetStatus();
        Assert.Equal(SimulatedSelphyPrinter.PaperCapacity, status.PaperRemaining);
        Assert.Equal(SimulatedSelphyPrinter.InkCapacity, status.InkRemaining);
        Assert.Equal(0, status.TotalPrinted);
        Assert.Equal(fault, status.Fault);
    }

    [Fact]
    public async Task Print_WorksAgainAfterClearingFault()
    {
        var printer = CreatePrinter();
        printer.SetFault(SimulatedPrinterFault.PaperJam);
        await Assert.ThrowsAsync<InvalidOperationException>(() => printer.PrintPhotoAsync(_jpeg));

        printer.SetFault(SimulatedPrinterFault.None);
        await printer.PrintPhotoAsync(_jpeg);

        Assert.Equal(1, printer.GetStatus().TotalPrinted);
    }

    [Fact]
    public async Task Refill_OnlyReplacesTheChosenConsumable()
    {
        var printer = CreatePrinter();
        var notifications = 0;
        printer.Changed += (_, _) => notifications++;
        await printer.PrintPhotoAsync(_jpeg, copies: 3);

        printer.RefillPaper();
        var afterPaper = printer.GetStatus();
        Assert.Equal(SimulatedSelphyPrinter.PaperCapacity, afterPaper.PaperRemaining);
        Assert.Equal(SimulatedSelphyPrinter.InkCapacity - 3, afterPaper.InkRemaining);

        printer.RefillInk();
        var afterInk = printer.GetStatus();
        Assert.Equal(SimulatedSelphyPrinter.InkCapacity, afterInk.InkRemaining);
        Assert.Equal(3, afterInk.TotalPrinted);
        Assert.Equal(4, notifications); // print start + print end + 2 refills
    }

    [Fact]
    public async Task Print_PublishesPrintingStateWhileRunning()
    {
        var printer = CreatePrinter();
        var states = new List<(bool IsPrinting, int Copies)>();
        printer.Changed += (_, _) =>
        {
            var status = printer.GetStatus();
            states.Add((status.IsPrinting, status.PrintingCopies));
        };

        await printer.PrintPhotoAsync(_jpeg, copies: 2);

        Assert.Equal([(true, 2), (false, 0)], states);
        Assert.False(printer.GetStatus().IsPrinting);
    }

    [Fact]
    public async Task CancelledPrint_PublishesEndOfPrintingState()
    {
        var printer = CreatePrinter();
        printer.PrintDelay = TimeSpan.FromSeconds(5);
        var states = new List<bool>();
        printer.Changed += (_, _) => states.Add(printer.GetStatus().IsPrinting);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => printer.PrintPhotoAsync(_jpeg, cancellationToken: cts.Token));

        Assert.Equal([true, false], states);
    }

    [Fact]
    public async Task Reset_RestoresFreshKitAndPersists()
    {
        var printer = CreatePrinter();
        await printer.PrintPhotoAsync(_jpeg, copies: 2);
        printer.SetFault(SimulatedPrinterFault.CoverOpen);

        printer.Reset();

        var status = CreatePrinter().GetStatus();
        Assert.Equal(SimulatedSelphyPrinter.PaperCapacity, status.PaperRemaining);
        Assert.Equal(SimulatedSelphyPrinter.InkCapacity, status.InkRemaining);
        Assert.Equal(0, status.TotalPrinted);
        Assert.Equal(SimulatedPrinterFault.None, status.Fault);
    }

    [Fact]
    public async Task CancelledPrint_DoesNotConsumeConsumables()
    {
        var printer = CreatePrinter();
        printer.PrintDelay = TimeSpan.FromSeconds(5);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => printer.PrintPhotoAsync(_jpeg, cancellationToken: cts.Token));

        var status = printer.GetStatus();
        Assert.Equal(SimulatedSelphyPrinter.PaperCapacity, status.PaperRemaining);
        Assert.Equal(SimulatedSelphyPrinter.InkCapacity, status.InkRemaining);
        Assert.Equal(0, status.TotalPrinted);
        Assert.False(Directory.Exists(PrintsPath) && Directory.GetFiles(PrintsPath).Length > 0);
    }

    [Fact]
    public async Task Print_RejectsInvalidArguments()
    {
        var printer = CreatePrinter();

        await Assert.ThrowsAsync<ArgumentNullException>(() => printer.PrintPhotoAsync(null!));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => printer.PrintPhotoAsync(_jpeg, copies: 0));
    }

    [Fact]
    public void PrintService_OffersSimulatedPrinterOnce()
    {
        Assert.True(SimulatedSelphyPrinter.IsSimulatedPrinter(SimulatedSelphyPrinter.PrinterName));
        Assert.True(SelphyPrintService.IsSelphyName(SimulatedSelphyPrinter.PrinterName));

        var printers = SelphyPrintService.GetInstalledPrinters(forceRefresh: true);

        var simulated = printers.Where(p => p.Name == SimulatedSelphyPrinter.PrinterName).ToList();
        Assert.Single(simulated);
        Assert.True(simulated[0].IsSelphy);
        Assert.False(simulated[0].IsDefault);
    }
}
