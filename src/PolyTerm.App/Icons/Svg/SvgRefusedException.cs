namespace PolyTerm.App.Icons.Svg;

/// <summary>
/// An SVG file the reader won't draw, and why. The message names the file and the element or property
/// (<c>"icons/new.svg": &lt;pattern&gt; isn't supported</c>). A file that is refused is not drawn at all.
/// </summary>
internal sealed class SvgRefusedException : Exception
{
    /// <summary>The file's name, or null while it is still being read and the reader hasn't added it.</summary>
    public string? FileName { get; }

    /// <summary>What is wrong with the file, without its name.</summary>
    public string Reason { get; }

    public SvgRefusedException(string reason)
        : base(reason)
    {
        Reason = reason;
    }

    public SvgRefusedException(string fileName, string reason)
        : base($"\"{fileName}\": {reason}")
    {
        FileName = fileName;
        Reason = reason;
    }

    public SvgRefusedException()
        : this("it can't be drawn")
    {
    }

    public SvgRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
        Reason = message;
    }
}
