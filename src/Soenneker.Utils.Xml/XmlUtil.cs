using Soenneker.Utils.MemoryStream.Abstract;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.Contracts;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;

namespace Soenneker.Utils.Xml;

/// <summary>
/// Fast, allocation-conscious, and resilient XML (de)serialization utilities.
/// <para/>
/// Design:
/// <list type="bullet">
/// <item><description>Fast path: direct XmlSerializer -> XmlWriter when no filtering is needed.</description></item>
/// <item><description>Resilient filter path: serialize to temp (optionally pooled), load XDocument, remove xsi:nil nodes, save.</description></item>
/// <item><description>Serializer caching to avoid repeated XmlSerializer construction cost.</description></item>
/// <item><description>Secure deserialization defaults (DTD prohibited, resolver null).</description></item>
/// </list>
/// </summary>
public static class XmlUtil
{
    private static readonly XmlReaderSettings _readerSettings = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
    private static readonly XmlReaderSettings _closingReaderSettings = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CloseInput = true };
    private static readonly XmlWriterSettings _utf8Writer = CreateWriterSettings(Encoding.UTF8, leaveOpen: true);
    private static readonly XmlWriterSettings _closingUtf8Writer = CreateWriterSettings(Encoding.UTF8, leaveOpen: false);
    private static readonly XmlWriterSettings _utf8FilterWriter = CreateFilterSettings(Encoding.UTF8);
    private static readonly XName _xsiNil = XName.Get("nil", _xsiNs);
    private static readonly XName _nil = "nil";
    private static readonly XmlSerializerNamespaces _emptyNamespaces = CreateEmptyNamespaces();
    private static readonly SearchValues<char> _truthyNilChars = SearchValues.Create("1Tt");

    private const string _xsiNs = "http://www.w3.org/2001/XMLSchema-instance";

    [RequiresUnreferencedCode("XmlSerializer reflects over serialized members. Use SerializeWithWriter or DeserializeWithReader for trimming.")]
    [RequiresDynamicCode("XmlSerializer requires runtime code generation. Use SerializeWithWriter or DeserializeWithReader for Native AOT.")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static XmlSerializer GetSerializer<T>()
        => SerializerCache<T>.Get();

    [RequiresUnreferencedCode("XmlSerializer reflects over serialized members.")]
    [RequiresDynamicCode("XmlSerializer requires runtime code generation.")]
    private static Action<XmlWriter, T> GetWriter<T>(bool removeNamespaces) => removeNamespaces
        ? static (writer, value) => GetSerializer<T>().Serialize(writer, value, _emptyNamespaces)
        : static (writer, value) => GetSerializer<T>().Serialize(writer, value, null);

    private static XmlSerializerNamespaces CreateEmptyNamespaces()
    {
        var namespaces = new XmlSerializerNamespaces();
        namespaces.Add(string.Empty, string.Empty);
        return namespaces;
    }

    /// <summary>
    /// Serialize to a string (returns null if <paramref name="obj"/> is null).
    /// Uses pooled streams when <paramref name="memoryStreamUtil"/> is provided.
    /// </summary>
    /// <returns>Serialize to a string (returns null if <paramref name="obj"/> is null). Uses pooled streams when <paramref name="memoryStreamUtil"/> is provided.</returns>
    [RequiresUnreferencedCode("XmlSerializer reflects over serialized members. Use SerializeWithWriter or DeserializeWithReader for trimming.")]
    [RequiresDynamicCode("XmlSerializer requires runtime code generation. Use SerializeWithWriter or DeserializeWithReader for Native AOT.")]
    [Pure]
    public static string? Serialize<T>(T? obj, Encoding? encoding = null, bool removeNamespaces = true,
        bool removeXsiNilElements = true, IMemoryStreamUtil? memoryStreamUtil = null)
        => SerializeWithWriter(obj, GetWriter<T>(removeNamespaces),
            encoding, removeXsiNilElements, memoryStreamUtil);

    /// <summary>Serializes an object to a stream using XmlSerializer. A null object is a no-op.</summary>
    [RequiresUnreferencedCode("XmlSerializer reflects over serialized members. Use SerializeWithWriter or DeserializeWithReader for trimming.")]
    [RequiresDynamicCode("XmlSerializer requires runtime code generation. Use SerializeWithWriter or DeserializeWithReader for Native AOT.")]
    public static void Serialize<T>(T? obj, Stream destination, Encoding? encoding = null, bool removeNamespaces = true,
        bool removeXsiNilElements = true, bool leaveOpen = false, IMemoryStreamUtil? memoryStreamUtil = null)
        => SerializeWithWriter(obj, destination, GetWriter<T>(removeNamespaces),
            encoding, removeXsiNilElements, leaveOpen, memoryStreamUtil);

    /// <summary>Deserializes XML using XmlSerializer. Null or empty input returns default.</summary>
    [RequiresUnreferencedCode("XmlSerializer reflects over serialized members. Use SerializeWithWriter or DeserializeWithReader for trimming.")]
    [RequiresDynamicCode("XmlSerializer requires runtime code generation. Use SerializeWithWriter or DeserializeWithReader for Native AOT.")]
    [Pure]
    public static T? Deserialize<T>(string? str)
        => DeserializeWithReader(str, static reader => (T?)GetSerializer<T>().Deserialize(reader));

    /// <summary>Deserializes XML from the current stream position using XmlSerializer.</summary>
    [RequiresUnreferencedCode("XmlSerializer reflects over serialized members. Use SerializeWithWriter or DeserializeWithReader for trimming.")]
    [RequiresDynamicCode("XmlSerializer requires runtime code generation. Use SerializeWithWriter or DeserializeWithReader for Native AOT.")]
    [Pure]
    public static T? Deserialize<T>(Stream? source, bool leaveOpen = false)
        => DeserializeWithReader(source, static reader => (T?)GetSerializer<T>().Deserialize(reader), leaveOpen);

    /// <summary>
    /// Writes XML using a caller-supplied writer and returns the encoded XML string. A null object returns null.
    /// </summary>
    /// <remarks>The callback writes the complete root element, including namespaces, and must leave the writer open.
    /// Use a callback without reflection or dynamic code for Native AOT. XML serialization attributes are not applied automatically.</remarks>
    [Pure]
    public static string? SerializeWithWriter<T>(
        T? obj,
        Action<XmlWriter, T> writeXml,
        Encoding? encoding = null,
        bool removeXsiNilElements = true,
        IMemoryStreamUtil? memoryStreamUtil = null)
    {
        ArgumentNullException.ThrowIfNull(writeXml);

        if (obj is null)
            return null;

        encoding ??= Encoding.UTF8;

        using System.IO.MemoryStream output = memoryStreamUtil?.GetSync() ?? new System.IO.MemoryStream();
        if (removeXsiNilElements && memoryStreamUtil is null && ReferenceEquals(encoding, Encoding.UTF8))
        {
            WriteSerialized(obj, output, encoding, writeXml, leaveOpen: true);
            if (CanReuseUtf8(output))
                return GetString(output, encoding);

            output.Position = 0;
            using var filtered = new System.IO.MemoryStream();
            FilterXsiNilElements(output, filtered, encoding, leaveOpenDestination: true);
            return GetString(filtered, encoding);
        }

        SerializeWithWriter(obj, output, writeXml, encoding, removeXsiNilElements, leaveOpen: true, memoryStreamUtil);
        return GetString(output, encoding);
    }

    /// <summary>
    /// Writes XML using a caller-supplied writer (no-op if <paramref name="obj"/> is null).
    /// Streams directly when <paramref name="removeXsiNilElements"/> is false. Otherwise filters nil elements, reusing plain UTF-8 output when possible.
    /// </summary>
    /// <remarks>The callback writes the complete root element, including namespaces, and must leave the writer open.
    /// Use a callback without reflection or dynamic code for Native AOT.</remarks>
    public static void SerializeWithWriter<T>(
        T? obj,
        Stream destination,
        Action<XmlWriter, T> writeXml,
        Encoding? encoding = null,
        bool removeXsiNilElements = true,
        bool leaveOpen = false,
        IMemoryStreamUtil? memoryStreamUtil = null)
    {
        ArgumentNullException.ThrowIfNull(writeXml);

        if (obj is null)
            return;

        ArgumentNullException.ThrowIfNull(destination);

        encoding ??= Encoding.UTF8;

        // Fast path: direct serialize to destination (no temp / no DOM).
        if (!removeXsiNilElements)
        {
            WriteSerialized(obj, destination, encoding, writeXml, leaveOpen);
            return;
        }

        // Filter path: requires temp buffer.
        if (memoryStreamUtil is null)
        {
            using var temp = new System.IO.MemoryStream();
            WriteSerialized(obj, temp, encoding, writeXml, leaveOpen: true);
            temp.Position = 0;
            if (ReferenceEquals(encoding, Encoding.UTF8) && destination.GetType() == typeof(System.IO.MemoryStream) &&
                destination.Position == 0 && CanReuseUtf8(temp))
            {
                try
                {
                    temp.CopyTo(destination);
                }
                finally
                {
                    if (!leaveOpen)
                        destination.Dispose();
                }

                return;
            }

            FilterXsiNilElements(temp, destination, encoding, leaveOpenDestination: leaveOpen);
            return;
        }

        using var pooledTemp = memoryStreamUtil.GetSync();
        WriteSerialized(obj, pooledTemp, encoding, writeXml, leaveOpen: true);
        if (pooledTemp.CanSeek) pooledTemp.Position = 0;
        FilterXsiNilElements(pooledTemp, destination, encoding, leaveOpenDestination: leaveOpen);
    }

    /// <summary>
    /// Reads XML using a caller-supplied reader callback; null/empty input returns default.
    /// </summary>
    /// <returns>Accepts a nullable string; if null/empty returns default.</returns>
    /// <remarks>The callback receives a reader before its first node and must consume the desired XML without retaining the reader.
    /// DTD processing is prohibited. Use a callback without reflection or dynamic code for Native AOT.</remarks>
    [Pure]
    public static T? DeserializeWithReader<T>(string? str, Func<XmlReader, T> readXml)
    {
        ArgumentNullException.ThrowIfNull(readXml);

        if (string.IsNullOrEmpty(str))
            return default;

        using var sr = new StringReader(str);
        // Consume leading BOMs without allocating a second copy of the document.
        if (str[0] == '\uFEFF')
        {
            do
            {
                sr.Read();
            } while (sr.Peek() == '\uFEFF');
        }

        using var xr = XmlReader.Create(sr, _readerSettings);

        return readXml(xr);
    }

    /// <summary>
    /// Uses a caller-supplied reader callback to deserialize an object of type <typeparamref name="T"/> from a stream.
    /// Stream position will be read from its current position. Honors XML encoding/declaration automatically.
    /// </summary>
    /// <returns>Deserializes an object of type <typeparamref name="T"/> from a stream. Stream position will be read from its current position. Honors XML encoding/declaration automatically.</returns>
    /// <remarks>The callback receives a reader before its first node and must consume the desired XML without retaining the reader.
    /// DTD processing is prohibited. Use a callback without reflection or dynamic code for Native AOT.</remarks>
    [Pure]
    public static T? DeserializeWithReader<T>(Stream? source, Func<XmlReader, T> readXml, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(readXml);

        if (source is null)
            return default;

        if (source.CanSeek && source.Length - source.Position == 0)
            return default;

        using var reader = XmlReader.Create(source, leaveOpen ? _readerSettings : _closingReaderSettings);
        return readXml(reader);
    }

    private static XmlWriterSettings CreateWriterSettings(Encoding encoding, bool leaveOpen) => new()
    {
        Encoding = encoding,
        CloseOutput = !leaveOpen,
        NamespaceHandling = NamespaceHandling.OmitDuplicates
    };

    private static XmlWriterSettings CreateFilterSettings(Encoding encoding) => new()
    {
        Encoding = encoding,
        ConformanceLevel = ConformanceLevel.Auto
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteSerialized<T>(
        T obj,
        Stream destination,
        Encoding encoding,
        Action<XmlWriter, T> writeXml,
        bool leaveOpen)
    {
        XmlWriterSettings settings = ReferenceEquals(encoding, Encoding.UTF8)
            ? (leaveOpen ? _utf8Writer : _closingUtf8Writer)
            : CreateWriterSettings(encoding, leaveOpen);

        using var xw = XmlWriter.Create(destination, settings);
        writeXml(xw, obj);
        xw.Flush();
    }

    private static readonly SearchValues<byte> _textSpecial = SearchValues.Create("<>&\r\n"u8);
    private static readonly SearchValues<byte> _tagSpecial = SearchValues.Create("> \t\r\n=!?:"u8);

    // Only reuse plain writer output. Attributes (including nil), special markup and
    // text that may need XML normalization still go through the document filter.
    private static bool CanReuseUtf8(System.IO.MemoryStream stream)
    {
        ReadOnlySpan<byte> data = stream.GetBuffer().AsSpan(0, (int)stream.Length);
        ReadOnlySpan<byte> header = "\uFEFF<?xml version=\"1.0\" encoding=\"utf-8\"?>"u8;
        if (data.Length <= header.Length || !data.StartsWith(header))
            return false;

        data = data[header.Length..];
        while (!data.IsEmpty)
        {
            int tag = data.IndexOfAny(_textSpecial);
            // XmlWriter emits these same three escapes when the document is saved again.
            if (tag >= 0 && data[tag] == '&')
            {
                ReadOnlySpan<byte> entity = data[tag..];
                if (entity.StartsWith("&amp;"u8))
                    data = entity[5..];
                else if (entity.StartsWith("&lt;"u8) || entity.StartsWith("&gt;"u8))
                    data = entity[4..];
                else
                    return false;

                continue;
            }

            if (tag < 0 || data[tag] != '<')
                return false;

            data = data[(tag + 1)..];
            int end = data.IndexOfAny(_tagSpecial);
            if (end <= 0)
                return false;

            if (data[end] == '>' && data[end - 1] != '/')
                data = data[(end + 1)..];
            else if (data[end..].StartsWith(" />"u8))
                data = data[(end + 3)..];
            else
                return false;
        }

        return true;
    }

    /// <summary>
    /// Resilient filter: parse as XDocument, remove xsi:nil elements, then save.
    /// If parsing/saving fails and <paramref name="input"/> is seekable, falls back to raw copy.
    /// </summary>
    private static void FilterXsiNilElements(
        Stream input,
        Stream output,
        Encoding encoding,
        bool leaveOpenDestination)
    {
        try
        {
            // Secure-ish reader settings for Load (even though input is typically our own serializer output).
            XDocument doc;

            try
            {
                using var xr = XmlReader.Create(input, _readerSettings);
                doc = XDocument.Load(xr, LoadOptions.PreserveWhitespace);
            }
            catch (Exception e) when (e is XmlException or InvalidOperationException)
            {
                if (!input.CanSeek)
                    throw;

                input.Position = 0;
                input.CopyTo(output);
                return;
            }

            RemoveXsiNilElementsInPlace(doc);

            XmlWriterSettings writerSettings = ReferenceEquals(encoding, Encoding.UTF8)
                ? _utf8FilterWriter
                : CreateFilterSettings(encoding);

            long outputStart = output.CanSeek ? output.Position : -1;

            try
            {
                using var xw = XmlWriter.Create(output, writerSettings);
                doc.Save(xw);
                xw.Flush();
            }
            catch (Exception e) when (e is XmlException or InvalidOperationException)
            {
                if (!input.CanSeek || outputStart < 0)
                    throw;

                output.Position = outputStart;
                output.SetLength(outputStart);
                input.Position = 0;
                input.CopyTo(output);
            }
        }
        finally
        {
            if (!leaveOpenDestination)
                output.Dispose();
        }
    }

    private static void RemoveXsiNilElementsInPlace(XDocument doc)
    {
        XElement? first = null;
        HashSet<XElement>? parents = null;
        foreach (XElement element in doc.Descendants())
        {
            if (!IsNil(element))
                continue;

            if (element.Parent is not { } parent)
            {
                element.Remove();
                return;
            }

            if (first is null)
                first = element;
            else
                (parents ??= [first.Parent!]).Add(parent);
        }

        if (parents is null)
        {
            first?.Remove();
            return;
        }

        // XContainer uses a singly linked list. Removing arbitrary siblings repeatedly
        // rescans the preceding nodes. Take from the head and append survivors once.
        foreach (XElement parent in parents)
        {
            XNode? last = parent.LastNode;
            while (parent.FirstNode is { } node)
            {
                node.Remove();
                if (node is not XElement child || !IsNil(child))
                    parent.Add(node);

                if (ReferenceEquals(node, last))
                    break;
            }
        }
    }

    private static bool IsNil(XElement element)
    {
        XAttribute? attr = element.Attribute(_xsiNil) ?? element.Attribute(_nil);
        return attr is not null && IsTruthyNil(attr.Value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsTruthyNil(string value)
    {
        if (value.Length == 1)
        {
            char c = value[0];
            return _truthyNilChars.Contains(c);
        }

        return value.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string GetString(System.IO.MemoryStream ms, Encoding encoding)
    {
        if (ms.TryGetBuffer(out ArraySegment<byte> seg))
            return encoding.GetString(seg.Array!, seg.Offset, (int)ms.Length);

        return encoding.GetString(ms.ToArray());
    }
}
