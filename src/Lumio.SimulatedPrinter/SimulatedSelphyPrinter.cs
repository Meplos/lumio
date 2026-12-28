using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lumio.SimulatedPrinter;

/// <summary>Selectable faults of the simulated printer (besides empty paper/ink).</summary>
public enum SimulatedPrinterFault
{
    None,
    Offline,
    PaperJam,
    CoverOpen,
}

/// <summary>Reason why a simulated print job cannot run.</summary>
public enum SimulatedPrinterError
{
    None,
    Offline,
    PaperJam,
    CoverOpen,
    NoPaper,
    NoInk,
}

public sealed class SimulatedPrinterException : InvalidOperationException
{
    public SimulatedPrinterException(SimulatedPrinterError error, string message) : base(message)
    {
        Error = error;
    }

    public SimulatedPrinterError Error { get; }
}

public sealed record SimulatedPrinterStatus(
    int PaperRemaining,
    int InkRemaining,
    int TotalPrinted,
    SimulatedPrinterFault Fault,
    bool IsPrinting = false,
    int PrintingCopies = 0);

/// <summary>
/// Virtual Canon SELPHY CP1500 used to run and test the booth without real hardware. Every print is stored as a
/// JPEG and consumes one paper sheet and one ink print from a KP-108IN style kit (108 sheets + ink for 108 prints).
/// Paper/ink levels, total prints and the simulated fault survive restarts in their own JSON files.
/// </summary>
public sealed class SimulatedSelphyPrinter
{
    public const string ModelName = "Canon SELPHY CP1500";
    public const string PrinterName = "Canon SELPHY CP1500 (Simulation)";
    public const int PaperCapacity = 108;
    public const int InkCapacity = 108;

    private sealed record StateFile(int PaperRemaining, int InkRemaining, int TotalPrinted, SimulatedPrinterFault Fault);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly Lazy<SimulatedSelphyPrinter> LazyInstance = new(() => new SimulatedSelphyPrinter());

    /// <summary>Process-wide simulator used by the standalone host.</summary>
    public static SimulatedSelphyPrinter Instance => LazyInstance.Value;

    private readonly string _filePath;
    private readonly string _backupPath;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _printGate = new(1, 1);
    private StateFile _state;
    private bool _isPrinting;
    private int _printingCopies;

    public SimulatedSelphyPrinter(string? stateFilePath = null, string? printsDirectory = null)
    {
        var root = ResolveDefaultDataRoot();
        _filePath = stateFilePath ?? Path.Combine(root, "simulated-printer.json");
        _backupPath = _filePath + ".bak";
        PrintsDirectory = printsDirectory ?? Path.Combine(Path.GetDirectoryName(_filePath)!, "simulated-printer", "prints");
        _state = LoadState();
    }

    /// <summary>Directory where the simulated prints (JPEG) are saved.</summary>
    public string PrintsDirectory { get; }

    /// <summary>Base delay of a print job (warm-up); per-sheet print time is added on top.</summary>
    public TimeSpan PrintDelay { get; set; } = TimeSpan.FromMilliseconds(1200);

    /// <summary>Additional delay per printed sheet.</summary>
    public TimeSpan PerSheetDelay { get; set; } = TimeSpan.FromMilliseconds(800);

    /// <summary>Raised when the state changes (print start/end, refill, fault, reset).</summary>
    public event EventHandler? Changed;

    public SimulatedPrinterStatus GetStatus()
    {
        lock (_lock)
            return new SimulatedPrinterStatus(
                _state.PaperRemaining,
                _state.InkRemaining,
                _state.TotalPrinted,
                _state.Fault,
                _isPrinting,
                _printingCopies);
    }

