namespace Lumio.Printing;

/// <summary>
/// Printer availability reported by the driver or printer itself. <see cref="Unknown"/> means that the
/// platform/driver does not expose a reliable state (no paper detection is faked in that case).
/// </summary>
public enum PrinterStatusKind
{
    Unknown,
    Ready,
    PaperOut,
    PaperJam,
    Unavailable,
}

public sealed record PrinterStatus(PrinterStatusKind Kind, string? Detail = null)
{
    public static PrinterStatus Unknown { get; } = new(PrinterStatusKind.Unknown);
    public static PrinterStatus Ready { get; } = new(PrinterStatusKind.Ready);

    public bool IsReady => Kind == PrinterStatusKind.Ready;
    public bool IsPaperOut => Kind == PrinterStatusKind.PaperOut;
    public bool IsPaperJam => Kind == PrinterStatusKind.PaperJam;
    public bool IsUnavailable => Kind == PrinterStatusKind.Unavailable;
    public bool IsTemporarilyUnavailable => Kind is PrinterStatusKind.PaperOut or PrinterStatusKind.PaperJam or PrinterStatusKind.Unavailable;
}

/// <summary>
/// Small state machine used by the UI: a driver-reported paper-out/unavailable state hides the print button
/// until the printer reports ready again. If the platform cannot report a state, a failed print hides the
/// button only for a short retry delay and then lets the guest try again (never pretending to know why).
/// </summary>
public sealed class PrinterAvailabilityTracker
{
    public static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(8);

    public PrinterStatus Status { get; private set; } = PrinterStatus.Unknown;

    /// <summary>After a failed print with no reliable driver state, allow a new attempt after this time.</summary>
    public DateTime? RetryAfterUtc { get; private set; }

    public bool CanPrint(DateTime utcNow) =>
        Status.Kind is PrinterStatusKind.Ready or PrinterStatusKind.Unknown
        && (RetryAfterUtc is null || utcNow >= RetryAfterUtc.Value);

    public void ApplyStatus(PrinterStatus status, DateTime utcNow)
    {
        Status = status ?? PrinterStatus.Unknown;
        if (Status.Kind is PrinterStatusKind.PaperOut or PrinterStatusKind.PaperJam or PrinterStatusKind.Unavailable)
        {
            // A real driver state replaces any previous heuristic retry delay.
            RetryAfterUtc = null;
        }
        else if (Status.Kind == PrinterStatusKind.Ready && RetryAfterUtc is { } retry && utcNow >= retry)
        {
            RetryAfterUtc = null;
        }
    }

    public void ReportPrintSuccess()
    {
        Status = PrinterStatus.Ready;
        RetryAfterUtc = null;
    }

    public void ReportPrintFailure(DateTime utcNow, TimeSpan? retryDelay = null)
    {
        if (Status.Kind is PrinterStatusKind.Ready or PrinterStatusKind.Unknown)
            RetryAfterUtc = utcNow + (retryDelay ?? DefaultRetryDelay);
    }
}
