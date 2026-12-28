using System.Collections.Concurrent;

namespace Lumio.SimulatedPrinter;

/// <summary>
/// IPP endpoint of the virtual Canon SELPHY: answers Get-Printer-Attributes / Validate-Job / Print-Job so that
/// Lumio (or any IPP client) sees a regular network printer and can print to it.
/// </summary>
public sealed class IppPrinterServer
{
    public const string IppContentType = "application/ipp";
    public const string ResourcePath = "ipp/print";

    private sealed record JobInfo(int Id, int State, string Reason, int Copies);

    private readonly SimulatedSelphyPrinter _printer;
    private readonly string _modelName;
    private readonly string _instanceName;
    private readonly ConcurrentDictionary<int, JobInfo> _jobs = new();
    private int _nextJobId = 1;

    public IppPrinterServer(
        SimulatedSelphyPrinter printer,
        string modelName = SimulatedSelphyPrinter.ModelName,
        string instanceName = SimulatedSelphyPrinter.PrinterName)
    {
        _printer = printer;
        _modelName = modelName;
        _instanceName = instanceName;
    }

    public SimulatedSelphyPrinter Printer => _printer;

    public async Task<byte[]> HandleAsync(byte[] body, string hostHeader, int port, CancellationToken cancellationToken = default)
    {
        IppRequest request;
        try
        {
            request = IppRequest.Parse(body);
        }
        catch
        {
            var requestId = body.Length >= 8 ? System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(4, 4)) : 0;
            return BuildError(null, requestId, IppConstants.StatusClientErrorBadRequest, "Malformed IPP request");
        }

        if (request.VersionMajor is not (1 or 2))
            return BuildError(request, request.RequestId, IppConstants.StatusServerErrorVersionNotSupported, "Only IPP 1.x and 2.0 are supported");