    /// <summary>Checks without printing whether <paramref name="copies"/> sheets could be printed right now.</summary>
    public SimulatedPrinterError CheckCanPrint(int copies)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(copies);
        lock (_lock)
            return Validate(_state, copies);
    }

    /// <summary>
    /// Simulates printing <paramref name="copies"/> sheets: waits like the real printer, saves a JPEG per sheet and
    /// only then consumes paper and ink. A failed or cancelled job never consumes consumables.
    /// </summary>
    public async Task PrintPhotoAsync(byte[] jpegData, int copies = 1, bool borderless = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jpegData);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(copies);

        await _printGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var started = false;
        try
        {
            var status = GetStatus();
            var error = CheckCanPrint(copies);
            if (error != SimulatedPrinterError.None)
                throw CreateException(error, status.PaperRemaining, status.InkRemaining, copies);

            lock (_lock)
            {
                _isPrinting = true;
                _printingCopies = copies;
            }
            started = true;
            Changed?.Invoke(this, EventArgs.Empty);

            var delay = PrintDelay + TimeSpan.FromTicks(PerSheetDelay.Ticks * copies);
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

            var written = new List<string>(copies);
            try
            {
                Directory.CreateDirectory(PrintsDirectory);
                for (var i = 0; i < copies; i++)
                {
                    var sequence = status.TotalPrinted + i + 1;
                    var path = Path.Combine(PrintsDirectory, $"{DateTime.Now:yyyyMMdd-HHmmssfff}_{sequence:00000}.jpg");
                    await File.WriteAllBytesAsync(path, jpegData, cancellationToken).ConfigureAwait(false);
                    written.Add(path);
                }
            }
            catch
            {
                // Never leave half a job behind and never consume paper/ink for a failed print.
                foreach (var path in written)
                {
                    try { File.Delete(path); } catch { }
                }
                throw;
            }

            lock (_lock)
            {
                _state = _state with
                {
                    PaperRemaining = Math.Max(0, _state.PaperRemaining - copies),
                    InkRemaining = Math.Max(0, _state.InkRemaining - copies),
                    TotalPrinted = _state.TotalPrinted + copies,
                };
                PersistLocked();
            }
        }
        finally
        {
            if (started)
            {
                lock (_lock)
                {
                    _isPrinting = false;
                    _printingCopies = 0;
                }
                Changed?.Invoke(this, EventArgs.Empty);
            }
            _printGate.Release();
        }
    }

    public void RefillPaper() => Update(state => state with { PaperRemaining = PaperCapacity });

    public void RefillInk() => Update(state => state with { InkRemaining = InkCapacity });

    public void SetFault(SimulatedPrinterFault fault)
    {
        if (!Enum.IsDefined(fault))
            throw new ArgumentOutOfRangeException(nameof(fault));
        Update(state => state with { Fault = fault });
    }

    /// <summary>Back to a fresh KP-108IN kit, no fault and a zero print counter. Saved prints stay on disk.</summary>
    public void Reset() => Update(_ => new StateFile(PaperCapacity, InkCapacity, 0, SimulatedPrinterFault.None));

    /// <summary>Path of the most recently saved simulated print, if any.</summary>
    public string? GetLatestPrintPath()
    {
        try
        {
            if (!Directory.Exists(PrintsDirectory))
                return null;
            return Directory.EnumerateFiles(PrintsDirectory, "*.jpg")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ThenByDescending(Path.GetFileName, StringComparer.Ordinal)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private void Update(Func<StateFile, StateFile> change)
    {
        lock (_lock)
        {
            _state = change(_state);
            PersistLocked();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static SimulatedPrinterError Validate(StateFile state, int copies)
    {
        switch (state.Fault)
        {
            case SimulatedPrinterFault.Offline:
                return SimulatedPrinterError.Offline;
            case SimulatedPrinterFault.PaperJam:
                return SimulatedPrinterError.PaperJam;
            case SimulatedPrinterFault.CoverOpen:
                return SimulatedPrinterError.CoverOpen;
        }

        if (state.PaperRemaining < copies)
            return SimulatedPrinterError.NoPaper;
        if (state.InkRemaining < copies)
            return SimulatedPrinterError.NoInk;
        return SimulatedPrinterError.None;
    }

    private static SimulatedPrinterException CreateException(SimulatedPrinterError error, int paperRemaining, int inkRemaining, int copies) =>
        error switch
        {
            SimulatedPrinterError.Offline => new(error, "Simulated printer: offline."),
            SimulatedPrinterError.PaperJam => new(error, "Simulated printer: paper jam."),
            SimulatedPrinterError.CoverOpen => new(error, "Simulated printer: cover open."),
            SimulatedPrinterError.NoPaper => new(error, $"Simulated printer: not enough paper ({paperRemaining} sheet(s) left, {copies} needed)."),
            SimulatedPrinterError.NoInk => new(error, $"Simulated printer: not enough ink ({inkRemaining} print(s) left, {copies} needed)."),
            _ => new(error, "Simulated printer: cannot print."),
        };

    private static string ResolveDefaultDataRoot()
    {
        var portable = Environment.GetEnvironmentVariable("LUMIO_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(portable))
            return portable.Trim();
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumio");
    }

    private StateFile LoadState()
    {
        var primary = TryRead(_filePath);
        var backup = TryRead(_backupPath);
        if (primary is not null && backup is not null)
        {
            // Same crash-safety idea as the print quota: prefer the state showing more usage so an interrupted
            // write can never hand back paper or ink that was already printed.
            var primaryUsed = primary.PaperRemaining + primary.InkRemaining;
            var backupUsed = backup.PaperRemaining + backup.InkRemaining;
            return primaryUsed <= backupUsed ? primary : backup;
        }
        return primary ?? backup ?? new StateFile(PaperCapacity, InkCapacity, 0, SimulatedPrinterFault.None);
    }

    private static StateFile? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var parsed = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(path), JsonOptions);
            if (parsed is null)
                return null;
            return new StateFile(
                Math.Clamp(parsed.PaperRemaining, 0, PaperCapacity),
                Math.Clamp(parsed.InkRemaining, 0, InkCapacity),
                Math.Max(0, parsed.TotalPrinted),
                Enum.IsDefined(parsed.Fault) ? parsed.Fault : SimulatedPrinterFault.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void PersistLocked()
    {
        var payload = JsonSerializer.Serialize(_state, JsonOptions);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            WriteAtomic(_filePath, payload);
            WriteAtomic(_backupPath, payload);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the in-memory state; the next successful write catches up. Do not crash the booth.
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        var tempPath = path + ".tmp";
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }
        File.Move(tempPath, path, overwrite: true);
    }

    /// <summary>Sets the consumables directly (tests only).</summary>
    internal void SetStateForTesting(int paperRemaining, int inkRemaining, int totalPrinted = 0, SimulatedPrinterFault fault = SimulatedPrinterFault.None) =>
        Update(_ => new StateFile(
            Math.Clamp(paperRemaining, 0, PaperCapacity),
            Math.Clamp(inkRemaining, 0, InkCapacity),
            Math.Max(0, totalPrinted),
            fault));
}
