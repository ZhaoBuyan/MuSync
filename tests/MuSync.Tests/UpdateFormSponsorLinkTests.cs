using System;
using System.Linq;
using System.Windows.Forms;
using MuSync;
using MuSync.Utils;
using Xunit;

namespace MuSync.Tests;

/// <summary>
/// 更新窗口里的可点击赞助入口（2026-12-20 加）：
/// 更新说明是只读 TextBox，显示不了图片也点不了链接；所以在窗口上加一个 LinkLabel 指向 README 的赞助一节。
/// </summary>
public class UpdateFormSponsorLinkTests
{
    private static UpdateChecker.UpdateInfo Info() => new()
    {
        Tag = "v9.9.9",
        Version = "9.9.9",
        Body = "### 更新\n\n- 一条",
        Url = "https://example.invalid/release",
        Assets = [],
    };

    [Fact]
    public void UpdateDialog_HasClickableSponsorLink_InsideClientArea()
    {
        using var form = new UpdateForm("0.0.1", Info());
        _ = form.Handle;
        form.PerformLayout();

        var link = form.Controls.OfType<LinkLabel>().SingleOrDefault(l => l.Name == "SupportLink");
        Assert.NotNull(link);
        Assert.True(link!.AutoSize);
        Assert.True(link.Left >= 0 && link.Right <= form.ClientSize.Width && link.Bottom <= form.ClientSize.Height,
            $"赞助链接出了客户区: {link.Bounds} / {form.ClientSize}");
        Assert.True(link.PreferredWidth > 0);
    }

    [Fact]
    public void SponsorLink_PointsAtReadmeSupportSection_OverHttps()
    {
        Assert.StartsWith("https://github.com/ZhaoBuyan/MuSync#", FeedbackLink.SupportUrl);
        Assert.True(SafeUrl.IsHttpUrl(FeedbackLink.SupportUrl));
    }
}
