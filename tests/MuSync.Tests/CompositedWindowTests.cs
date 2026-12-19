using System;
using System.Reflection;
using System.Windows.Forms;
using MuSync;
using Xunit;

namespace MuSync.Tests;

/// <summary>
/// 主页 ⇄ 设置页、设置页之间的切换改成整窗合成后再显示（2026-12-20）：
/// 主窗口必须带 WS_EX_COMPOSITED，否则分批 Show/Hide 时会看到一小块一小块地刷新。
/// </summary>
public class CompositedWindowTests
{
    private const int WS_EX_COMPOSITED = 0x02000000;

    [Fact]
    public void MainForm_CreateParams_IncludesWsExComposited()
    {
        using var form = new MainForm();
        var property = typeof(MainForm).GetProperty("CreateParams", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(property);
        var cp = (CreateParams)property!.GetValue(form)!;
        Assert.True((cp.ExStyle & WS_EX_COMPOSITED) != 0, $"主窗口缺少 WS_EX_COMPOSITED: ExStyle=0x{cp.ExStyle:X}");
    }

    [Fact]
    public void SettingsTabs_AreDoubleBuffered()
    {
        using var view = new SettingsView();
        var pages = typeof(SettingsView).GetField("_pages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
        var tab = (TabControl)pages;
        var prop = typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((bool)prop.GetValue(tab)!);
    }
}
