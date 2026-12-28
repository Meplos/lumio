using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Lumio.SimulatedPrinter;

/// <summary>
/// Minimal mDNS / DNS-SD responder advertising the simulated printer as <c>_ipp._tcp.local</c>.
/// Lumio's network printer discovery (and Bonjour / Android NSD / Avahi) then sees a normal IPP printer.
/// </summary>
public sealed class MdnsResponder : IAsyncDisposable
{
    public const string ServiceType = "_ipp._tcp.local";
    public static readonly IPAddress MulticastAddress = IPAddress.Parse("224.0.0.251");
    public const int MdnsPort = 5353;

    private const ushort TypeA = 1;
    private const ushort TypePTR = 12;
    private const ushort TypeTXT = 16;
    private const ushort TypeSRV = 33;
    private const ushort TypeAny = 255;
    private const ushort ClassIN = 1;
    private const ushort CacheFlushFlag = 0x8000;

    private readonly int _port;
    private readonly string _instanceName;
    private readonly string _modelName;
    private readonly string _resourcePath;
    private readonly string _hostFqdn;
    private readonly string _instanceFqdn;
    private readonly string _uuid;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();

    private UdpClient? _udp;
    private Task? _receiveTask;
    private Task? _announceTask;
    private int _disposed;

    public MdnsResponder(
        int port,
        string instanceName = SimulatedSelphyPrinter.PrinterName,
        string modelName = SimulatedSelphyPrinter.ModelName,
        string hostName = "lumio-selphy-sim.local",
        string resourcePath = IppPrinterServer.ResourcePath)
    {
        _port = port;
        _instanceName = instanceName;
        _modelName = modelName;
        _resourcePath = resourcePath.TrimStart('/');
        _hostFqdn = NormalizeHostName(hostName);
        _instanceFqdn = $"{_instanceName.Trim().TrimEnd('.')}.{ServiceType}";
        _uuid = Guid.NewGuid().ToString();
    }

