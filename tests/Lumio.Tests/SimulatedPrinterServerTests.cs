using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Lumio.Printing;
using Lumio.SimulatedPrinter;
using Xunit;

namespace Lumio.Tests;

public sealed class SimulatedPrinterServerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lumio-sim-host-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 0xFF, 0xD9];

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<SimulatedPrinterHost> StartHostAsync()
    {
        var options = new SimulatedPrinterOptions
        {
            Port = GetFreePort(),
            ListenAddress = IPAddress.Loopback,
            EnableMdns = false,
            StatePath = Path.Combine(_root, "state.json"),
            PrintsDirectory = Path.Combine(_root, "prints"),
            PrintDelay = TimeSpan.Zero,
            PerSheetDelay = TimeSpan.Zero,
        };
        return await SimulatedPrinterHost.StartAsync(options);
    }

    [Fact]
    public async Task Lumio_PrintsThroughIpp_AndSimulatorSavesPrints()
    {
        await using var host = await StartHostAsync();

        var status = await IppPrintClient.GetPrinterStatusAsync(host.LoopbackUri);
        Assert.Equal(PrinterStatusKind.Ready, status.Kind);

        await IppPrintClient.PrintJpegAsync(host.LoopbackUri, _jpeg, copies: 2, borderless: false);

        var printerStatus = host.Printer.GetStatus();
        Assert.Equal(SimulatedSelphyPrinter.PaperCapacity - 2, printerStatus.PaperRemaining);
        Assert.Equal(SimulatedSelphyPrinter.InkCapacity - 2, printerStatus.InkRemaining);
        Assert.Equal(2, printerStatus.TotalPrinted);
        var files = Directory.GetFiles(host.Printer.PrintsDirectory, "*.jpg");
        Assert.Equal(2, files.Length);
        foreach (var file in files)
            Assert.Equal(_jpeg, await File.ReadAllBytesAsync(file));

        await IppPrintClient.ValidateJobAsync(host.LoopbackUri, borderless: true);
        Assert.Equal(2, host.Printer.GetStatus().TotalPrinted);
    }

    [Fact]
    public async Task Lumio_Status_ReflectsSimulatedFaultsAndConsumables()
    {
        await using var host = await StartHostAsync();

        host.Printer.SetFault(SimulatedPrinterFault.PaperJam);
        Assert.Equal(PrinterStatusKind.PaperJam, (await IppPrintClient.GetPrinterStatusAsync(host.LoopbackUri)).Kind);

        host.Printer.SetFault(SimulatedPrinterFault.Offline);
        Assert.Equal(PrinterStatusKind.Unavailable, (await IppPrintClient.GetPrinterStatusAsync(host.LoopbackUri)).Kind);

        host.Printer.SetFault(SimulatedPrinterFault.CoverOpen);
        Assert.Equal(PrinterStatusKind.Unavailable, (await IppPrintClient.GetPrinterStatusAsync(host.LoopbackUri)).Kind);

        host.Printer.SetFault(SimulatedPrinterFault.None);
        host.Printer.SetStateForTesting(paperRemaining: 0, inkRemaining: SimulatedSelphyPrinter.InkCapacity);
        Assert.Equal(PrinterStatusKind.PaperOut, (await IppPrintClient.GetPrinterStatusAsync(host.LoopbackUri)).Kind);

        host.Printer.SetStateForTesting(paperRemaining: SimulatedSelphyPrinter.PaperCapacity, inkRemaining: 0);
        Assert.Equal(PrinterStatusKind.Unavailable, (await IppPrintClient.GetPrinterStatusAsync(host.LoopbackUri)).Kind);
    }

    [Fact]
    public async Task PrintJob_IsRejectedByFault_WithoutConsumingPaperOrInk()
    {
        await using var host = await StartHostAsync();
        host.Printer.SetFault(SimulatedPrinterFault.PaperJam);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            IppPrintClient.PrintJpegAsync(host.LoopbackUri, _jpeg, copies: 1, borderless: true));
        Assert.Contains("paper jam", ex.Message, StringComparison.OrdinalIgnoreCase);

        var status = host.Printer.GetStatus();
        Assert.Equal(SimulatedSelphyPrinter.PaperCapacity, status.PaperRemaining);
        Assert.Equal(SimulatedSelphyPrinter.InkCapacity, status.InkRemaining);
        Assert.Equal(0, status.TotalPrinted);
        Assert.False(Directory.Exists(host.Printer.PrintsDirectory) && Directory.GetFiles(host.Printer.PrintsDirectory).Length > 0);
    }

    [Fact]
    public async Task ControlApi_ChangesFaultAndRefills()
    {
        await using var host = await StartHostAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{host.Port}") };

        var post = await http.PostAsync("/api/fault", new StringContent("PaperJam"));
        post.EnsureSuccessStatusCode();
        Assert.Equal(SimulatedPrinterFault.PaperJam, host.Printer.GetStatus().Fault);

        (await http.PostAsync("/api/reset", content: null)).EnsureSuccessStatusCode();
        var status = await http.GetStringAsync("/api/status");
        Assert.Contains("\"fault\":\"None\"", status);
        Assert.Contains("\"paperRemaining\":108", status);
    }

    [Fact]
    public void MdnsResponder_IsDiscoveredByLumio_AsWlanSelphy()
    {
        var responder = new MdnsResponder(
            port: 43210,
            instanceName: SimulatedSelphyPrinter.PrinterName,
            modelName: SimulatedSelphyPrinter.ModelName);
        var query = BuildMdnsQuery(0x1234, MdnsResponder.ServiceType, type: 12, @class: 0x8001);
        var sender = new IPEndPoint(IPAddress.Parse("192.168.1.50"), 40000);
        var localAddress = IPAddress.Parse("192.168.1.20");

        var response = responder.BuildResponseForQuery(query, sender, localAddress);

        Assert.NotNull(response);
        Assert.Equal(0x1234, BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(0, 2)));
        Assert.Equal(0x8400, BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(2, 2)));

        NetworkPrinterDiscovery.ResetForTests();
        NetworkPrinterDiscovery.ParseResponse(response!, localAddress);

        Assert.True(NetworkPrinterDiscovery.TryGetUri(SimulatedSelphyPrinter.ModelName + NetworkPrinterDiscovery.NameSuffix, out var uri));
        Assert.Equal("http://192.168.1.20:43210/ipp/print", uri.ToString());
        Assert.True(SelphyPrintService.IsSelphyName(SimulatedSelphyPrinter.ModelName + NetworkPrinterDiscovery.NameSuffix));
        NetworkPrinterDiscovery.ResetForTests();
    }

    [Fact]
    public void MdnsResponder_MulticastQuery_IsAnsweredWithoutLegacyEcho()
    {
        var responder = new MdnsResponder(port: 43210);
        var query = BuildMdnsQuery(0x1234, MdnsResponder.ServiceType, type: 12, @class: 1);
        var sender = new IPEndPoint(IPAddress.Parse("192.168.1.50"), MdnsResponder.MdnsPort);

        var response = responder.BuildResponseForQuery(query, sender, IPAddress.Parse("192.168.1.20"));

        Assert.NotNull(response);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(0, 2)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(4, 2))); // no echoed questions
    }

    [Fact]
    public void MdnsResponder_IgnoresUnrelatedQueries()
    {
        var responder = new MdnsResponder(port: 43210);
        var query = BuildMdnsQuery(0x1234, "_http._tcp.local", type: 12, @class: 0x8001);

        Assert.Null(responder.BuildResponseForQuery(query, new IPEndPoint(IPAddress.Loopback, 40000)));
    }

    private static byte[] BuildMdnsQuery(ushort id, string name, ushort type, ushort @class)
    {
        using var stream = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header[0..2], id);
        BinaryPrimitives.WriteUInt16BigEndian(header[4..6], 1);
        stream.Write(header);

        foreach (var label in name.Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }
        stream.WriteByte(0);

        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(tail[0..2], type);
        BinaryPrimitives.WriteUInt16BigEndian(tail[2..4], @class);
        stream.Write(tail);
        return stream.ToArray();
    }
}
