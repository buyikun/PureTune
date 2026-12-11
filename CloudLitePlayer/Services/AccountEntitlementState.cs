namespace CloudLitePlayer.Services;

public enum EntitlementVerification { Unknown, Verified }
public sealed record AccountEntitlementState(
    string Platform,
    bool IsLoggedIn,
    bool PlaybackReady,
    EntitlementVerification Verification,
    string? Benefit,
    DateTimeOffset? ExpiresAt)
{
    public bool HasVerifiedMembership => IsLoggedIn && PlaybackReady && Verification == EntitlementVerification.Verified && (ExpiresAt is null || ExpiresAt > DateTimeOffset.UtcNow);
    public string DisplayStatus => !IsLoggedIn ? "未登录" : !PlaybackReady ? "播放未就绪" : Verification == EntitlementVerification.Unknown ? "权益待验证" : HasVerifiedMembership ? $"会员已验证{(ExpiresAt is null ? "" : $"（至 {ExpiresAt:yyyy-MM-dd}）")}" : "会员已过期";
    public static AccountEntitlementState Unknown(string platform, bool loggedIn = false) => new(platform, loggedIn, false, EntitlementVerification.Unknown, null, null);
}