        var printerUri = ResolvePrinterUri(request, hostHeader, port);
        return request.Operation switch
        {
            IppConstants.OperationGetPrinterAttributes => HandleGetPrinterAttributes(request, printerUri),
            IppConstants.OperationValidateJob => HandleValidateJob(request),
            IppConstants.OperationPrintJob => await HandlePrintJobAsync(request, printerUri, cancellationToken).ConfigureAwait(false),
            IppConstants.OperationGetJobAttributes => HandleGetJobAttributes(request, printerUri),
            IppConstants.OperationGetJobs => HandleGetJobs(request, printerUri),
            IppConstants.OperationCancelJob => HandleCancelJob(request, printerUri),
            _ => BuildError(request, request.RequestId, IppConstants.StatusServerErrorOperationNotSupported,
                $"Operation 0x{request.Operation:X4} is not supported"),
        };
    }

    /// <summary>Maps the simulated state to the IPP printer-state / printer-state-reasons reported to clients.</summary>
    internal static (int State, string Reason, bool Accepting, string Message) DescribeStatus(SimulatedPrinterStatus status)
    {
        if (status.Fault == SimulatedPrinterFault.Offline)
            return (5, "offline", false, "Simulated printer is offline");
        if (status.Fault == SimulatedPrinterFault.PaperJam)
            return (5, "media-jam", false, "Simulated printer: paper jam");
        if (status.Fault == SimulatedPrinterFault.CoverOpen)
            return (5, "cover-open", false, "Simulated printer: cover open");
        if (status.PaperRemaining <= 0)
            return (3, "media-empty", false, "Simulated printer: out of paper");
        if (status.InkRemaining <= 0)
            return (3, "marker-supply-empty", false, "Simulated printer: ink empty");
        if (status.IsPrinting)
            return (4, "none", true, $"Printing {status.PrintingCopies} sheet(s)");
        return (3, "none", true, "Ready");
    }

    private byte[] HandleGetPrinterAttributes(IppRequest request, string printerUri)
    {
        var status = _printer.GetStatus();
        var (state, reason, accepting, message) = DescribeStatus(status);

        var builder = StartSuccess(request);
        builder.BeginPrinterAttributes()
            .AddUri("printer-uri-supported", printerUri)
            .AddKeyword("uri-security-supported", "none")
            .AddKeyword("uri-authentication-supported", "none")
            .AddName("printer-name", _instanceName)
            .AddText("printer-info", _modelName)
            .AddText("printer-location", "Lumio simulated printer")
            .AddText("printer-make-and-model", _modelName)
            .AddEnum("printer-state", state)
            .AddKeyword("printer-state-reasons", reason)
            .AddText("printer-state-message", message)
            .AddBoolean("printer-is-accepting-jobs", accepting)
            .AddBoolean("printer-is-shared", false)
            .AddKeywords("ipp-versions-supported", "1.1", "2.0")
            .AddEnums("operations-supported",
                IppConstants.OperationPrintJob,
                IppConstants.OperationValidateJob,
                IppConstants.OperationGetJobAttributes,
                IppConstants.OperationGetPrinterAttributes,
                IppConstants.OperationGetJobs,
                IppConstants.OperationCancelJob)
            .AddCharset("charset-configured", "utf-8")
            .AddCharset("charset-supported", "utf-8")
            .AddNaturalLanguage("natural-language-configured", "en")
            .AddNaturalLanguage("generated-natural-language-supported", "en")
            .AddMimeMediaType("document-format-default", "image/jpeg")
            .AddMimeMediaType("document-format-supported", "image/jpeg")
            .AddBoolean("color-supported", true)
            .AddKeyword("sides-default", "one-sided")
            .AddKeyword("sides-supported", "one-sided")
            .AddKeyword("print-scaling-default", "fit")
            .AddKeywords("print-scaling-supported", "auto", "auto-fit", "fill", "fit", "none")
            .AddKeyword("media-default", "custom_100x148mm")
            .AddKeywords("media-supported", "custom_100x148mm")
            .AddKeywords("media-ready", "custom_100x148mm");
        return builder.Build();
    }

    private byte[] HandleValidateJob(IppRequest request)
    {
        var copies = ReadCopies(request);
        if (copies <= 0)
            return BuildError(request, request.RequestId, IppConstants.StatusClientErrorBadRequest, "Invalid copies value");

        var error = _printer.CheckCanPrint(copies);
        if (error != SimulatedPrinterError.None)
            return BuildError(request, request.RequestId, IppConstants.StatusServerErrorNotAcceptingJobs,
                DescribePrintError(error, _printer.GetStatus(), copies));

        return StartSuccess(request).Build();
    }

    private async Task<byte[]> HandlePrintJobAsync(IppRequest request, string printerUri, CancellationToken cancellationToken)
    {
        var documentFormat = request.GetString("document-format");
        if (!string.IsNullOrWhiteSpace(documentFormat)
            && !documentFormat.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase)
            && !documentFormat.Equals("image/jpg", StringComparison.OrdinalIgnoreCase))
        {
            return BuildError(request, request.RequestId, IppConstants.StatusClientErrorDocumentFormatNotSupported,
                $"Document format '{documentFormat}' is not supported (only image/jpeg)");
        }

        var copies = ReadCopies(request);
        if (copies <= 0)
            return BuildError(request, request.RequestId, IppConstants.StatusClientErrorBadRequest, "Invalid copies value");
        if (request.Document.Length == 0)
            return BuildError(request, request.RequestId, IppConstants.StatusClientErrorBadRequest, "Missing document data");

        var borderless = string.Equals(request.GetString("print-scaling"), "fill", StringComparison.OrdinalIgnoreCase);
        try
        {
            await _printer.PrintPhotoAsync(request.Document, copies, borderless, cancellationToken).ConfigureAwait(false);
        }
        catch (SimulatedPrinterException ex)
        {
            return BuildError(request, request.RequestId, IppConstants.StatusServerErrorNotAcceptingJobs, ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return BuildError(request, request.RequestId, IppConstants.StatusServerErrorInternalError, ex.Message);
        }

        var jobId = Interlocked.Increment(ref _nextJobId) - 1;
        var job = new JobInfo(jobId, 9, "job-completed-successfully", copies);
        _jobs[job.Id] = job;

        var builder = StartSuccess(request);
        AppendJobAttributes(builder, job, printerUri);
        return builder.Build();
    }

    private byte[] HandleGetJobAttributes(IppRequest request, string printerUri)
    {
        var jobId = request.GetInt("job-id", -1);
        if (!_jobs.TryGetValue(jobId, out var job))
            return BuildError(request, request.RequestId, IppConstants.StatusClientErrorNotFound, $"Job {jobId} not found");

        var builder = StartSuccess(request);
        AppendJobAttributes(builder, job, printerUri);
        return builder.Build();
    }

    private byte[] HandleGetJobs(IppRequest request, string printerUri)
    {
        var builder = StartSuccess(request);
        if (_jobs.Count > 0)
        {
            foreach (var job in _jobs.Values.OrderBy(j => j.Id))
                AppendJobAttributes(builder, job, printerUri);
        }
        return builder.Build();
    }

    private byte[] HandleCancelJob(IppRequest request, string printerUri)
    {
        var jobId = request.GetInt("job-id", -1);
        if (!_jobs.TryGetValue(jobId, out var job))
            return BuildError(request, request.RequestId, IppConstants.StatusClientErrorNotFound, $"Job {jobId} not found");

        job = job with { State = 7, Reason = "job-canceled-by-user" };
        _jobs[job.Id] = job;
        var builder = StartSuccess(request);
        AppendJobAttributes(builder, job, printerUri);
        return builder.Build();
    }

    private static void AppendJobAttributes(IppResponseBuilder builder, JobInfo job, string printerUri)
    {
        builder.BeginJobAttributes()
            .AddUri("job-uri", $"{printerUri.TrimEnd('/')}/jobs/{job.Id}")
            .AddInteger("job-id", job.Id)
            .AddEnum("job-state", job.State)
            .AddKeyword("job-state-reasons", job.Reason)
            .AddInteger("copies", job.Copies);
    }

    private static int ReadCopies(IppRequest request) => request.GetInt("copies", 1);

    private static string DescribePrintError(SimulatedPrinterError error, SimulatedPrinterStatus status, int copies) =>
        error switch
        {
            SimulatedPrinterError.Offline => "Simulated printer: offline.",
            SimulatedPrinterError.PaperJam => "Simulated printer: paper jam.",
            SimulatedPrinterError.CoverOpen => "Simulated printer: cover open.",
            SimulatedPrinterError.NoPaper => $"Simulated printer: not enough paper ({status.PaperRemaining} sheet(s) left, {copies} needed).",
            SimulatedPrinterError.NoInk => $"Simulated printer: not enough ink ({status.InkRemaining} print(s) left, {copies} needed).",
            _ => "Simulated printer: cannot print.",
        };

    private static string ResolvePrinterUri(IppRequest request, string hostHeader, int port)
    {
        var requested = request.GetString("printer-uri");
        if (!string.IsNullOrWhiteSpace(requested) && Uri.TryCreate(requested, UriKind.Absolute, out var uri))
            return uri.ToString();

        var authority = string.IsNullOrWhiteSpace(hostHeader)
            ? $"localhost:{port}"
            : hostHeader.Contains(':', StringComparison.Ordinal) ? hostHeader : $"{hostHeader}:{port}";
        return $"ipp://{authority}/{IppPrinterServer.ResourcePath}";
    }

    private static IppResponseBuilder StartSuccess(IppRequest request)
    {
        var builder = new IppResponseBuilder(IppConstants.StatusSuccessfulOk, request.RequestId);
        builder.BeginOperationAttributes()
            .AddCharset("attributes-charset", "utf-8")
            .AddNaturalLanguage("attributes-natural-language", "en");
        return builder;
    }

    private static byte[] BuildError(IppRequest? request, int requestId, ushort status, string message)
    {
        var builder = new IppResponseBuilder(status, requestId);
        builder.BeginOperationAttributes()
            .AddCharset("attributes-charset", "utf-8")
            .AddNaturalLanguage("attributes-natural-language", "en")
            .AddStatusMessage(message ?? string.Empty);
        return builder.Build();
    }
}
