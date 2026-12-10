using System.Text;
using System.Xml;

namespace PolyTerm.App.Icons.Svg;

/// <summary>One element of the file, with its attributes. Only what the reader needs of the XML.</summary>
internal sealed class SvgElement(string name, string ns)
{
    public const string SvgNamespace = "http://www.w3.org/2000/svg";
    public const string XLinkNamespace = "http://www.w3.org/1999/xlink";

    /// <summary>The name without a prefix.</summary>
    public string Name { get; } = name;

    public string Namespace { get; } = ns;

    public bool IsSvg => Namespace == SvgNamespace;

    /// <summary>Attributes with no namespace, by name; and <c>xlink:href</c> under that name. Other namespaces' attributes (Inkscape's, Sodipodi's) are left out.</summary>
    public Dictionary<string, string> Attributes { get; } = new(StringComparer.Ordinal);

    public List<SvgElement> Children { get; } = [];

    private StringBuilder? _text;

    /// <summary>The text of a <c>style</c> element. Empty for any other.</summary>
    public string Text => _text?.ToString() ?? "";

    public void AppendText(string text) => (_text ??= new StringBuilder()).Append(text);

    /// <summary>The element's properties (attributes, style rules, <c>style</c> attribute), worked out the first time they are asked for.</summary>
    public Dictionary<string, string>? Declared { get; set; }

    public string? Attribute(string name) => Attributes.GetValueOrDefault(name);

    /// <summary>The target of <c>href</c> or <c>xlink:href</c>.</summary>
    public string? Href => Attribute("href") ?? Attribute("xlink:href");

    public IEnumerable<SvgElement> SvgChildren => Children.Where(c => c.IsSvg);
}

/// <summary>
/// Reads the file's XML into <see cref="SvgElement"/>s with the limits on size, depth and element count checked as it goes.
/// A DTD is skipped: nothing in it is read, no entity in it is expanded and nothing is fetched, so a file that uses one of its own
/// entities fails as having an undeclared entity.
/// </summary>
internal static class SvgXml
{
    public static SvgElement Read(byte[] bytes)
    {
        if (bytes.Length > SvgLimits.MaxFileBytes)
            throw new SvgRefusedException($"it is larger than {SvgLimits.MaxFileBytes} bytes");

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = SvgLimits.MaxFileBytes,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
        };

        // With DtdProcessing.Ignore the reader doesn't report the DOCTYPE, so look for it in the bytes (only used to explain an error).
        var hasDtd = bytes.AsSpan().IndexOf("<!DOCTYPE"u8) >= 0;
        var elements = 0;
        var open = new Stack<SvgElement>();
        SvgElement? root = null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = XmlReader.Create(stream, settings);
            while (reader.Read())
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                    {
                        if (++elements > SvgLimits.MaxXmlElements)
                            throw new SvgRefusedException($"it has more than {SvgLimits.MaxXmlElements} elements");
                        if (reader.Depth >= SvgLimits.MaxXmlDepth)
                            throw new SvgRefusedException($"its elements are nested more than {SvgLimits.MaxXmlDepth} deep");
                        var element = new SvgElement(reader.LocalName, reader.NamespaceURI);
                        var empty = reader.IsEmptyElement;
                        while (reader.MoveToNextAttribute())
                        {
                            if (reader.NamespaceURI.Length == 0) element.Attributes[reader.LocalName] = reader.Value;
                            else if (reader.NamespaceURI == SvgElement.XLinkNamespace && reader.LocalName == "href") element.Attributes["xlink:href"] = reader.Value;
                        }

                        if (open.Count > 0) open.Peek().Children.Add(element);
                        else if (root is null) root = element;
                        if (!empty) open.Push(element);
                        break;
                    }
                    case XmlNodeType.EndElement:
                        open.Pop();
                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA:
                        // Only a style element's text is used. Everything else is ignored, so it costs nothing.
                        if (open.Count > 0 && open.Peek() is { Name: "style", IsSvg: true } style) style.AppendText(reader.Value);
                        break;
                }
            }
        }
        catch (XmlException ex)
        {
            throw new SvgRefusedException(
                hasDtd && ex.Message.Contains("entity", StringComparison.OrdinalIgnoreCase)
                    ? "it uses an entity declared in its DTD, and DTDs are not read"
                    : $"it isn't valid XML (line {ex.LineNumber}: {FirstSentence(ex.Message)})");
        }

        return root ?? throw new SvgRefusedException("it has no elements");
    }

    private static string FirstSentence(string message)
    {
        var end = message.IndexOf('.', StringComparison.Ordinal);
        return end > 0 ? message[..end] : message;
    }
}
