using AIRadio.Android.Platform;

namespace AIRadio.Core.Tests.Android;

// 要不要给省电引导：进了白名单一律不提醒；没进时看省电模式和厂商
public sealed class BackgroundPlaybackRulesTests
{
    [Theory]
    [InlineData("Meizu", false, false, BackgroundPlaybackVerdict.VendorRestriction)]
    [InlineData("HUAWEI", false, false, BackgroundPlaybackVerdict.VendorRestriction)]
    [InlineData("  honor  ", false, false, BackgroundPlaybackVerdict.VendorRestriction)]
    [InlineData("Google", false, false, BackgroundPlaybackVerdict.Unrestricted)]
    [InlineData("samsung", false, false, BackgroundPlaybackVerdict.Unrestricted)]
    [InlineData("", false, false, BackgroundPlaybackVerdict.Unrestricted)]
    [InlineData(null, false, false, BackgroundPlaybackVerdict.Unrestricted)]
    [InlineData("Google", true, false, BackgroundPlaybackVerdict.PowerSave)]
    [InlineData("Meizu", true, false, BackgroundPlaybackVerdict.PowerSave)]
    [InlineData("Meizu", true, true, BackgroundPlaybackVerdict.Unrestricted)]
    [InlineData("Meizu", false, true, BackgroundPlaybackVerdict.Unrestricted)]
    public void Evaluate_CombinesWhitelistPowerSaveAndManufacturer(
        string? manufacturer, bool powerSave, bool exempt, BackgroundPlaybackVerdict expected)
    {
        Assert.Equal(expected, BackgroundPlaybackRules.Evaluate(new BackgroundPlaybackState(powerSave, exempt, manufacturer ?? string.Empty)));
    }

    [Theory]
    [InlineData("xiaomi")]
    [InlineData("huawei")]
    [InlineData("honor")]
    [InlineData("oppo")]
    [InlineData("realme")]
    [InlineData("oneplus")]
    [InlineData("vivo")]
    [InlineData("Meizu")]
    [InlineData("  XIAOMI  ")]
    public void KnownVendors_HaveAutostartEntriesInPackageSlashClassForm(string manufacturer)
    {
        var components = BackgroundPlaybackRules.AutostartComponentsFor(manufacturer);

        Assert.NotEmpty(components);
        Assert.All(components, component => Assert.Contains('/', component));
    }

    // 会清后台、但没有已知自启动入口的厂商：只提醒，不给「自启动管理」按钮
    [Theory]
    [InlineData("nubia")]
    [InlineData("zte")]
    [InlineData("Google")]
    [InlineData("")]
    [InlineData(null)]
    public void VendorsWithoutAKnownPage_HaveNoAutostartEntries(string? manufacturer)
    {
        Assert.Empty(BackgroundPlaybackRules.AutostartComponentsFor(manufacturer));
    }
}
