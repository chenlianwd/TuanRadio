using System.Security.Cryptography;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using Android.Widget;

namespace TuanRadio.Plugins.Example;

[Activity(Label = "TuanRadio Plugin source", MainLauncher = true, Exported = true)]
public sealed class PluginStatusActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var fingerprint = ReadSignerFingerprint();
        var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
        layout.SetPadding(48, 72, 48, 48);

        layout.AddView(new TextView(this)
        {
            Text = "TuanRadio Plugin source",
            TextSize = 20
        });
        layout.AddView(new TextView(this)
        {
            Text = $"包名：{PackageName}\n版本：{ReadVersionCode()}\n证书 SHA-256 指纹（请与独立可信渠道核对）：\n{fingerprint}\n\n" +
                   "国产系统若无法跨应用绑定，请在下方进入系统应用信息允许自启动或关联启动。"
        });

        var copy = new Button(this) { Text = "复制证书指纹" };
        copy.Click += (_, _) =>
        {
            if (GetSystemService(ClipboardService) is ClipboardManager clipboard)
            {
                clipboard.PrimaryClip = ClipData.NewPlainText("TuanRadio Plugin Fingerprint", fingerprint);
                Toast.MakeText(this, "已复制证书指纹", ToastLength.Short)?.Show();
            }
        };
        layout.AddView(copy);

        var settings = new Button(this) { Text = "打开系统应用信息" };
        settings.Click += (_, _) =>
        {
            using var uri = global::Android.Net.Uri.Parse($"package:{PackageName}");
            using var intent = new Intent(Settings.ActionApplicationDetailsSettings, uri);
            StartActivity(intent);
        };
        layout.AddView(settings);

        var scroll = new ScrollView(this);
        scroll.AddView(layout);
        SetContentView(scroll);
    }

    private long ReadVersionCode()
    {
        using var info = PackageManager!.GetPackageInfo(PackageName!, 0);
        return info?.LongVersionCode ?? 0;
    }

    private string ReadSignerFingerprint()
    {
        using var info = PackageManager!.GetPackageInfo(PackageName!, PackageInfoFlags.SigningCertificates);
        var signer = info?.SigningInfo?.GetApkContentsSigners()?.FirstOrDefault();
        return signer == null ? "" : Convert.ToHexString(SHA256.HashData(signer.ToByteArray()!));
    }
}
