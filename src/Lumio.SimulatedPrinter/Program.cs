using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Lumio.SimulatedPrinter;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (!TryParseArgs(args, out var options, out var portSpecified, out var showHelp, out var error))
        {
            Console.Error.WriteLine(error);
            PrintUsage();
            return 2;
        }

        if (showHelp)
        {
            PrintUsage();
            return 0;
        }

        SimulatedPrinterHost? host = null;
        Exception? lastError = null;
        var candidatePorts = portSpecified ? [options.Port] : new[] { 631, 8631 };
        foreach (var port in candidatePorts)
        {
            options.Port = port;
            try
            {
                host = await SimulatedPrinterHost.StartAsync(options);
                lastError = null;
                break;
            }
            catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                lastError = ex;
                if (portSpecified)
                    break;
            }
        }

        if (host is null)
        {
            Console.Error.WriteLine($"Could not start the simulated printer: {lastError?.Message ?? "unknown error"}");
            return 1;
        }

        await using (host)
        {
            PrintBanner(host, options);

            host.Printer.Changed += (_, _) => PrintStatusLine(host.Printer);

            using var shutdown = new CancellationTokenSource();
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                shutdown.Cancel();
            };

            if (!Console.IsInputRedirected)
                _ = Task.Run(() => ConsoleCommandLoopAsync(host, shutdown));

            try
            {
                await Task.Delay(Timeout.Infinite, shutdown.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Simulated printer stopped: {ex.Message}");
            }
        }

        return 0;
    }

    private static void PrintBanner(SimulatedPrinterHost host, SimulatedPrinterOptions options)
    {
        var status = host.Printer.GetStatus();
        Console.WriteLine($"Lumio simulated printer \"{options.InstanceName}\"");
        Console.WriteLine($"  IPP endpoint : ipp://<this-computer>:{host.Port}/{IppPrinterServer.ResourcePath}");
        Console.WriteLine($"  Control page : http://localhost:{host.Port}/");
        Console.WriteLine($"  Prints folder: {host.Printer.PrintsDirectory}");
        Console.WriteLine($"  Paper / ink  : {status.PaperRemaining}/{SimulatedSelphyPrinter.PaperCapacity} sheets, {status.InkRemaining}/{SimulatedSelphyPrinter.InkCapacity} prints");
        if (options.EnableMdns && host.MdnsWarning is not null)
        {
            Console.WriteLine($"  mDNS warning : {host.MdnsWarning}");
            Console.WriteLine("                 IPP still works, but Lumio's automatic network discovery may not find it.");
        }
        else if (options.EnableMdns)
        {
            Console.WriteLine("  mDNS         : advertising _ipp._tcp.local");
            Console.WriteLine($"                 Lumio discovers it as \"{options.ModelName}{LumioSuffix}\"");
        }
        else
        {
            Console.WriteLine("  mDNS         : disabled (--no-mdns)");
        }

        Console.WriteLine();
        Console.WriteLine("Commands: status, paper, ink, fault <none|offline|paperjam|coveropen>, reset, prints, quit");
        Console.WriteLine("Press Ctrl+C to stop.");
        Console.WriteLine();
    }

    private const string LumioSuffix = " (WLAN)";

    private static async Task ConsoleCommandLoopAsync(SimulatedPrinterHost host, CancellationTokenSource shutdown)
    {
        while (!shutdown.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await Task.Run(Console.ReadLine, shutdown.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                break;
            }

            if (line is null)
                break; // stdin closed, keep serving until Ctrl+C
            var command = line.Trim();
            if (command.Length == 0)
                continue;

            if (command.Equals("quit", StringComparison.OrdinalIgnoreCase)
                || command.Equals("exit", StringComparison.OrdinalIgnoreCase))
            {
                shutdown.Cancel();
                break;
            }

            if (command.Equals("help", StringComparison.OrdinalIgnoreCase) || command == "?")
            {
                Console.WriteLine("Commands: status, paper, ink, fault <none|offline|paperjam|coveropen>, reset, prints, quit");
                continue;
            }

            if (command.Equals("status", StringComparison.OrdinalIgnoreCase))
            {
                PrintStatusLine(host.Printer);
                continue;
            }

            if (command.Equals("paper", StringComparison.OrdinalIgnoreCase))
            {
                host.Printer.RefillPaper();
                Console.WriteLine("Paper reloaded: 108 sheets.");
                continue;
            }

            if (command.Equals("ink", StringComparison.OrdinalIgnoreCase))
            {
                host.Printer.RefillInk();
                Console.WriteLine("Ink replaced: 108 prints.");
                continue;
            }

            if (command.Equals("reset", StringComparison.OrdinalIgnoreCase))
            {
                host.Printer.Reset();
                Console.WriteLine("Simulated printer reset.");
                continue;
            }

            if (command.Equals("prints", StringComparison.OrdinalIgnoreCase))
            {
                var latest = host.Printer.GetLatestPrintPath();
                Console.WriteLine($"Prints folder: {host.Printer.PrintsDirectory}");
                Console.WriteLine(latest is null ? "No print saved yet." : $"Latest print: {latest}");
                continue;
            }

            if (command.StartsWith("fault", StringComparison.OrdinalIgnoreCase))
            {
                var value = command.Length > 5 ? command[5..].Trim() : "none";
                if (!TryParseFault(value, out var fault))
                {
                    Console.WriteLine("Unknown fault. Use: none, offline, paperjam, coveropen");
                    continue;
                }
                host.Printer.SetFault(fault);
                Console.WriteLine($"Simulated fault: {fault}");
                continue;
            }

            Console.WriteLine("Unknown command. Type 'help' for the list.");
        }
    }

    private static bool TryParseFault(string value, out SimulatedPrinterFault fault)
    {
        var normalized = value.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
        switch (normalized)
        {
            case "none":
            case "ready":
            case "ok":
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
                fault = SimulatedPrinterFault.CoverOpen;
                return true;
            default:
                fault = SimulatedPrinterFault.None;
                return false;
        }
    }

    private static void PrintStatusLine(SimulatedSelphyPrinter printer)
    {
        var status = printer.GetStatus();
        var (_, reason, _, message) = IppPrinterServer.DescribeStatus(status);
        var printState = status.IsPrinting ? $"printing {status.PrintingCopies} sheet(s)" : message;
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {printState}; paper {status.PaperRemaining}/{SimulatedSelphyPrinter.PaperCapacity}, ink {status.InkRemaining}/{SimulatedSelphyPrinter.InkCapacity}, fault {status.Fault} ({reason}), total {status.TotalPrinted}");
    }

    private static bool TryParseArgs(
        string[] args,
        out SimulatedPrinterOptions options,
        out bool portSpecified,
        out bool showHelp,
        out string? error)
    {
        options = new SimulatedPrinterOptions();
        portSpecified = false;
        showHelp = false;
        error = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h":
                case "--help":
                    showHelp = true;
                    return true;
                case "--no-mdns":
                    options.EnableMdns = false;
                    break;
                case "--port":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out var port))
                    {
                        error = "--port requires a number between 1 and 65535.";
                        return false;
                    }
                    options.Port = port;
                    portSpecified = true;
                    break;
                case "--state":
                    if (i + 1 >= args.Length)
                    {
                        error = "--state requires a file path.";
                        return false;
                    }
                    options.StatePath = args[++i];
                    break;
                case "--prints":
                    if (i + 1 >= args.Length)
                    {
                        error = "--prints requires a directory path.";
                        return false;
                    }
                    options.PrintsDirectory = args[++i];
                    break;
                case "--hostname":
                    if (i + 1 >= args.Length)
                    {
                        error = "--hostname requires a host name.";
                        return false;
                    }
                    options.HostName = args[++i];
                    break;
                default:
                    if (arg.StartsWith("--port=", StringComparison.Ordinal) && int.TryParse(arg[7..], out var equalsPort))
                    {
                        options.Port = equalsPort;
                        portSpecified = true;
                    }
                    else if (arg.StartsWith("--state=", StringComparison.Ordinal))
                    {
                        options.StatePath = arg[8..];
                    }
                    else if (arg.StartsWith("--prints=", StringComparison.Ordinal))
                    {
                        options.PrintsDirectory = arg[9..];
                    }
                    else if (arg.StartsWith("--hostname=", StringComparison.Ordinal))
                    {
                        options.HostName = arg[11..];
                    }
                    else
                    {
                        error = $"Unknown argument: {arg}";
                        return false;
                    }
                    break;
            }
        }

        if (options.Port is < 1 or > 65535)
        {
            error = "Port must be between 1 and 65535.";
            return false;
        }

        return true;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
Usage: Lumio.SimulatedPrinter [options]

Runs a virtual Canon SELPHY CP1500 that behaves like a real network IPP printer:
it serves IPP on /ipp/print and advertises itself via mDNS (_ipp._tcp.local), so
Lumio discovers it automatically like a Wi-Fi Selphy.

Options:
  --port <number>   IPP/HTTP port (default: 631, falls back to 8631 if unavailable)
  --state <file>    JSON file used to persist paper/ink/fault state
  --prints <dir>    Folder where received prints are saved as JPEG
  --hostname <name> mDNS host name (default: lumio-selphy-sim.local)
  --no-mdns         Do not advertise the printer via mDNS
  -h, --help        Show this help
""");
    }
}
