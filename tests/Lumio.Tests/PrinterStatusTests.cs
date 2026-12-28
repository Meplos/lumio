using System.Buffers.Binary;
using System.Text;
using Lumio.Printing;
using Xunit;

namespace Lumio.Tests;

public sealed class PrinterStatusTests
{
    private static byte[] BuildIppResponse(ushort statusCode, params (byte Tag, string Name, byte[] Value)[] attributes)
    {
        using var ms = new MemoryStream();
        var header = new byte[8];
        header[0] = 2;
        header[1] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2, 2), statusCode);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4, 4), 1);
        ms.Write(header);
        ms.WriteByte(0x04); // printer attributes group

        var length = new byte[2];
        foreach (var (tag, name, value) in attributes)
        {
            ms.WriteByte(tag);
            var nameBytes = Encoding.ASCII.GetBytes(name);
            BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)nameBytes.Length);
            ms.Write(length);
            ms.Write(nameBytes);
            BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)value.Length);
            ms.Write(length);
            ms.Write(value);
        }

        ms.WriteByte(0x03);
        return ms.ToArray();
    }

    private static byte[] Int(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Text(string value) => Encoding.UTF8.GetBytes(value);

    [Fact]
    public void IppStatus_IdleWithNoReason_IsReady()
    {
        var body = BuildIppResponse(0x0000,
            (0x21, "printer-state", Int(3)),
            (0x44, "printer-state-reasons", Text("none")),
            (0x22, "printer-is-accepting-jobs", [1]));

        Assert.Equal(PrinterStatusKind.Ready, IppPrintClient.ParsePrinterStatusResponse(body).Kind);
    }

    [Fact]
    public void IppStatus_MediaEmpty_IsPaperOut()
    {
        var body = BuildIppResponse(0x0000,
            (0x21, "printer-state", Int(4)),
            (0x44, "printer-state-reasons", Text("media-empty")),
            (0x22, "printer-is-accepting-jobs", [1]));

        Assert.Equal(PrinterStatusKind.PaperOut, IppPrintClient.ParsePrinterStatusResponse(body).Kind);
    }

    [Fact]
    public void IppStatus_AdditionalReasonValues_AreParsed()
    {
        var body = BuildIppResponse(0x0000,
            (0x21, "printer-state", Int(5)),
            (0x44, "printer-state-reasons", Text("none")),
            (0x44, "", Text("media-jam")),
            (0x22, "printer-is-accepting-jobs", [1]));

        Assert.Equal(PrinterStatusKind.PaperJam, IppPrintClient.ParsePrinterStatusResponse(body).Kind);
    }

    [Fact]
    public void IppStatus_NotAcceptingJobs_IsUnavailable()
    {
        var body = BuildIppResponse(0x0000,
            (0x21, "printer-state", Int(3)),
            (0x44, "printer-state-reasons", Text("none")),
            (0x22, "printer-is-accepting-jobs", [0]));

        Assert.Equal(PrinterStatusKind.Unavailable, IppPrintClient.ParsePrinterStatusResponse(body).Kind);
    }

    [Fact]
    public void IppStatus_OperationNotSupported_IsUnknown()
    {
        var body = BuildIppResponse(0x0503);

        Assert.Equal(PrinterStatusKind.Unknown, IppPrintClient.ParsePrinterStatusResponse(body).Kind);
    }

    [Fact]
    public void CupsStatus_ParsesDriverReportedStates()
    {
        Assert.Equal(PrinterStatusKind.PaperOut,
            SelphyPrintService.ParseCupsStatus("printer Selphy is out of paper. enabled since now", 0).Kind);
        Assert.Equal(PrinterStatusKind.PaperJam,
            SelphyPrintService.ParseCupsStatus("printer Selphy is jammed", 0).Kind);
        Assert.Equal(PrinterStatusKind.Unavailable,
            SelphyPrintService.ParseCupsStatus("printer Selphy disabled since yesterday", 0).Kind);
        Assert.Equal(PrinterStatusKind.Ready,
            SelphyPrintService.ParseCupsStatus("printer Selphy is idle. enabled since now", 0).Kind);
        Assert.Equal(PrinterStatusKind.Unknown,
            SelphyPrintService.ParseCupsStatus("", 0).Kind);
    }

    [Fact]
    public void Tracker_DriverReportedPaperOut_HidesUntilReadyAgain()
    {
        var tracker = new PrinterAvailabilityTracker();
        var now = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

        Assert.True(tracker.CanPrint(now)); // unknown state must not fake paper-out

        tracker.ApplyStatus(new PrinterStatus(PrinterStatusKind.PaperOut), now);
        Assert.False(tracker.CanPrint(now));
        Assert.False(tracker.CanPrint(now.AddMinutes(10)));

        tracker.ApplyStatus(PrinterStatus.Ready, now.AddMinutes(11));
        Assert.True(tracker.CanPrint(now.AddMinutes(11)));
    }

    [Fact]
    public void Tracker_FailedPrintWithoutDriverState_ReappearsAfterRetryDelay()
    {
        var tracker = new PrinterAvailabilityTracker();
        var now = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

        tracker.ReportPrintFailure(now, retryDelay: TimeSpan.FromSeconds(8));
        Assert.False(tracker.CanPrint(now));
        Assert.False(tracker.CanPrint(now.AddSeconds(7)));
        Assert.True(tracker.CanPrint(now.AddSeconds(8)));
    }

    [Fact]
    public void Tracker_SuccessAfterFailure_RestoresPrinting()
    {
        var tracker = new PrinterAvailabilityTracker();
        var now = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

        tracker.ReportPrintFailure(now);
        tracker.ReportPrintSuccess();

        Assert.True(tracker.CanPrint(now));
        Assert.True(tracker.Status.IsReady);
    }
}
