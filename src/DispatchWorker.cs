using Microsoft.AspNetCore.SignalR;

public sealed class DispatchWorker(Store db, WebGateway web, IHubContext<LiveHub> hub,
    ILogger<DispatchWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var p = db.Next();
                if (p == null) { await Task.Delay(400, ct); continue; }
                Outcome result;
                try
                {
                    result = p.Notice.Channel == "push" ? await web.Send(p, ct) : new("stored");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // URLs de inscrição, chaves e conteúdo não entram nos logs.
                    log.LogWarning("Falha no envio {Id}. Tipo {Error}", p.Notice.Id, ex.GetType().Name);
                    result = new("failed");
                }
                db.Complete(p, result);
                var notice = p.Notice with { State = result.State, Code = result.Code, Attempts = p.Notice.Attempts + 1 };
                log.LogInformation("Mensagem {MessageId} ({Channel}) → {State}, tentativa {Attempt}",
                    notice.Id, notice.Channel, notice.State, notice.Attempts);
                await hub.Clients.Group(p.DeviceId).SendAsync("changed", notice, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogWarning("Falha no processamento. Tipo {Error}", ex.GetType().Name);
                await Task.Delay(2000, ct);
            }
        }
    }
}
