using System;
using System.Drawing;
using System.IO;
using QRCoder;

namespace MuSync.Utils;

/// <summary>只在本机编码 Steam 扫码挑战，不向图片服务发送登录链接。</summary>
internal static class SteamQrCode
{
    internal static bool IsSteamChallenge(string? value) =>
        value is { Length: > 0 and <= 512 } &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("s.team", StringComparison.OrdinalIgnoreCase) &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        uri.AbsolutePath.StartsWith("/q/", StringComparison.Ordinal);

    internal static Bitmap CreateBitmap(string challenge, int maxPixels = 224)
    {
        if (!IsSteamChallenge(challenge)) throw new ArgumentException("Invalid Steam QR challenge.", nameof(challenge));
        if (maxPixels < 128) throw new ArgumentOutOfRangeException(nameof(maxPixels));
        using var data = QRCodeGenerator.GenerateQrCode(challenge, QRCodeGenerator.ECCLevel.M);
        using var renderer = new PngByteQRCode(data);
        // 使用整数倍像素并保留四模块白边；不拉伸位图，避免高 DPI 下把模块边界插值成灰色。
        var scale = Math.Max(1, maxPixels / data.ModuleMatrix.Count);
        using var stream = new MemoryStream(renderer.GetGraphic(scale));
        using var image = Image.FromStream(stream);
        return new Bitmap(image);
    }
}
