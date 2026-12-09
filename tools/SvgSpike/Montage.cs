using SkiaSharp;

namespace SvgSpike;

/// <summary>A contact sheet: one row per id, one column per renderer folder (the first is the reference), over mid grey.</summary>
public static class Montage
{
    public static void Make(string output, string[] dirs, string[] ids)
    {
        const int cell = 128, pad = 4, label = 14;
        var width = dirs.Length * (cell + pad) + pad;
        var height = ids.Length * (cell + label + pad) + pad;
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(128, 128, 128));
        using var font = new SKFont { Size = 11 };
        using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        for (var row = 0; row < ids.Length; row++)
        {
            var y = pad + row * (cell + label + pad);
            canvas.DrawText(ids[row].Length > 90 ? ids[row][^90..] : ids[row], pad, y + 10, font, paint);
            for (var col = 0; col < dirs.Length; col++)
            {
                var file = Path.Combine(dirs[col], ids[row] + ".png");
                var x = pad + col * (cell + pad);
                canvas.DrawRect(x, y + label, cell, cell, new SKPaint { Color = new SKColor(150, 150, 150) });
                if (!File.Exists(file)) continue;
                using var img = SKBitmap.Decode(file);
                canvas.DrawBitmap(img, new SKRect(x, y + label, x + cell, y + label + cell));
            }
        }
        using var data = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(output, data.ToArray());
    }
}
