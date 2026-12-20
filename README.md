# Beeon Push

Protótipo independente em ASP.NET Core 10, com uma PWA de teste. A API, a fila, o histórico, as chaves de envio e o controle das inscrições ficam no seu servidor. Não exige cartão, conta em plataforma de disparos ou cadastro de projeto Firebase. Você mantém os custos da máquina, da conexão e da operação.

| Canal | Quando usar | Como chega |
| --- | --- | --- |
| `direct` | Aviso de estoque na tela do Beeon ou do PDV conectado | SignalR entre o navegador e o seu servidor. Se a conexão cair, o aviso fica no histórico. |
| `push` | Alerta do sistema mesmo com a página fechada | Seu servidor envia Web Push ao endereço fornecido pelo navegador. A entrega final depende do serviço do navegador, da permissão e do aparelho. |

Esta versão é um laboratório de um único ambiente. Use dados fictícios. Ela não altera o Beeon Manager instalado.

## Primeiro teste no Windows

1. Instale o [SDK do .NET 10](https://dotnet.microsoft.com/pt-br/download/dotnet/10.0) no computador de desenvolvimento se ainda não tiver essa versão. Confira com `dotnet --list-sdks`. O Hosting Bundle sozinho serve para hospedar uma publicação e não contém o SDK para compilar o código.
2. Extraia o ZIP e abra a pasta que contém este guia. Execute `Iniciar.cmd` ou use o PowerShell abaixo. A primeira compilação baixa dependências gratuitas do NuGet.
3. Abra [http://localhost:5187](http://localhost:5187) no Chrome, Edge ou Firefox em uma janela comum. Mantenha o processo do servidor ativo.
4. Clique em **Enviar aviso agora**. Confira o aviso de estoque e o histórico. Não precisa de permissão do sistema para este modo.
5. Para experimentar Web Push, clique em **Ativar notificações** e permita os avisos. Clique em **Agendar teste em 15 s** e feche apenas a aba. Verifique as notificações do sistema. Clique na notificação para abrir a central. **Desativar notificações** cancela os próximos envios ainda na fila e pede ao navegador que remova a inscrição.

```powershell
dotnet run --project .\src --configuration Release
```

### Quero usar só o meu servidor

Antes de iniciar, na mesma janela do PowerShell, use os comandos abaixo. Com o modo direto ativo, a página não solicita inscrição Web Push e a API recusa novos envios por esse canal. Os itens Web Push já na fila são cancelados quando vencer o agendamento. Uma mensagem já aceita externamente ainda pode chegar.

```powershell
$env:BEEON_DIRECT_ONLY = "1"
dotnet run --project .\src --configuration Release
```

Para reativar o Web Push, encerre o processo, use `Remove-Item Env:BEEON_DIRECT_ONLY` nessa janela e inicie de novo. O modo direto não acorda um celular que suspendeu a página.

## Swagger

Execute `dotnet run --project .\src` e abra [Swagger UI](http://localhost:5187/swagger). O [documento OpenAPI](http://localhost:5187/swagger/v1/swagger.json) e a interface ficam disponíveis em `Development`, no modo local (sem `BEEON_ORIGIN`).

Para testar o painel, execute `POST /api/session` com `X-Beeon: panel`. O navegador usa o cookie retornado nas demais chamadas do painel. Para testar `POST /api/v1/messages`, configure `BEEON_SEND_KEY` antes de iniciar a API, informe o valor em **Authorize** e preencha `Idempotency-Key`.

## Enviar a partir da API do Beeon

O endpoint de integração é desativado por padrão. Para um teste de servidor a servidor, pare a execução anterior e rode este bloco. Ele cria uma chave temporária nesta sessão do PowerShell e inicia a aplicação como processo filho. Para manter a mesma chave em outras execuções, guarde-a em um gerenciador de segredos.

```powershell
$env:BEEON_SEND_KEY = [guid]::NewGuid().ToString("N") + [guid]::NewGuid().ToString("N")
$servidor = Start-Process dotnet -ArgumentList "run --project .\src -c Release" -PassThru
```

Quando o servidor estiver pronto, abra a página, clique em **Copiar ID** e use o exemplo na mesma janela do PowerShell. Cole o ID quando solicitado. A chave de envio deve ficar exclusivamente no backend.

```powershell
$dispositivo = Read-Host "Cole o ID do dispositivo"
$cabecalhos = @{
    Authorization = "Bearer $env:BEEON_SEND_KEY"
    "Idempotency-Key" = [guid]::NewGuid().ToString("N")
}
$dados = @{
    deviceId = $dispositivo
    channel = "direct"
    title = "Beeon Manager"
    body = "Há uma nova tarefa na sua lista."
    delaySeconds = 0
} | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri "http://localhost:5187/api/v1/messages" -Headers $cabecalhos -ContentType "application/json; charset=utf-8" -Body ([Text.Encoding]::UTF8.GetBytes($dados))
```

Para um alerta externo, ative as notificações no dispositivo, altere `channel` para `push` e gere uma nova chave de idempotência. Para repetir a mesma tentativa após falha de conexão, preserve o mesmo corpo e a mesma chave. Feche o servidor com Ctrl+C na janela em que ele está rodando.

| Resposta | Significado |
| --- | --- |
| HTTP 202 com `id` | A fila local registrou o pedido ou encontrou a mesma solicitação para esse dispositivo. |
| HTTP 400 ou 401 | Dados inválidos ou chave de integração incorreta. |
| HTTP 403 | Origem não autorizada ou Web Push desativado no servidor. |
| HTTP 404 | Integração desativada ou dispositivo desconhecido. |
| HTTP 409 | Dispositivo sem assinatura ou chave repetida com outro conteúdo. |
| HTTP 429 | O limite local de testes por IP foi atingido. |

O título aceita até 65 caracteres e o corpo até 280. O atraso vai de 0 a 3.600 segundos. A chave de idempotência aceita até 100 caracteres alfanuméricos ASCII, hífen, ponto, sublinhado e dois-pontos. A tela lista os últimos 30 registros deste navegador, inclusive os agendados. **Na central** indica que o aviso foi gravado. **Aceita pelo serviço de push** confirma que o provedor aceitou o pedido. A visualização ou leitura pelo destinatário não é confirmada.

## Teste em celular e no IIS

`localhost` no celular aponta para o próprio celular. Para testar em outro aparelho, hospede a publicação na raiz de uma origem HTTPS separada, em ambiente de teste. Use um certificado válido. Um endereço HTTP da rede local não equivale a localhost. Nenhum domínio ou site foi configurado por este projeto.

```powershell
dotnet publish .\src -c Release -o .\publish
```

Crie um site e um pool de testes exclusivos para a publicação e habilite WebSocket no IIS para o SignalR. Configure as variáveis no ambiente desse processo. Use o Hosting Bundle do .NET 10 no servidor Windows. O painel e a API devem compartilhar a mesma origem. Se o IIS exigir configuração extra para PUT e DELETE, confira se o módulo WebDAV está interceptando essas rotas no site de teste.

| Variável | Uso |
| --- | --- |
| `BEEON_ORIGIN` | Para acesso remoto, a origem HTTPS exata em minúsculas, sem caminho. Por exemplo, `https://push-teste.seudominio.com.br`. Sem a variável, só aceita acesso local na porta 5187. |
| `BEEON_PANEL_KEY` | Código aleatório para autorizar um novo navegador remoto, com 32 caracteres ou mais. É obrigatório quando há origem remota. |
| `BEEON_SEND_KEY` | Chave distinta de integração, com no mínimo 32 caracteres. Deixe ausente se for testar apenas pelo painel. |
| `BEEON_DATA` | Pasta privada persistente e gravável pelo pool, fora da publicação. Por exemplo, `C:\ProgramData\Beeon\PushTeste`. Proteja o diretório com permissões restritas. |
| `BEEON_SUBJECT` | Identificação VAPID de contato. Informe o site real do responsável ou `mailto:` com endereço monitorado. O padrão deste exemplo é `https://beeonmanager.com.br/`. |
| `BEEON_DIRECT_ONLY` | Defina como `1` para bloquear os envios Web Push. |

No iPhone ou iPad com iOS/iPadOS 16.4 ou posterior, adicione o site à **Tela de Início**, abra pelo ícone, entre no painel e toque em **Ativar notificações**. No Android, use um navegador compatível com Web Push. Autorize as notificações também no sistema operacional. A economia de bateria, o modo Foco, a conexão e as permissões podem afetar a exibição.

O consumidor da fila roda junto da aplicação. Use um processo por banco. No IIS, avalie inicialização automática, pré-carregamento e tempo limite de inatividade do pool para evitar pausa nos agendamentos. Em produção, separe o consumidor em um serviço Windows ou adote uma fila com reserva transacional para múltiplas instâncias. Reiniciar no meio de um envio pode causar reenvio. Os identificadores de mensagem ajudam a reduzir duplicação visual.

## Dados e manutenção

- Por padrão, os dados ficam em `%LOCALAPPDATA%\Beeon.Push` no Windows. Proteja e faça backup do banco SQLite e do arquivo `vapid.json` juntos. Não publique esses arquivos, os endereços de inscrição ou os segredos. A chave privada fica no servidor.
- O cookie local distingue perfis de navegador por até 30 dias. O protótipo não tem contas, expiração de registros no servidor nem política automática de retenção. Antes de limpar dados do site ou trocar de aparelho, desative as notificações. Em caso de inscrição antiga, desative e ative de novo.
- O código aceita endereços HTTPS de serviços conhecidos da Google, Mozilla, Apple e Microsoft, sem redirecionamento. Outros destinos são recusados. Em caso de HTTP 404 ou 410 do serviço de push, a inscrição expirada é removida. Erros transitórios têm até três novas tentativas, dentro da janela de dez minutos.
- A fila e as inscrições estão em `src/Store.cs`. A entrega está em `src/DispatchWorker.cs` e `src/WebGateway.cs`. O cliente está em `src/wwwroot/app.js` e `sw.js`. As chaves VAPID, a criptografia de transporte e o SignalR usam implementações de bibliotecas. O cliente JavaScript SignalR 10.0.11 acompanha o projeto com licença MIT, sem CDN.
- O conteúdo dos testes fica no banco local e pode aparecer na tela bloqueada. Para uso real, envie texto genérico e peça autenticação para consultar os detalhes. Desative o painel de testes antes de expor uma API comercial.

## Integração futura ao Beeon Manager

1. Na PWA Blazor existente, incorpore o tratamento de `push` e `notificationclick` ao service worker já registrado, inclusive na versão publicada. Registre o dispositivo na mesma origem da PWA de uso final. Não substitua o worker que já controla o cache do app.
2. Vincule a inscrição a `ClienteId`, `UsuarioId` e instalação no servidor, com base na sessão autenticada e nas permissões. Remova o vínculo no logout e na troca de empresa. O código de painel aqui serve somente para demonstração.
3. No MySQL, grave a intenção de notificar na mesma transação do evento de negócio. Use uma chave estável por evento e dispositivo para evitar duplicação, reserve os trabalhos da fila e mantenha preferências de cada pessoa.
4. Exemplo prático para o estoque. Ao identificar itens a vencer, grave um evento para o responsável. Envie uma mensagem curta. Ao abrir, carregue os detalhes da filial após validar o acesso. Se decidir alternar entre canais automaticamente, acompanhe a presença do dispositivo e defina como tratar a falta de confirmação.

## Verificação

```powershell
dotnet restore .\Beeon.Push.slnx --locked-mode
dotnet build .\Beeon.Push.slnx -c Release --no-restore
dotnet run --project .\tests -c Release --no-build
```

As 19 verificações usam um banco temporário e um transporte HTTP simulado. Não disparam mensagens para terceiros. Para validar o caminho completo, faça o teste de 15 segundos em um navegador com acesso ao seu serviço de push.

### Referências técnicas

- [Web Push no Blazor · Microsoft](https://learn.microsoft.com/pt-br/aspnet/core/blazor/progressive-web-app/push-notifications?view=aspnetcore-10.0)
- [Serviços de push e chaves do servidor · web.dev](https://web.dev/articles/push-notifications-overview)
- [Web Push no iPhone e iPad · WebKit](https://webkit.org/blog/13878/)
- [PushManager e contexto seguro · MDN](https://developer.mozilla.org/en-US/docs/Web/API/PushManager/subscribe)
- [Hospedagem no IIS · Microsoft](https://learn.microsoft.com/pt-br/aspnet/core/host-and-deploy/iis/advanced?view=aspnetcore-10.0)
- [Biblioteca de transporte · Lib.Net.Http.WebPush](https://github.com/tpeczek/Lib.Net.Http.WebPush)
- [Aceitação e entrega · RFC 8030](https://www.rfc-editor.org/rfc/rfc8030.html#section-5)
