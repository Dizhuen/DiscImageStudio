using DiscImageStudio.Core;
using DiscImageStudio.ImageIO;

namespace DiscImageStudio.Automation;

/// <summary>
/// Pure cross-platform software compositor that renders all visible <see cref="ProjectLayer"/>
/// entries from a <see cref="ProjectDocument"/> onto a square BGRA32 PNG canvas matching the
/// millimeter coordinate system of the desktop Design workspace.
/// </summary>
public static class HeadlessLayerComposer
{
    public static (string OutputPath, int SizePx, int RenderedLayers) ComposeProjectToPng(
        ProjectDocument project,
        string outputPath,
        int sizePx = 2048,
        bool maskToDiscRing = false,
        byte backgroundR = 255,
        byte backgroundG = 255,
        byte backgroundB = 255)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Output path is required.", nameof(outputPath));
        }

        if (sizePx < 64 || sizePx > 8192)
        {
            throw new ArgumentOutOfRangeException(nameof(sizePx), "Canvas size must be between 64 and 8192 pixels.");
        }

        double outerR = project.Geometry.OuterRadiusMm;
        double innerR = project.Geometry.InnerRadiusMm;
        double diameterMm = outerR * 2.0;

        byte[] canvas = new byte[sizePx * sizePx * 4];
        for (int i = 0; i < canvas.Length; i += 4)
        {
            canvas[i] = backgroundB;
            canvas[i + 1] = backgroundG;
            canvas[i + 2] = backgroundR;
            canvas[i + 3] = 255;
        }

        int renderedLayers = 0;
        double mmPerPixel = diameterMm / sizePx;
        double halfSize = (sizePx - 1) * 0.5;

        foreach (ProjectLayer layer in project.Layers)
        {
            if (!layer.Visible || string.IsNullOrWhiteSpace(layer.ImagePath) || !File.Exists(layer.ImagePath))
            {
                continue;
            }

            BgraRaster src = RasterCodec.LoadBgra32(layer.ImagePath);
            if (src.Width <= 0 || src.Height <= 0)
            {
                continue;
            }

            double maxDim = Math.Max(src.Width, src.Height);
            double baseWidthMm = diameterMm * (src.Width / maxDim);
            double baseHeightMm = diameterMm * (src.Height / maxDim);
            double drawWidthMm = baseWidthMm * layer.Scale;
            double drawHeightMm = baseHeightMm * layer.Scale;
            if (drawWidthMm <= 1e-6 || drawHeightMm <= 1e-6)
            {
                continue;
            }

            double rad = -layer.RotationDeg * (Math.PI / 180.0);
            double cos = Math.Cos(rad);
            double sin = Math.Sin(rad);
            double halfW = drawWidthMm * 0.5;
            double halfH = drawHeightMm * 0.5;
            double invW = src.Width / drawWidthMm;
            double invH = src.Height / drawHeightMm;

            Parallel.For(0, sizePx, py =>
            {
                double yMm = (py - halfSize) * mmPerPixel;
                double dy = yMm - layer.TranslateYMm;
                int rowOffset = py * sizePx * 4;

                for (int px = 0; px < sizePx; px++)
                {
                    double xMm = (px - halfSize) * mmPerPixel;
                    double dx = xMm - layer.TranslateXMm;

                    double localX = dx * cos - dy * sin;
                    double localY = dx * sin + dy * cos;

                    double u = (localX + halfW) * invW;
                    double v = (localY + halfH) * invH;
                    if (u < 0 || u >= src.Width - 1e-6 || v < 0 || v >= src.Height - 1e-6)
                    {
                        continue;
                    }

                    int x0 = Math.Clamp((int)Math.Floor(u), 0, src.Width - 1);
                    int y0 = Math.Clamp((int)Math.Floor(v), 0, src.Height - 1);
                    int x1 = Math.Min(x0 + 1, src.Width - 1);
                    int y1 = Math.Min(y0 + 1, src.Height - 1);
                    double fx = Math.Clamp(u - x0, 0.0, 1.0);
                    double fy = Math.Clamp(v - y0, 0.0, 1.0);

                    int i00 = (y0 * src.Width + x0) * 4;
                    int i10 = (y0 * src.Width + x1) * 4;
                    int i01 = (y1 * src.Width + x0) * 4;
                    int i11 = (y1 * src.Width + x1) * 4;

                    double w00 = (1.0 - fx) * (1.0 - fy);
                    double w10 = fx * (1.0 - fy);
                    double w01 = (1.0 - fx) * fy;
                    double w11 = fx * fy;

                    double sb = src.Pixels[i00] * w00 + src.Pixels[i10] * w10 + src.Pixels[i01] * w01 + src.Pixels[i11] * w11;
                    double sg = src.Pixels[i00 + 1] * w00 + src.Pixels[i10 + 1] * w10 + src.Pixels[i01 + 1] * w01 + src.Pixels[i11 + 1] * w11;
                    double sr = src.Pixels[i00 + 2] * w00 + src.Pixels[i10 + 2] * w10 + src.Pixels[i01 + 2] * w01 + src.Pixels[i11 + 2] * w11;
                    double sa = (src.Pixels[i00 + 3] * w00 + src.Pixels[i10 + 3] * w10 + src.Pixels[i01 + 3] * w01 + src.Pixels[i11 + 3] * w11) / 255.0;

                    if (sa <= 0.001)
                    {
                        continue;
                    }

                    int dst = rowOffset + px * 4;
                    double invA = 1.0 - sa;
                    canvas[dst] = (byte)Math.Clamp(Math.Round(sb * sa + canvas[dst] * invA), 0, 255);
                    canvas[dst + 1] = (byte)Math.Clamp(Math.Round(sg * sa + canvas[dst + 1] * invA), 0, 255);
                    canvas[dst + 2] = (byte)Math.Clamp(Math.Round(sr * sa + canvas[dst + 2] * invA), 0, 255);
                    canvas[dst + 3] = 255;
                }
            });

            renderedLayers++;
        }

        if (maskToDiscRing)
        {
            double innerR2 = innerR * innerR;
            double outerR2 = outerR * outerR;
            Parallel.For(0, sizePx, py =>
            {
                double yMm = (py - halfSize) * mmPerPixel;
                int rowOffset = py * sizePx * 4;
                for (int px = 0; px < sizePx; px++)
                {
                    double xMm = (px - halfSize) * mmPerPixel;
                    double r2 = xMm * xMm + yMm * yMm;
                    if (r2 < innerR2 || r2 > outerR2)
                    {
                        int dst = rowOffset + px * 4;
                        canvas[dst] = backgroundB;
                        canvas[dst + 1] = backgroundG;
                        canvas[dst + 2] = backgroundR;
                        canvas[dst + 3] = 255;
                    }
                }
            });
        }

        string fullOutputPath = Path.GetFullPath(outputPath);
        string? dir = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        RasterCodec.SavePng(fullOutputPath, sizePx, sizePx, canvas, grayscale: false);
        return (fullOutputPath, sizePx, renderedLayers);
    }
}
