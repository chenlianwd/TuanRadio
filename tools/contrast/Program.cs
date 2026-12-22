using System.Text;
using AIRadio.Contrast;

// 安卓色板对比度报告。搭配清单与算法在 AndroidPaletteContrast.cs（与门禁用例共用）。
// 用法：dotnet run --project tools/contrast/android-palette-contrast.csproj [输出文件]

var report = AndroidPaletteContrast.Render(AndroidPaletteContrast.Evaluate());
if (args.Length > 0)
{
    File.WriteAllText(args[0], report, new UTF8Encoding(false));
    Console.WriteLine($"written {args[0]}");
}
else
{
    Console.OutputEncoding = new UTF8Encoding(false);
    Console.Write(report);
}
