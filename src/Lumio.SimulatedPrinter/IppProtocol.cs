using System.Buffers.Binary;
using System.Text;

namespace Lumio.SimulatedPrinter;

/// <summary>IPP operation and status codes used by the simulated printer (RFC 8011).</summary>
internal static class IppConstants
{
    public const ushort OperationPrintJob = 0x0002;
    public const ushort OperationValidateJob = 0x0004;
    public const ushort OperationGetJobAttributes = 0x0008;
    public const ushort OperationGetPrinterAttributes = 0x0009;
    public const ushort OperationGetJobs = 0x000A;
    public const ushort OperationCancelJob = 0x000B;

    public const ushort StatusSuccessfulOk = 0x0000;
    public const ushort StatusClientErrorBadRequest = 0x0400;
    public const ushort StatusClientErrorNotPossible = 0x0404;
    public const ushort StatusClientErrorNotFound = 0x0406;
    public const ushort StatusClientErrorDocumentFormatNotSupported = 0x040A;
    public const ushort StatusServerErrorInternalError = 0x0500;
    public const ushort StatusServerErrorOperationNotSupported = 0x0501;
    public const ushort StatusServerErrorVersionNotSupported = 0x0503;
    public const ushort StatusServerErrorNotAcceptingJobs = 0x0506;

    public const byte TagOperationAttributes = 0x01;
    public const byte TagJobAttributes = 0x02;
    public const byte TagEndOfAttributes = 0x03;
    public const byte TagPrinterAttributes = 0x04;

    public const byte TagInteger = 0x21;
    public const byte TagBoolean = 0x22;
    public const byte TagEnum = 0x23;
    public const byte TagTextWithoutLanguage = 0x41;
    public const byte TagNameWithoutLanguage = 0x42;
    public const byte TagKeyword = 0x44;
    public const byte TagUri = 0x45;
    public const byte TagCharset = 0x47;
    public const byte TagNaturalLanguage = 0x48;
    public const byte TagMimeMediaType = 0x49;
}

/// <summary>Parsed IPP request: header, operation/job attributes and the raw document payload.</summary>
internal sealed class IppRequest
{
    private IppRequest(
        byte versionMajor,
        byte versionMinor,
        ushort operation,
        int requestId,
        Dictionary<string, List<byte[]>> attributes,
        byte[] document)
    {
        VersionMajor = versionMajor;
        VersionMinor = versionMinor;
        Operation = operation;
        RequestId = requestId;
        Attributes = attributes;
        Document = document;
    }

    public byte VersionMajor { get; }
    public byte VersionMinor { get; }
    public ushort Operation { get; }
    public int RequestId { get; }
    public Dictionary<string, List<byte[]>> Attributes { get; }
    public byte[] Document { get; }

    public static IppRequest Parse(byte[] body)
    {
        if (body.Length < 8)
            throw new InvalidDataException("IPP message shorter than the 8-byte header.");

        var major = body[0];
        var minor = body[1];
        var operation = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(2, 2));
        var requestId = BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(4, 4));
        var attributes = new Dictionary<string, List<byte[]>>(StringComparer.OrdinalIgnoreCase);
        var document = Array.Empty<byte>();

        var pos = 8;
        string? lastName = null;
        while (pos < body.Length)
        {
            var tag = body[pos++];
            if (tag == IppConstants.TagEndOfAttributes)
            {
                document = body[pos..];
                break;
            }
            if (tag <= 0x0F)
                continue; // group delimiter (operation / job / printer / end)

            if (pos + 2 > body.Length)
                break;
            var nameLength = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(pos, 2));
            pos += 2;
            if (pos + nameLength > body.Length)
                break;
            var name = nameLength > 0 ? Encoding.UTF8.GetString(body, pos, nameLength) : lastName ?? string.Empty;
            if (nameLength > 0)
                lastName = name;
            pos += nameLength;

            if (pos + 2 > body.Length)
                break;
            var valueLength = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(pos, 2));
            pos += 2;
            if (pos + valueLength > body.Length)
                break;
            var value = body.AsSpan(pos, valueLength).ToArray();
            pos += valueLength;

            if (!attributes.TryGetValue(name, out var values))
                attributes[name] = values = [];
            values.Add(value);
        }

        return new IppRequest(major, minor, operation, requestId, attributes, document);
    }

    public string? GetString(string name)
    {
        if (!Attributes.TryGetValue(name, out var values) || values.Count == 0)
            return null;
        return Encoding.UTF8.GetString(values[0]);
    }

    public int GetInt(string name, int defaultValue)
    {
        if (!Attributes.TryGetValue(name, out var values) || values.Count == 0 || values[0].Length < 4)
            return defaultValue;
        return BinaryPrimitives.ReadInt32BigEndian(values[0].AsSpan(0, 4));
    }
}

