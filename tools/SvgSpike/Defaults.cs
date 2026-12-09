using Svg;
using Svg.Skia;

namespace SvgSpike;

public static class Defaults
{
    public static int Run()
    {
        using var svg = new SKSvg();
        var s = svg.Settings;
        Console.WriteLine($"SKSvgSettings: EnableJavaScript={s.EnableJavaScript} EnableExternalJavaScript={s.EnableExternalJavaScript} EnableSvgFonts={s.EnableSvgFonts} EnableTextReferences={s.EnableTextReferences} JsTimeoutMs={s.JavaScriptTimeoutMilliseconds} JsMaxStatements={s.JavaScriptMaxStatements}");
        var o = new SvgDocumentLoadOptions();
        Console.WriteLine($"SvgDocumentLoadOptions: ProcessingMode={o.ProcessingMode} ExternalResources={o.ExternalResources} PreserveUnknownElements={o.PreserveUnknownElements} PreferSvg2Href={o.PreferSvg2Href}");
        return 0;
    }
}
