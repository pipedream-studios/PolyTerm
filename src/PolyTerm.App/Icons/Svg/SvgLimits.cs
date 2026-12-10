namespace PolyTerm.App.Icons.Svg;

/// <summary>
/// What the SVG reader allows (issue #599, the spec comment on #573). The files are untrusted, so every limit is
/// checked while reading and a file over one is refused at once, never drawn in part.
/// </summary>
internal static class SvgLimits
{
    /// <summary>Bytes in one file.</summary>
    public const int MaxFileBytes = 128 * 1024;

    /// <summary>Elements drawn, counting each one again every time a <c>use</c> brings it in.</summary>
    public const int MaxElements = 2000;

    /// <summary>Levels of elements below the root <c>svg</c>, counting each <c>use</c> as a level.</summary>
    public const int MaxDepth = 16;

    /// <summary>Characters of path data (or of <c>points</c>) in one shape.</summary>
    public const int MaxPathChars = 64_000;

    /// <summary>A <c>use</c> inside a <c>use</c>.</summary>
    public const int MaxUseDepth = 8;

    /// <summary>Characters in one <c>style</c> attribute.</summary>
    public const int MaxStyleAttributeChars = 4096;

    /// <summary>Rules in the file's <c>style</c> elements (a selector list counts once per selector).</summary>
    public const int MaxCssRules = 1024;

    /// <summary>
    /// Path operations drawn in all, counting each again when a <c>use</c> or a clip path repeats it. The files in the
    /// spike's 22 packs that fit the other limits have under 40,000.
    /// </summary>
    public const int MaxDrawnPathOps = 250_000;

    /// <summary>
    /// Elements of any kind, drawn or not, in the XML. A guard for the reader itself: a file with this many is
    /// refused before any of it is looked at.
    /// </summary>
    public const int MaxXmlElements = 8000;

    /// <summary>Levels of elements of any kind in the XML.</summary>
    public const int MaxXmlDepth = 64;

    /// <summary>Gradients that name another gradient's stops or attributes, in a row.</summary>
    public const int MaxGradientChain = 8;

    /// <summary>Elements with a <c>mask</c>, counting each again every time a <c>use</c> repeats it (issue #601).</summary>
    public const int MaxMaskedElements = 128;

    /// <summary>Elements with a <c>filter</c>, counted the same way.</summary>
    public const int MaxFilteredElements = 128;

    /// <summary>Primitives in one filter.</summary>
    public const int MaxFilterPrimitives = 24;

    /// <summary>
    /// The size of a filter's graph if it were walked as a tree, where a result that two primitives use counts twice.
    /// A graph that doubles at each step is small to write and huge to draw.
    /// </summary>
    public const int MaxFilterGraph = 128;

    /// <summary>Filtered elements inside filtered elements: each is a layer, and the costs multiply.</summary>
    public const int MaxFilterNesting = 4;

    /// <summary>Inputs of one <c>feMerge</c>.</summary>
    public const int MaxMergeInputs = 16;

    /// <summary>Largest <c>stdDeviation</c> of a blur, in user units.</summary>
    public const double MaxBlur = 256;

    /// <summary>Largest <c>stdDeviation</c>, as a multiple of the drawing's longer side. A blur wider than the drawing is a flat smear.</summary>
    public const double MaxBlurPerDrawing = 1;

    /// <summary>Largest <c>feMorphology</c> radius, in user units.</summary>
    public const double MaxMorphologyRadius = 4;

    /// <summary>Largest value any number may have. Beyond it, arithmetic on coordinates stops being exact.</summary>
    public const double MaxMagnitude = 1e9;
}
