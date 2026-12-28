using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lumio.SimulatedPrinter;

public sealed class SimulatedPrinterOptions
{
    public int Port { get; set; } = 631;
    public IPAddress ListenAddress { get; set; } = IPAddress.Any;
    public bool EnableMdns { get; set; } = true;
    public string? StatePath { get; set; }
    public string? PrintsDirectory { get; set; }
    public string InstanceName { get; set; } = SimulatedSelphyPrinter.PrinterName;
    public string ModelName { get; set; } = SimulatedSelphyPrinter.ModelName;
    public string HostName { get; set; } = "lumio-selphy-sim.local";
    public TimeSpan? PrintDelay { get; set; }
    public TimeSpan? PerSheetDelay { get; set; }
}

/// <summary>
/// Runs the simulated Canon SELPHY as a standalone network printer: HTTP/IPP endpoint + mDNS advertisement,
/// plus a small control page/API to change paper/ink/faults while testing.
/// </summary>
public sealed class SimulatedPrinterHost : IAsyncDisposable
{
    private static readonly JsonSerializerOptions ApiJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly SimulatedPrinterOptions _options;
    private readonly IppPrinterServer _ipp;
    private WebApplication? _app;
    private MdnsResponder? _mdns;

    private SimulatedPrinterHost(SimulatedSelphyPrinter printer, IppPrinterServer ipp, SimulatedPrinterOptions options)
    {
        Printer = printer;
        _ipp = ipp;
        _options = options;
        Port = options.Port;
    }

    public SimulatedSelphyPrinter Printer { get; }
    public IppPrinterServer Ipp => _ipp;
    public int Port { get; }

    /// <summary>Loopback HTTP URI of the IPP endpoint (useful for tests and local clients).</summary>
    public Uri LoopbackUri => new($"http://127.0.0.1:{Port}/{IppPrinterServer.ResourcePath}");

    /// <summary>Set when the mDNS socket could not be opened; the IPP endpoint still works.</summary>
    public string? MdnsWarning { get; private set; }

    public static async Task<SimulatedPrinterHost> StartAsync(SimulatedPrinterOptions options, CancellationToken cancellationToken = default)
    {
        if (options.Port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options), "Port must be between 1 and 65535.");

        var printer = new SimulatedSelphyPrinter(options.StatePath, options.PrintsDirectory);
        if (options.PrintDelay is { } printDelay)
            printer.PrintDelay = printDelay;
        if (options.PerSheetDelay is { } perSheetDelay)
            printer.PerSheetDelay = perSheetDelay;

