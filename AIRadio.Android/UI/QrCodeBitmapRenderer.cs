using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace AIRadio.Android.UI;

/// <summary>
/// 将 <see cref="QrMatrixEncoder"/> 产出的二维码矩阵渲染为清晰无抗锯齿的白底黑码位图（含 4 模块静区）。
/// </summary>
internal static class QrCodeBitmapRenderer
{
    private const int QuietZoneModules = 4;

    public static WriteableBitmap? Render(string text, int minPixels = 220)
    {
        var matrix = QrMatrixEncoder.Encode(text);
        if (matrix is null)
            return null;

        var modules = matrix.GetLength(0);
        var totalModules = modules + QuietZoneModules * 2;
        var scale = Math.Max(2, (minPixels + totalModules - 1) / totalModules);
        var dim = totalModules * scale;

        var bitmap = new WriteableBitmap(
            new PixelSize(dim, dim),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);

        using var fb = bitmap.Lock();
        var rowBytes = new byte[fb.RowBytes];
        for (var py = 0; py < dim; py++)
        {
            var my = py / scale - QuietZoneModules;
            for (var px = 0; px < dim; px++)
            {
                var mx = px / scale - QuietZoneModules;
                var isDark = my >= 0 && my < modules && mx >= 0 && mx < modules && matrix[my, mx];
                var c = isDark ? (byte)0x11 : (byte)0xFF;
                var o = px * 4;
                rowBytes[o] = c;     // B
                rowBytes[o + 1] = c; // G
                rowBytes[o + 2] = c; // R
                rowBytes[o + 3] = 0xFF;
            }
            Marshal.Copy(rowBytes, 0, fb.Address + py * fb.RowBytes, fb.RowBytes);
        }

        return bitmap;
    }
}