/// <summary>Writes IPP responses (2.0 header, attribute groups, end tag).</summary>
internal sealed class IppResponseBuilder
{
    private readonly MemoryStream _stream = new();

    public IppResponseBuilder(ushort statusCode, int requestId, byte versionMajor = 2, byte versionMinor = 0)
    {
        _stream.WriteByte(versionMajor);
        _stream.WriteByte(versionMinor);
        WriteUInt16(statusCode);
        WriteInt32(requestId);
    }

    public IppResponseBuilder BeginOperationAttributes() => Group(IppConstants.TagOperationAttributes);

    public IppResponseBuilder BeginPrinterAttributes() => Group(IppConstants.TagPrinterAttributes);

    public IppResponseBuilder BeginJobAttributes() => Group(IppConstants.TagJobAttributes);

    public IppResponseBuilder AddCharset(string name, string value) => Attribute(IppConstants.TagCharset, name, Encoding.UTF8.GetBytes(value));

    public IppResponseBuilder AddNaturalLanguage(string name, string value) => Attribute(IppConstants.TagNaturalLanguage, name, Encoding.ASCII.GetBytes(value));

    public IppResponseBuilder AddText(string name, string value) => Attribute(IppConstants.TagTextWithoutLanguage, name, Encoding.UTF8.GetBytes(value));

    public IppResponseBuilder AddName(string name, string value) => Attribute(IppConstants.TagNameWithoutLanguage, name, Encoding.UTF8.GetBytes(value));

    public IppResponseBuilder AddUri(string name, string value) => Attribute(IppConstants.TagUri, name, Encoding.UTF8.GetBytes(value));

    public IppResponseBuilder AddMimeMediaType(string name, string value) => Attribute(IppConstants.TagMimeMediaType, name, Encoding.ASCII.GetBytes(value));

    public IppResponseBuilder AddKeyword(string name, string value) => Attribute(IppConstants.TagKeyword, name, Encoding.ASCII.GetBytes(value));

    public IppResponseBuilder AddKeywords(string name, params string[] values)
    {
        for (var i = 0; i < values.Length; i++)
            Attribute(IppConstants.TagKeyword, i == 0 ? name : string.Empty, Encoding.ASCII.GetBytes(values[i]));
        return this;
    }

    public IppResponseBuilder AddInteger(string name, int value) => Attribute(IppConstants.TagInteger, name, Int32(value));

    public IppResponseBuilder AddEnum(string name, int value) => Attribute(IppConstants.TagEnum, name, Int32(value));

    public IppResponseBuilder AddEnums(string name, params int[] values)
    {
        for (var i = 0; i < values.Length; i++)
            Attribute(IppConstants.TagEnum, i == 0 ? name : string.Empty, Int32(values[i]));
        return this;
    }

    public IppResponseBuilder AddBoolean(string name, bool value) => Attribute(IppConstants.TagBoolean, name, [value ? (byte)1 : (byte)0]);

    public IppResponseBuilder AddStatusMessage(string message)
    {
        if (!string.IsNullOrEmpty(message))
            AddText("status-message", message);
        return this;
    }

    public byte[] Build()
    {
        _stream.WriteByte(IppConstants.TagEndOfAttributes);
        return _stream.ToArray();
    }

    private IppResponseBuilder Group(byte tag)
    {
        _stream.WriteByte(tag);
        return this;
    }

    private IppResponseBuilder Attribute(byte tag, string name, byte[] value)
    {
        var nameBytes = Encoding.ASCII.GetBytes(name);
        _stream.WriteByte(tag);
        WriteUInt16((ushort)nameBytes.Length);
        _stream.Write(nameBytes);
        WriteUInt16((ushort)value.Length);
        _stream.Write(value);
        return this;
    }

    private void WriteUInt16(ushort value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        _stream.Write(bytes);
    }

    private void WriteInt32(int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        _stream.Write(bytes);
    }

    private static byte[] Int32(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }
}
