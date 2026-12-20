'use strict';
const $ = id => document.getElementById(id);
let session, worker, live, subscription, toastTimeout;
const statusLabels = {
  accepted: 'Aceita pelo serviço de push', stored: 'Na central',
  expired: 'Assinatura expirada', invalid: 'Assinatura inválida',
  cancelled: 'Cancelada', stale: 'Prazo encerrado', failed: 'Falha no envio'
};

async function api(path, method = 'GET', data, extra = {}) {
  const response = await fetch('/api/' + path, {
    method, credentials: 'same-origin', cache: 'no-store',
    headers: { 'X-Beeon': 'panel', 'Content-Type': 'application/json', ...extra },
    body: data === undefined ? undefined : JSON.stringify(data)
  });
  if (response.status === 204) return;
  const json = await response.json().catch(() => null);
  if (!response.ok) {
    const error = new Error(json?.error || (response.status === 429
      ? 'Muitos testes. Aguarde um minuto.' : 'Falha de conexão. Recarregue a página.'));
    error.status = response.status;
    throw error;
  }
  return json;
}
function feedback(text) {
  $('feedback').textContent = text;
  $('feedback').hidden = !text;
}
function node(tag, text, cls) {
  const el = document.createElement(tag);
  if (text) el.textContent = text;
  if (cls) el.className = cls;
  return el;
}
let revision = 0;
async function historyList() {
  const query = ++revision;
  const items = await api('history');
  if (query !== revision) return;
  $('empty').hidden = items.length !== 0;
  $('list').replaceChildren(...items.map(n => {
    const item = node('li');
    const meta = node('div', '', 'meta');
    const time = new Date(n.due * 1000).toLocaleString('pt-BR', {
      day:'2-digit', month:'2-digit', hour:'2-digit', minute:'2-digit', second:'2-digit'
    });
    meta.append(node('span', n.channel === 'direct' ? 'SignalR' : 'Web Push'), node('time', time));
    let state = statusLabels[n.state] || (n.attempts ? 'Nova tentativa pendente' : 'Agendada');
    if (n.code) state += ' · HTTP ' + n.code;
    item.append(meta, node('h3', n.title), node('p', n.body), node('span', state, 'state ' + n.state));
    return item;
  }));
  if (items.some(n => n.state === 'expired') && session.subscribed) {
    const fresh = await api('session','POST');
    if (!fresh.subscribed) { session.subscribed = false; drawPush(); }
  }
}
function showToast(n) {
  clearTimeout(toastTimeout);
  $('toast').firstElementChild.textContent = n.title;
  $('toast').lastElementChild.textContent = n.body;
  $('toast').hidden = false;
  toastTimeout = setTimeout(() => $('toast').hidden = true, 4500);
}
function setOnline(on) {
  $('network').className = 'network' + (on ? ' on' : '');
  $('network').textContent = on ? 'Conectado' : 'Reconectando';
  $('direct').disabled = !on;
}
function connect() {
  live = new signalR.HubConnectionBuilder().withUrl('/live')
    .withAutomaticReconnect([0, 1500, 3000, 6000]).build();
  live.on('changed', n => {
    if (n.channel === 'direct' && n.state === 'stored') showToast(n);
    if (n.state === 'accepted') feedback('O serviço de push aceitou o envio. Confira as notificações do dispositivo.');
    if (['expired','invalid','stale','failed'].includes(n.state))
      feedback('O Web Push não foi enviado. Confira o histórico e tente ativar de novo.');
    refresh();
  });
  live.onreconnecting(() => setOnline(false));
  live.onreconnected(() => { setOnline(true); refresh(); });
  live.onclose(() => { setOnline(false); setTimeout(start, 5000); });
  async function start() {
    try { await live.start(); setOnline(true); refresh(); }
    catch { setOnline(false); setTimeout(start, 5000); }
  }
  start();
}
function decodeKey(s) {
  const b64 = s.replace(/-/g, '+').replace(/_/g, '/');
  return Uint8Array.from(atob(b64.padEnd(Math.ceil(b64.length/4) * 4, '=')), c => c.charCodeAt(0));
}
function drawPush() {
  if (!session.pushEnabled) {
    $('subState').textContent = 'Desligado no servidor';
    $('hint').textContent = 'Modo direto ativo. Os avisos ficam na central e chegam enquanto o app está conectado.';
    $('enable').hidden = $('push').hidden = $('disable').hidden = true;
    return;
  }
  const supported = !!worker && 'PushManager' in window && 'Notification' in window;
  const denied = supported && Notification.permission === 'denied';
  const active = supported && !!subscription && session.subscribed && !denied;
  $('enable').hidden = !!active || !supported || denied;
  $('enable').disabled = !supported;
  $('push').hidden = !active;
  $('disable').hidden = !(session.subscribed || subscription);
  $('subState').textContent = active ? 'Ativo' : denied ? 'Bloqueado' : supported ? 'Inativo' : 'Indisponível';
  $('hint').textContent = !supported
    ? 'Use HTTPS ou localhost em um navegador compatível. No iPhone, adicione à Tela de Início e abra pelo ícone.'
    : denied ? 'Permita as notificações nas configurações deste site e recarregue a página.'
    : active ? 'Agende o aviso, feche a página e aguarde a notificação do sistema.'
    : 'Ative os avisos deste navegador. Depois, faça um teste com a página fechada.';
}
async function setupPush() {
  if (!session.pushEnabled) { drawPush(); return; }
  if ('serviceWorker' in navigator && window.isSecureContext) {
    try {
      await navigator.serviceWorker.register('/sw.js');
      worker = await navigator.serviceWorker.ready;
      if (worker.pushManager) subscription = await worker.pushManager.getSubscription();
    } catch { feedback('Não foi possível iniciar o Web Push. O teste com a página aberta continua disponível.'); }
  }
  drawPush();
}
function refresh() { historyList().catch(e => feedback(e.message)); }
function action(id, fn) {
  $(id).onclick = async () => {
    $(id).disabled = true;
    feedback('');
    try { await fn(); }
    catch (e) {
      if (e.name === 'NotAllowedError') feedback('Permissão recusada. Libere as notificações nas configurações do site.');
      else feedback(e.status ? e.message : 'Não foi possível concluir. Confira a conexão e a permissão do navegador.');
    }
    finally {
      $(id).disabled = id === 'direct' && live?.state !== 'Connected';
      drawPush();
    }
  };
}
action('direct', async () => { await api('test/direct', 'POST'); await historyList(); });
action('enable', async () => {
  // Chamada imediata no gesto do usuário, antes de qualquer requisição HTTP.
  subscription = subscription || await worker.pushManager.subscribe({
    userVisibleOnly: true, applicationServerKey: decodeKey(session.publicKey)
  });
  await api('subscription', 'PUT', subscription.toJSON());
  session.subscribed = true;
  feedback('Notificações ativadas neste navegador.');
});
action('push', async () => {
  await api('test/push', 'POST');
  feedback('Teste agendado. Feche a página agora e mantenha o servidor ligado.');
  await historyList();
});
action('disable', async () => {
  await api('subscription', 'DELETE');
  session.subscribed = false;
  if (subscription) await subscription.unsubscribe();
  subscription = null;
  feedback('Notificações desativadas. Os envios pendentes foram cancelados.');
  await historyList();
});
action('copy', async () => {
  try { await navigator.clipboard.writeText(session.deviceId); $('copy').lastElementChild.textContent = 'ID copiado';
    setTimeout(() => $('copy').lastElementChild.textContent = 'Copiar ID', 2200); }
  catch { feedback('ID do dispositivo ' + session.deviceId); }
});
$('refresh').onclick = refresh;
async function boot(pass) {
  try {
    session = await api('session','POST',undefined, pass ? { 'X-Panel-Key': pass } : {});
    $('login').hidden = true;
    $('pass').value = '';
    $('view').hidden = false;
    connect();
    await setupPush();
    await historyList();
    navigator.serviceWorker?.addEventListener('message', refresh);
    document.addEventListener('visibilitychange', () => { if (!document.hidden) refresh(); });
  } catch (e) {
    if (e.status === 401) {
      $('login').hidden = false;
      $('network').textContent = 'Aguardando acesso';
      if (pass) $('pairError').textContent = 'Código inválido.';
    } else $('fatal').textContent = e.message;
  }
}
$('pair').onsubmit = e => { e.preventDefault(); boot($('pass').value); };
boot();
