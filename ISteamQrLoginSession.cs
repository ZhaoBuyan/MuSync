using System;
using System.Threading;
using System.Threading.Tasks;

namespace MuSync;

/// <summary>扫码窗口需要的会话能力；界面测试使用离线实现，不接触真实 Steam 账号。</summary>
internal interface ISteamQrLoginSession
{
    bool IsLoggedOn { get; }
    bool RememberSession { get; set; }
    string? LoginError { get; }
    Task<bool> LoginWithQrAsync(Action<string> challengeChanged, CancellationToken cancellationToken);
}
