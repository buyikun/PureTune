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
    public bool HasVerifiedMembershipAt(DateTimeOffset now) => IsLoggedIn && PlaybackReady && Verification == EntitlementVerification.Verified && (ExpiresAt is null || ExpiresAt > now);
    public bool HasVerifiedMembership => HasVerifiedMembershipAt(DateTimeOffset.UtcNow);
    public string DisplayStatus => !IsLoggedIn ? "未登录" : !PlaybackReady ? "播放未就绪" : Verification == EntitlementVerification.Unknown ? "权益待验证" : HasVerifiedMembership ? $"会员已验证{(ExpiresAt is null ? "" : $"（至 {ExpiresAt:yyyy-MM-dd}）")}" : "会员已过期";
    public static AccountEntitlementState FromObserved(string platform, bool loggedIn, bool playbackReady, bool membershipObserved, string? benefit = null, DateTimeOffset? expiresAt = null)
        => new(platform, loggedIn, playbackReady, membershipObserved ? EntitlementVerification.Verified : EntitlementVerification.Unknown, membershipObserved ? benefit : null, membershipObserved ? expiresAt : null);
    public static AccountEntitlementState Unknown(string platform, bool loggedIn = false) => new(platform, loggedIn, false, EntitlementVerification.Unknown, null, null);
}
