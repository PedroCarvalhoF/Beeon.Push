public sealed record SendRequest(string DeviceId, string Title, string Body, string Channel, int DelaySeconds = 0)
{
    public bool Valid() => Guid.TryParseExact(DeviceId, "N", out _) &&
        !string.IsNullOrWhiteSpace(Title) && Title.Length <= 65 &&
        !string.IsNullOrWhiteSpace(Body) && Body.Length <= 280 &&
        Channel is "direct" or "push" && DelaySeconds is >= 0 and <= 3600;
}
public sealed record BrowserKeys(string P256dh, string Auth);
public sealed record BrowserSubscription(string Endpoint, BrowserKeys Keys);
internal sealed record PanelSession(string DeviceId, string? PublicKey, bool PushEnabled, bool Subscribed);
internal sealed record MessageQueued(string Id);
public sealed record Notice(string Id, string Channel, string Title, string Body, long Due, string State, int Attempts, int? Code);
public sealed record Pending(string DeviceId, Notice Notice, BrowserSubscription? Subscription);
public sealed record Outcome(string State, int? Code = null, int RetrySeconds = 0);
