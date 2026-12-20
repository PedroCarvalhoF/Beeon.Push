using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.AspNetCore.WebUtilities;

public sealed record ServerKeys(string PublicKey, string PrivateKey)
{
    public static ServerKeys Load(string dir)
    {
        string path = Path.Combine(dir, "vapid.json");
        if (File.Exists(path))
            return JsonSerializer.Deserialize<ServerKeys>(File.ReadAllText(path))
                ?? throw new InvalidDataException("Confira o arquivo de chaves VAPID.");
        if (File.Exists(Path.Combine(dir, "push.db")))
            throw new InvalidOperationException("Banco sem chaves. Restaure o vapid.json correspondente.");
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = ec.ExportParameters(true);
        byte[] point = [4, .. p.Q.X!, .. p.Q.Y!];
        var keys = new ServerKeys(WebEncoders.Base64UrlEncode(point), WebEncoders.Base64UrlEncode(p.D!));
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        JsonSerializer.Serialize(output, keys);
        return keys;
    }
}

// Entrega padrão RFC 8030 / 8291 / 8292. Nada de chave privada na aplicação cliente.
public sealed class WebGateway : IDisposable
{
    readonly VapidAuthentication auth;
    readonly HttpClient http;
    readonly PushServiceClient sender;
    readonly bool directOnly;

    public WebGateway(ServerKeys keys, string subject, HttpMessageHandler? testHandler = null, bool directOnly = false)
    {
        this.directOnly = directOnly;
        auth = new VapidAuthentication(keys.PublicKey, keys.PrivateKey) { Subject = subject };
        http = new HttpClient(testHandler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromSeconds(5)
        }) { Timeout = TimeSpan.FromSeconds(12), DefaultRequestVersion = HttpVersion.Version20 };
        sender = new PushServiceClient(http) { AutoRetryAfter = false };
    }

    public static bool Valid(BrowserSubscription? s)
    {
        if (s?.Endpoint is not { Length: > 0 and <= 3000 } || s.Keys?.P256dh?.Length != 87 ||
            s.Keys.Auth?.Length != 22 || !Uri.TryCreate(s.Endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo != "" || uri.Fragment != "" ||
            uri.AbsolutePath.Length < 2 || !uri.IsWellFormedOriginalString()) return false;
        var host = uri.IdnHost.ToLowerInvariant();
        if (!(host is "fcm.googleapis.com" or "updates.push.services.mozilla.com" or "web.push.apple.com"
            || host.EndsWith(".notify.windows.com", StringComparison.Ordinal)
            || host.EndsWith(".push.apple.com", StringComparison.Ordinal))) return false;
        try
        {
            byte[] raw = WebEncoders.Base64UrlDecode(s.Keys.P256dh);
            if (raw.Length != 65 || raw[0] != 4 || WebEncoders.Base64UrlDecode(s.Keys.Auth).Length != 16) return false;
            using var key = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = raw[1..33], Y = raw[33..65] }
            });
            return true;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        { return false; }
    }

    public async Task<Outcome> Send(Pending p, CancellationToken ct)
    {
        if (directOnly) return new("cancelled");
        var n = p.Notice;
        if (p.Subscription is not { } s || !Valid(s)) return new("invalid");
        if (Store.Now - n.Due > 600) return new("stale");
        var sub = new PushSubscription { Endpoint = s.Endpoint };
        sub.SetKey(PushEncryptionKeyName.P256DH, s.Keys.P256dh);
        sub.SetKey(PushEncryptionKeyName.Auth, s.Keys.Auth);
        var payload = JsonSerializer.Serialize(new { id = n.Id, title = n.Title, body = n.Body });
        var push = new PushMessage(payload)
        {
            TimeToLive = (int)Math.Clamp(n.Due + 600 - Store.Now, 1, 600),
            Topic = n.Id, Urgency = PushMessageUrgency.Normal
        };
        try
        {
            await sender.RequestPushMessageDeliveryAsync(sub, push, auth, VapidAuthenticationScheme.Vapid, ct);
            return new("accepted");
        }
        catch (PushServiceClientException ex)
        {
            var code = (int)ex.StatusCode;
            if (code is 404 or 410) return new("expired", code);
            if (code is 408 or 429 or >= 500)
            {
                var after = ex.Headers?.RetryAfter;
                return Retry(n, code, after?.Delta ?? (after?.Date - DateTimeOffset.UtcNow));
            }
            return new("failed", code);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        { return Retry(n); }
        catch (Exception e) when (e is ArgumentException or CryptographicException or FormatException)
        { return new("invalid"); }
    }

    private static Outcome Retry(Notice n, int? code = null, TimeSpan? after = null)
    {
        if (n.Attempts >= 3) return new("failed", code);
        int delay = n.Attempts switch { 0 => 10, 1 => 30, _ => 90 };
        double seconds = Math.Max(delay, Math.Ceiling(after?.TotalSeconds ?? 0));
        if (Store.Now + seconds > n.Due + 600) return new("stale", code);
        return new("pending", code, (int)seconds);
    }

    public void Dispose() { http.Dispose(); auth.Dispose(); }
}
