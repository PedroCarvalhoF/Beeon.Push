using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;

// Testes sem inscrições reais e sem tráfego de rede.
var dir = Directory.CreateTempSubdirectory("beeon-check-").FullName;
int total = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception("Falhou " + label);
    Console.WriteLine("OK  " + label);
    total++;
}
try
{
    var keys = ServerKeys.Load(dir);
    Check(keys == ServerKeys.Load(dir), "Reutilização das chaves");
    var recipient = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    var pub = recipient.ExportParameters(false).Q;
    var sub = new BrowserSubscription("https://fcm.googleapis.com/fcm/send/FAKE",
        new(WebEncoders.Base64UrlEncode(new byte[] { 4 }.Concat(pub.X!).Concat(pub.Y!).ToArray()),
            WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16))));
    Check(WebGateway.Valid(sub), "Formato da inscrição de teste");
    Check(!WebGateway.Valid(sub with { Endpoint = "https://example.org/teste" }), "Filtro de destino");
    Check(!WebGateway.Valid(sub with { Keys = new("inválida", "inválida") }), "Validação das chaves");
    var db = new Store(Path.Combine(dir, "push.db"));
    var a = db.Register("A"); var b = db.Register("B");
    var input = new SendRequest(a, "Teste local", "Mensagem reservada", "push");
    Check(db.Enqueue(input, "1") == "unsubscribed", "Permissão necessária para push");
    Check(db.Subscribe(a,sub) && !db.Subscribe(b,sub), "Inscrição exclusiva por dispositivo");
    var id = db.Enqueue(input, "1");
    Check(db.Enqueue(input,"1") == id && db.History(a).Count == 1, "Idempotência");
    Check(db.Enqueue(input with { Body = "outro" }, "1") == "conflict", "Conflito de idempotência");
    Check(db.History(b).Count == 0, "Isolamento de históricos");
    var restarted = new Store(Path.Combine(dir, "push.db"));
    var p = restarted.Next()!;
    Check(p.Notice.Id == id, "Fila persistente");
    var fake = new SimulatedHandler();
    using var sender = new WebGateway(keys,"https://example.org",fake);
    using var direct = new WebGateway(keys, "https://example.org", fake, directOnly: true);
    Check((await direct.Send(p,default)).State == "cancelled" && !fake.WasSigned, "Modo direto sem envio ao provedor");
    var result = await sender.Send(p,default);
    Check(result.State == "accepted" && fake.WasSigned && fake.WasEncrypted, "Web Push assinado com VAPID e conteúdo aes128gcm");
    fake.Status = 429;
    var later = await sender.Send(p,default);
    Check(later.State == "pending" && later.RetrySeconds >= 60, "Respeita Retry-After");
    Check((await sender.Send(p with {Notice = p.Notice with {Attempts = 3}},default)).State == "failed", "Limite de tentativas");
    fake.Status = 403;
    Check((await sender.Send(p,default)).State == "failed", "Falha de autenticação não entra em ciclo");
    fake.Status = 410;
    db.Complete(p,await sender.Send(p,default));
    Check(!db.Subscribed(a) && db.History(a)[0].State == "expired", "Remoção de inscrição expirada");
    db.Subscribe(a,sub);
    db.Enqueue(input with { DelaySeconds=30 }, "2");
    Check(db.Next() == null, "Agendamento");
    db.Unsubscribe(a);
    Check(db.History(a)[0].State == "cancelled", "Desativar cancela o push pendente");
    db.Enqueue(input with { Channel = "direct" }, "3");
    Check(db.Next()?.Notice.Channel == "direct", "Aviso direto sem assinatura Web Push");
    Console.WriteLine($"{total} verificações concluídas.");
}
finally
{
    SqliteConnection.ClearAllPools();
    Directory.Delete(dir,true);
}

sealed class SimulatedHandler : HttpMessageHandler
{
    public int Status = 201;
    public bool WasSigned, WasEncrypted;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var raw = await request.Content!.ReadAsByteArrayAsync(ct);
        WasSigned = string.Equals(request.Headers.Authorization?.Scheme, "vapid", StringComparison.OrdinalIgnoreCase);
        WasEncrypted = request.Content.Headers.ContentEncoding.Contains("aes128gcm")
            && raw.Length > 64 && !Encoding.UTF8.GetString(raw).Contains("Mensagem reservada");
        var response = new HttpResponseMessage((HttpStatusCode)Status) { RequestMessage = request };
        if (Status == 429) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(60));
        return response;
    }
}
