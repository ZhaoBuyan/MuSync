using System;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using MuSync;
using Xunit;

namespace MuSync.Tests;

/// <summary>
/// 「关于」页右侧的赞赏码（2026-12-20）：内嵌图片 + PictureBox，位于原来空着的右栏。
/// </summary>
public class AboutPageDonateQrTests
{
    private static TabPage AboutPage(SettingsView view) =>
        ((TabControl)typeof(SettingsView).GetField("_pages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!)
            .TabPages.Cast<TabPage>().Last();

    [Fact]
    public void AboutPage_HasDonateQr_WithImage_InsidePage()
    {
        using var view = new SettingsView();
        _ = view.Handle;
        view.PerformLayout();
        var about = AboutPage(view);
        var qr = about.Controls.OfType<PictureBox>().SingleOrDefault(p => p.Name == "DonateQr");

        Assert.NotNull(qr);
        Assert.NotNull(qr!.Image);
        Assert.True(qr.Image!.Width > 0);
        Assert.True(qr.Right <= about.ClientSize.Width, $"赞赏码出了右边界: {qr.Bounds} / {about.ClientSize}");
        Assert.True(qr.Bottom <= about.ClientSize.Height);
        // 右侧空白区：不能盖到左栏的文字/按钮上
        Assert.True(qr.Left >= 400, $"赞赏码应在右栏: {qr.Bounds}");
    }
}