    public string InstanceName => _instanceName;
    public string ModelName => _modelName;
    public string HostName => _hostFqdn;
    public int Port => _port;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_udp is not null)
            return;

        var udp = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            udp.Client.ExclusiveAddressUse = false;
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));

            foreach (var address in LocalIPv4Addresses())
            {
                try
                {
                    udp.Client.SetSocketOption(
                        SocketOptionLevel.IP,
                        SocketOptionName.AddMembership,
                        new MulticastOption(MulticastAddress, address));
                }
                catch (SocketException)
                {
                    // interface without multicast support
                }
            }
            try
            {
                udp.Client.SetSocketOption(
                    SocketOptionLevel.IP,
                    SocketOptionName.AddMembership,
                    new MulticastOption(MulticastAddress));
            }
            catch (SocketException)
            {
                // default interface already joined above
            }

            udp.MulticastLoopback = true;
            _udp = udp;
        }
        catch
        {
            udp.Dispose();
            throw;
        }

        _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        _announceTask = Task.Run(() => AnnouncementLoopAsync(_cts.Token));
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>Builds the DNS response for an incoming mDNS query, or null when the query is not for us.</summary>
    internal byte[]? BuildResponseForQuery(byte[] query, IPEndPoint sender, IPAddress? overrideAddress = null)
    {
        if (!TryParseQuery(query, out var queryId, out _, out var questions))
            return null;

        var matches = false;
        foreach (var question in questions)
        {
            var name = question.Name.TrimEnd('.');
            if (name.Equals(ServiceType, StringComparison.OrdinalIgnoreCase)
                && (question.Type is TypePTR or TypeAny))
                matches = true;
            else if (name.Equals(_instanceFqdn, StringComparison.OrdinalIgnoreCase)
                && (question.Type is TypeSRV or TypeTXT or TypeAny))
                matches = true;
            else if (name.Equals(_hostFqdn, StringComparison.OrdinalIgnoreCase)
                && (question.Type is TypeA or TypeAny))
                matches = true;
        }
        if (!matches)
            return null;

        var legacy = sender.Port != MdnsPort;
        var addresses = overrideAddress is not null
            ? [overrideAddress]
            : SelectAddresses(sender.Address);
        return BuildResponse(
            legacy ? queryId : (ushort)0,
            legacy,
            questions,
            addresses,
            ttl: legacy ? 10u : 120u,
            goodbye: false);
    }

    internal byte[] BuildAnnouncement(bool goodbye = false)
    {
        var addresses = LocalIPv4Addresses();
        if (addresses.Length == 0)
            addresses = [IPAddress.Loopback];
        return BuildResponse(0, legacy: false, questions: null, addresses, ttl: 120u, goodbye);
    }

    private byte[] BuildResponse(
        ushort id,
        bool legacy,
        List<DnsQuestion>? questions,
        IPAddress[] addresses,
        uint ttl,
        bool goodbye)
    {
        var answers = goodbye ? 1 : 3 + addresses.Length;
        using var stream = new MemoryStream();

        WriteUInt16(stream, id);
        WriteUInt16(stream, 0x8400); // QR + AA
        WriteUInt16(stream, legacy && questions is not null ? (ushort)questions.Count : (ushort)0);
        WriteUInt16(stream, (ushort)answers);
        WriteUInt16(stream, 0);
        WriteUInt16(stream, 0);

        if (legacy && questions is not null)
        {
            foreach (var question in questions)
            {
                WriteName(stream, question.Name);
                WriteUInt16(stream, question.Type);
                WriteUInt16(stream, (ushort)(question.Class & 0x7FFF));
            }
        }

        var ptrTtl = goodbye ? 0u : ttl;
        var uniqueClass = legacy ? ClassIN : (ushort)(ClassIN | CacheFlushFlag);

        // PTR _ipp._tcp.local -> instance
        WriteRecord(stream, ServiceType, TypePTR, ClassIN, ptrTtl, rdata => WriteName(rdata, _instanceFqdn));
        if (goodbye)
            return stream.ToArray();

        // SRV instance -> host:port
        WriteRecord(stream, _instanceFqdn, TypeSRV, uniqueClass, ttl, rdata =>
        {
            WriteUInt16(rdata, 0); // priority
            WriteUInt16(rdata, 0); // weight
            WriteUInt16(rdata, (ushort)_port);
            WriteName(rdata, _hostFqdn);
        });

        // TXT instance -> rp / ty / ...
        WriteRecord(stream, _instanceFqdn, TypeTXT, uniqueClass, ttl, rdata =>
        {
            foreach (var entry in TxtEntries())
            {
                var bytes = Encoding.UTF8.GetBytes(entry);
                if (bytes.Length > 255)
                    continue;
                rdata.WriteByte((byte)bytes.Length);
                rdata.Write(bytes, 0, bytes.Length);
            }
        });

        // A host -> IPv4 address(es)
        foreach (var address in addresses)
        {
            var bytes = address.GetAddressBytes();
            WriteRecord(stream, _hostFqdn, TypeA, uniqueClass, ttl, rdata => rdata.Write(bytes, 0, bytes.Length));
        }

        return stream.ToArray();
    }

    private IEnumerable<string> TxtEntries()
    {
        yield return "txtvers=1";
        yield return "qtotal=1";
        yield return $"rp={_resourcePath}";
        yield return $"ty={_modelName}";
        yield return $"product=({_modelName})";
        yield return "pdl=image/jpeg";
        yield return "Color=T";
        yield return "Duplex=F";
        yield return "Scan=F";
        yield return $"UUID={_uuid}";
    }

    private IPAddress[] SelectAddresses(IPAddress senderAddress)
    {
        if (senderAddress.AddressFamily == AddressFamily.InterNetwork)
        {
            if (IPAddress.IsLoopback(senderAddress))
                return [IPAddress.Loopback];

            var local = ResolveLocalAddress(senderAddress);
            if (local is not null)
                return [local];
        }

        var all = LocalIPv4Addresses();
        return all.Length > 0 ? all : [IPAddress.Loopback];
    }

    private static IPAddress? ResolveLocalAddress(IPAddress remote)
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(new IPEndPoint(remote, 9));
            return ((IPEndPoint)probe.LocalEndPoint!).Address;
        }
        catch
        {
            return null;
        }
    }

    private async Task AnnouncementLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            var announcement = BuildAnnouncement();
            await SendMulticastAsync(announcement, cancellationToken).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            await SendMulticastAsync(announcement, cancellationToken).ConfigureAwait(false);

            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
                await SendMulticastAsync(BuildAnnouncement(), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await _udp!.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;
                try { await Task.Delay(50, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            try
            {
                var response = BuildResponseForQuery(result.Buffer, result.RemoteEndPoint);
                if (response is null)
                    continue;

                var legacy = result.RemoteEndPoint.Port != MdnsPort;
                var unicastRequested = legacy || QueryRequestsUnicast(result.Buffer);
                if (unicastRequested)
                    await SendToAsync(response, result.RemoteEndPoint, cancellationToken).ConfigureAwait(false);
                else
                    await SendMulticastAsync(response, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // malformed packet or transient send error: keep serving
            }
        }
    }

    private async Task SendToAsync(byte[] data, IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_udp is not null)
                await _udp.Client.SendToAsync(data, SocketFlags.None, endpoint, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task SendMulticastAsync(byte[] data, CancellationToken cancellationToken)
    {
        var endpoint = new IPEndPoint(MulticastAddress, MdnsPort);
        var interfaces = LocalIPv4Addresses();

        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_udp is null)
                return;
            if (interfaces.Length == 0)
            {
                await _udp.Client.SendToAsync(data, SocketFlags.None, endpoint, cancellationToken).ConfigureAwait(false);
                return;
            }

            foreach (var local in interfaces)
            {
                try
                {
                    _udp.Client.SetSocketOption(
                        SocketOptionLevel.IP,
                        SocketOptionName.MulticastInterface,
                        local.GetAddressBytes());
                    await _udp.Client.SendToAsync(data, SocketFlags.None, endpoint, cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // interface gone or multicast not supported
                }
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    internal static IPAddress[] LocalIPv4Addresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.SupportsMulticast)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .Distinct()
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static bool TryParseQuery(byte[] packet, out ushort id, out bool isResponse, out List<DnsQuestion> questions)
    {
        id = 0;
        isResponse = false;
        questions = [];
        if (packet.Length < 12)
            return false;

        id = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(0, 2));
        var flags = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2, 2));
        isResponse = (flags & 0x8000) != 0;
        if (isResponse)
            return false;

        var questionCount = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4, 2));
        var pos = 12;
        for (var i = 0; i < questionCount; i++)
        {
            if (!TryReadName(packet, ref pos, out var name) || pos + 4 > packet.Length)
                break;
            var type = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(pos, 2));
            var cls = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(pos + 2, 2));
            pos += 4;
            questions.Add(new DnsQuestion(name, type, cls));
        }
        return questions.Count > 0;
    }

    private static bool QueryRequestsUnicast(byte[] packet)
    {
        return TryParseQuery(packet, out _, out _, out var questions)
               && questions.Any(q => (q.Class & 0x8000) != 0);
    }

    private static bool TryReadName(byte[] packet, ref int pos, out string name)
    {
        var labels = new List<string>();
        var jumped = false;
        var cursor = pos;
        for (var guard = 0; guard < 64 && cursor < packet.Length; guard++)
        {
            var length = packet[cursor];
            if (length == 0)
            {
                cursor++;
                break;
            }
            if ((length & 0xC0) == 0xC0)
            {
                if (cursor + 1 >= packet.Length)
                    break;
                var target = ((length & 0x3F) << 8) | packet[cursor + 1];
                if (!jumped)
                    pos = cursor + 2;
                jumped = true;
                cursor = target;
                continue;
            }
            if (cursor + 1 + length > packet.Length)
                break;
            labels.Add(Encoding.UTF8.GetString(packet, cursor + 1, length));
            cursor += 1 + length;
        }
        if (!jumped)
            pos = cursor;
        name = string.Join('.', labels);
        return labels.Count > 0;
    }

    private static string NormalizeHostName(string hostName)
    {
        var trimmed = hostName.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(trimmed))
            trimmed = "lumio-selphy-sim";
        if (!trimmed.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            trimmed += ".local";
        return trimmed;
    }

    private static void WriteRecord(Stream stream, string name, ushort type, ushort @class, uint ttl, Action<MemoryStream> writeRdata)
    {
        using var rdata = new MemoryStream();
        writeRdata(rdata);
        var bytes = rdata.ToArray();

        WriteName(stream, name);
        WriteUInt16(stream, type);
        WriteUInt16(stream, @class);
        WriteUInt32(stream, ttl);
        WriteUInt16(stream, (ushort)bytes.Length);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void WriteName(Stream stream, string name)
    {
        foreach (var label in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            var length = Math.Min(bytes.Length, 63);
            stream.WriteByte((byte)length);
            stream.Write(bytes, 0, length);
        }
        stream.WriteByte(0);
    }

    private static void WriteUInt16(Stream stream, ushort value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cts.Cancel();
        try
        {
            if (_udp is not null)
                await SendMulticastAsync(BuildAnnouncement(goodbye: true), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // best effort goodbye
        }

        try { _udp?.Dispose(); } catch { }
        try { if (_receiveTask is not null) await _receiveTask.ConfigureAwait(false); } catch { }
        try { if (_announceTask is not null) await _announceTask.ConfigureAwait(false); } catch { }
        _cts.Dispose();
        _sendGate.Dispose();
    }

    private sealed record DnsQuestion(string Name, ushort Type, ushort Class);
}