        var ipp = new IppPrinterServer(printer, options.ModelName, options.InstanceName);
        var host = new SimulatedPrinterHost(printer, ipp, options);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 64 * 1024 * 1024;
            kestrel.Listen(options.ListenAddress, options.Port);
        });

        var app = builder.Build();
        app.Run(host.HandleHttpAsync);
        host._app = app;

        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (options.EnableMdns)
        {
            var mdns = new MdnsResponder(host.Port, options.InstanceName, options.ModelName, options.HostName);
            try
            {
                await mdns.StartAsync(cancellationToken).ConfigureAwait(false);
                host._mdns = mdns;
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                await mdns.DisposeAsync().ConfigureAwait(false);
                host.MdnsWarning = ex.Message;
            }
        }

        return host;
    }

    public Task WaitForShutdownAsync(CancellationToken cancellationToken = default) =>
        _app?.WaitForShutdownAsync(cancellationToken) ?? Task.CompletedTask;

    private async Task HandleHttpAsync(HttpContext context)
    {
        var path = (context.Request.Path.Value ?? "/").TrimEnd('/');
        if (path.Length == 0)
            path = "/";

        if (path.Equals($"/{IppPrinterServer.ResourcePath}", StringComparison.OrdinalIgnoreCase))
        {
            await HandleIppAsync(context).ConfigureAwait(false);
            return;
        }

        switch (path)
        {
            case "/" when HttpMethods.IsGet(context.Request.Method):
                await WriteTextAsync(context, ControlPage.Html, "text/html; charset=utf-8").ConfigureAwait(false);
                return;
            case "/api/status" when HttpMethods.IsGet(context.Request.Method):
                await WriteJsonAsync(context, BuildStatusPayload()).ConfigureAwait(false);
                return;
            case "/api/refill-paper" when HttpMethods.IsPost(context.Request.Method):
                Printer.RefillPaper();
                await WriteJsonAsync(context, BuildStatusPayload()).ConfigureAwait(false);
                return;
            case "/api/refill-ink" when HttpMethods.IsPost(context.Request.Method):
                Printer.RefillInk();
                await WriteJsonAsync(context, BuildStatusPayload()).ConfigureAwait(false);
                return;
            case "/api/reset" when HttpMethods.IsPost(context.Request.Method):
                Printer.Reset();
                await WriteJsonAsync(context, BuildStatusPayload()).ConfigureAwait(false);
                return;
            case "/api/fault" when HttpMethods.IsPost(context.Request.Method):
                await HandleSetFaultAsync(context).ConfigureAwait(false);
                return;
            case "/prints/latest" when HttpMethods.IsGet(context.Request.Method):
                await HandleLatestPrintAsync(context).ConfigureAwait(false);
                return;
        }

        if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/prints/", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteJsonAsync(context, new { error = "Not found" }).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await WriteTextAsync(context, "Not found", "text/plain; charset=utf-8").ConfigureAwait(false);
    }

    private async Task HandleIppAsync(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            await WriteTextAsync(context, "IPP requires POST", "text/plain; charset=utf-8").ConfigureAwait(false);
            return;
        }

        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body, context.RequestAborted).ConfigureAwait(false);
        var hostHeader = context.Request.Host.Value;
        if (string.IsNullOrWhiteSpace(hostHeader))
            hostHeader = $"localhost:{Port}";

        var response = await _ipp.HandleAsync(body.ToArray(), hostHeader, Port, context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = IppPrinterServer.IppContentType;
        context.Response.ContentLength = response.Length;
        await context.Response.Body.WriteAsync(response, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleSetFaultAsync(HttpContext context)
    {
        var value = context.Request.Query["fault"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(value))
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            value = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
        }
        value = value.Trim();

        if (!TryParseFault(value, out var fault))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = $"Unknown fault '{value}'. Use none, offline, paperjam or coveropen." }).ConfigureAwait(false);
            return;
        }

        Printer.SetFault(fault);
        await WriteJsonAsync(context, BuildStatusPayload()).ConfigureAwait(false);
    }

    private async Task HandleLatestPrintAsync(HttpContext context)
    {
        var path = Printer.GetLatestPrintPath();
        if (path is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(path, context.RequestAborted).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "image/jpeg";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.ContentLength = bytes.Length;
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        }
    }

    private object BuildStatusPayload()
    {
        var status = Printer.GetStatus();
        var (_, _, _, message) = IppPrinterServer.DescribeStatus(status);
        return new
        {
            printer = _options.InstanceName,
            model = _options.ModelName,
            paperRemaining = status.PaperRemaining,
            paperCapacity = SimulatedSelphyPrinter.PaperCapacity,
            inkRemaining = status.InkRemaining,
            inkCapacity = SimulatedSelphyPrinter.InkCapacity,
            totalPrinted = status.TotalPrinted,
            fault = status.Fault.ToString(),
            isPrinting = status.IsPrinting,
            printingCopies = status.PrintingCopies,
            message,
            printsDirectory = Printer.PrintsDirectory,
            port = Port,
            ippPath = $"/{IppPrinterServer.ResourcePath}",
        };
    }

    private static bool TryParseFault(string value, out SimulatedPrinterFault fault)
    {
        var normalized = value.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);
        switch (normalized.ToLowerInvariant())
        {
            case "":
            case "none":
            case "ok":
            case "ready":
                fault = SimulatedPrinterFault.None;
                return true;
            case "offline":
                fault = SimulatedPrinterFault.Offline;
                return true;
            case "paperjam":
            case "jam":
                fault = SimulatedPrinterFault.PaperJam;
                return true;
            case "coveropen":
            case "cover":
            case "open":
                fault = SimulatedPrinterFault.CoverOpen;
                return true;
            default:
                return Enum.TryParse(value, ignoreCase: true, out fault) && Enum.IsDefined(fault);
        }
    }

    private static async Task WriteJsonAsync(HttpContext context, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, ApiJsonOptions);
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task WriteTextAsync(HttpContext context, string text, string contentType)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        context.Response.ContentType = contentType;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_mdns is not null)
        {
            try { await _mdns.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (_app is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _app.StopAsync(timeout.Token).ConfigureAwait(false);
            }
            catch
            {
            }
            try { await _app.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }
}
