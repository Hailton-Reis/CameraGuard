import { googleClientId, previewMode } from './config.js';
import { authorize, listRecordings, loadGoogle, prepareDailyRecording } from './drive.js';
import { cameraTime, historicalIntervals, dayBounds, formatDay, formatMonth, formatPosition, formatTime, recording, recordingsOnDay } from './catalog.js';

const byId = (id) => document.getElementById(id);
const connect = byId('connect');
const previewConnect = byId('preview-connect');
const syncButton = byId('sync-button');
const syncLabel = byId('sync-label');
const shortClock = new Intl.DateTimeFormat('pt-BR', { hour: '2-digit', minute: '2-digit' });
const video = byId('video');
const calendar = byId('calendar');
const timeline = byId('timeline');
const playhead = document.createElement('span');
playhead.className = 'playhead';
playhead.setAttribute('aria-hidden', 'true');

let oauth;
let session;
let needsReconnect = false;
let resumeAfterReconnect;
let expiryTimer;
let syncTimer;
let request;
let recordings = [];
let day = new Date();
let month = new Date(day.getFullYear(), day.getMonth(), 1);
let selected;
let initialPosition;
let historicalRequest;
let historicalMedia;
let hls;
let installPrompt;
let demoActive = false;
let firstDriveSync = true;
let libraryMode = 'day';

function setNotice(message = '') {
  const notice = byId('notice');
  notice.textContent = message;
  notice.hidden = !message;
}

function clearPlayer() {
  historicalRequest?.abort();
  historicalRequest = undefined;
  historicalMedia = undefined;
  hls?.destroy();
  hls = undefined;
  selected = undefined;
  initialPosition = undefined;
  video.pause();
  video.removeAttribute('src');
  video.load();
  video.hidden = true;
  byId('review-controls').hidden = true;
  byId('no-video').hidden = false;
  byId('details').hidden = true;
  byId('position').textContent = '';
  playhead.hidden = true;
}

function expireSession() {
  if (!session) return;
  resumeAfterReconnect = selected ? { id: selected.id, offset: video.currentTime, day } : undefined;
  session = undefined;
  needsReconnect = true;
  request?.abort();
  request = undefined;
  clearTimeout(expiryTimer);
  clearInterval(syncTimer);
  clearPlayer();
  renderDay();
  setSyncBusy(false);
  byId('sync-time').textContent = 'Acesso ao Drive expirado';
  setNotice('Reconecte o Google para continuar da mesma posição.');
}

function endSession(message) {
  needsReconnect = false;
  resumeAfterReconnect = undefined;
  request?.abort();
  clearTimeout(expiryTimer);
  clearInterval(syncTimer);
  request = undefined;
  session = undefined;
  byId('sync').hidden = true;
  byId('sync-time').textContent = '';
  setSyncBusy(false);
  recordings = [];
  clearPlayer();
  calendar.replaceChildren();
  timeline.replaceChildren();
  byId('recordings').replaceChildren();
  byId('sign-out').hidden = true;
  showWelcome();
  setGoogleBusy(false);
  if (message) setNotice(message);
}

function renderCalendar() {
  byId('month').textContent = formatMonth(month);
  calendar.replaceChildren();
  for (let index = 0; index < month.getDay(); index++) calendar.append(document.createElement('span'));

  const year = month.getFullYear();
  const number = month.getMonth();
  const days = new Date(year, number + 1, 0).getDate();
  for (let index = 1; index <= days; index++) {
    const date = new Date(year, number, index);
    const button = document.createElement('button');
    const count = recordingsOnDay(recordings, date).length;
    button.type = 'button';
    button.textContent = String(index);
    button.setAttribute('aria-label', `${formatDay(date)} · ${count} ${count === 1 ? 'vídeo' : 'vídeos'}`);
    button.setAttribute('aria-pressed', String(dayBounds(date)[0] === dayBounds(day)[0]));
    button.classList.toggle('has-recordings', count > 0);
    button.addEventListener('click', () => {
      day = date;
      libraryMode = recordingsOnDay(recordings, day).length ? 'day' : 'recent';
      clearPlayer();
      setNotice();
      for (const item of calendar.querySelectorAll('button')) {
        item.setAttribute('aria-pressed', String(item === button));
      }
      renderDay();
    });
    calendar.append(button);
  }
}

function updatePosition() {
  if (!selected) return;
  const actualTime = selected.historical
    ? cameraTime(historicalMedia?.intervals ?? [], video.currentTime)
    : selected.captured ? selected.start + video.currentTime * 1000 : NaN;
  byId('position').textContent = Number.isFinite(actualTime)
    ? formatTime(actualTime) : formatPosition(video.currentTime);
  const [start, end] = dayBounds(day);
  playhead.hidden = !Number.isFinite(actualTime) || actualTime < start || actualTime >= end;
  if (!playhead.hidden) playhead.style.left = `${100 * (actualTime - start) / (end - start)}%`;
}

async function openHistorical(file) {
  const controller = new AbortController();
  historicalRequest = controller;
  setNotice('Carregando a gravação do Drive…');
  try {
    const data = await prepareDailyRecording(file, session.token, controller.signal);
    if (controller.signal.aborted) return;
    historicalMedia = { ...data, intervals: historicalIntervals(data.manifest) };
    selected.duration = data.duration;
    if (data.duration > 0) {
      byId('file-info').textContent = `Gravação histórica · ${formatPosition(data.duration)}`;
      renderDay();
      updatePosition();
    }
    const source = `./private-hls/${file.id}.m3u8`;
    if (window.Hls?.isSupported()) {
      hls = new window.Hls({ maxBufferLength: 20, maxMaxBufferLength: 30, backBufferLength: 20 });
      hls.on(window.Hls.Events.ERROR, (_, error) => {
        if (error.fatal && selected?.id === file.id) setNotice('Não foi possível reproduzir os fragmentos desta gravação.');
      });
      hls.loadSource(source);
      hls.attachMedia(video);
    } else if (video.canPlayType('application/vnd.apple.mpegurl')) {
      video.src = source;
    } else {
      throw new Error('Este navegador não oferece suporte à reprodução das gravações históricas.');
    }
    setNotice();
  } catch (error) {
    if (controller.signal.aborted) return;
    if (error.status === 401) expireSession();
    else {
      clearPlayer();
      renderDay();
      setNotice(error.message);
    }
  }
}

function selectVideo(file, offset) {
  if (needsReconnect) {
    resumeAfterReconnect = { id: file.id, offset, day };
    void connectGoogle();
    return;
  }
  if (!demoActive && !navigator.serviceWorker.controller) {
    setNotice('O player ainda está inicializando. Tente selecionar o vídeo novamente.');
    return;
  }

  setNotice();
  if (selected !== file) {
    clearPlayer();
    selected = file;
    initialPosition = offset;
    video.setAttribute('aria-label', displayName(file));
    if (demoActive) video.poster = './demo-poster.jpg';
    else video.removeAttribute('poster');
    if (file.historical) void openHistorical(file);
    else video.src = demoActive ? './demo.mp4' : `./private-media/${encodeURIComponent(file.id)}`;
    video.hidden = false;
    byId('review-controls').hidden = false;
    video.playbackRate = Number(byId('play-speed').value);
    byId('no-video').hidden = true;
    byId('details').hidden = false;
    byId('file-name').textContent = displayName(file);
    byId('file-info').textContent = file.historical ? 'Gravação histórica · HLS' : file.captured
      ? `Gravado às ${formatTime(file.start)}`
      : `Enviado ao Drive às ${formatTime(file.start)}`;
    byId('drive-link').hidden = demoActive;
    byId('drive-link').href = `https://drive.google.com/file/d/${encodeURIComponent(file.id)}/view`;
    updatePosition();
    renderDay();
  } else if (video.readyState >= HTMLMediaElement.HAVE_METADATA) {
    video.currentTime = Math.min(offset, video.duration);
  } else {
    initialPosition = offset;
  }
}

function renderDay() {
  const files = recordingsOnDay(recordings, day);
  const intervals = files.flatMap((file) => {
    if (file.historical) {
      return selected?.id === file.id
        ? (historicalMedia?.intervals ?? []).map((interval) => ({ ...interval, file }))
        : [];
    }
    return file.captured && file.duration > 0
      ? [{ file, start: file.start, end: file.start + file.duration * 1000, offset: 0, duration: file.duration }]
      : [];
  });
  const [start, end] = dayBounds(day);
  const length = end - start;
  timeline.replaceChildren();
  byId('day-label').textContent = formatDay(day);
  byId('date-note').hidden = files.filter((file) => !file.historical).every((file) => file.captured);

  const visible = intervals.filter((interval) => interval.start < end && interval.end > start);
  byId('seek-time').disabled = !visible.length;
  byId('seek-button').disabled = !visible.length;
  byId('coverage-note').textContent = visible.length
    ? 'Em destaque, os horários gravados. Espaços vazios indicam lacunas.'
    : files.some((file) => file.historical)
      ? 'Abra a gravação diária na Biblioteca para ver os horários.'
      : 'Nenhum trecho com horário de captura disponível neste dia.';
  function seek(interval, timestamp) {
    selectVideo(interval.file, interval.offset + Math.min(interval.duration - 0.001,
      Math.max(0, (timestamp - interval.start) / 1000)));
  }
  byId('seek-form').onsubmit = (event) => {
    event.preventDefault();
    const [hour, minute, second = 0] = byId('seek-time').value.split(':').map(Number);
    const timestamp = new Date(day.getFullYear(), day.getMonth(), day.getDate(), hour, minute, second).getTime();
    const interval = visible.find((item) => timestamp >= item.start && timestamp < item.end);
    if (interval) seek(interval, timestamp);
    else setNotice('Não há gravação nesse horário.');
  };
  for (const interval of visible) {
    const first = Math.max(start, interval.start);
    const last = Math.min(end, interval.end);
    const range = `${formatTime(first)}–${formatTime(last)}`;
    const band = document.createElement('button');
    band.type = 'button';
    band.className = 'segment';
    band.style.left = `${100 * (first - start) / length}%`;
    band.style.width = `${100 * (last - first) / length}%`;
    band.title = range;
    band.setAttribute('aria-label', `Gravação das ${range}`);
    band.addEventListener('click', (event) => {
      const bounds = timeline.getBoundingClientRect();
      const timestamp = start + length * (event.clientX - bounds.left) / bounds.width;
      seek(interval, event.detail > 0 ? Math.max(first, Math.min(last, timestamp)) : first);
    });
    timeline.append(band);
  }
  timeline.append(playhead);
  renderLibrary();
}

function displayName(file) {
  if (file.historical) return `Gravação diária · ${new Intl.DateTimeFormat('pt-BR', { day: 'numeric', month: 'short' }).format(file.start)}`;
  return /^CameraGuard_[a-f0-9]{32}(?:[a-f0-9]{32})?\.mp4$/i.test(file.name)
    ? `Gravação · ${new Intl.DateTimeFormat('pt-BR', { day: 'numeric', month: 'short' }).format(file.start)}`
    : file.name;
}

function renderLibrary() {
  const recent = libraryMode === 'recent';
  const files = recent ? recordings.slice(-20).reverse() : recordingsOnDay(recordings, day);
  const list = byId('recordings');
  list.replaceChildren();
  byId('filter-day').setAttribute('aria-pressed', String(!recent));
  byId('filter-recent').setAttribute('aria-pressed', String(recent));
  byId('empty').hidden = files.length > 0;
  byId('empty').textContent = recent ? 'Nenhuma gravação disponível.' : 'Nenhum vídeo neste dia.';
  byId('video-count').textContent = files.length ? String(files.length) : '';

  for (const file of files) {
    const row = document.createElement('li');
    const button = document.createElement('button');
    const icon = document.createElement('span');
    icon.className = 'recording-icon';
    icon.setAttribute('aria-hidden', 'true');
    icon.innerHTML = '<svg viewBox="0 0 24 24"><rect x="3" y="5" width="18" height="14" rx="3"/><path d="m10 9 5 3-5 3z"/></svg>';
    const label = document.createElement('span');
    const name = document.createElement('strong');
    const details = document.createElement('span');
    button.type = 'button';
    button.setAttribute('aria-pressed', String(selected === file));
    name.textContent = displayName(file);
    const time = formatTime(file.start);
    const date = recent ? `${new Intl.DateTimeFormat('pt-BR', { day: 'numeric', month: 'short' }).format(file.start)} · ` : '';
    details.textContent = file.historical ? 'Acervo histórico · HLS' : `${date}${file.captured ? 'Gravado' : 'Enviado'} às ${time}${file.duration ? ` · ${formatPosition(file.duration)}` : ''}`;
    details.className = 'recording-info';
    label.append(name, details);
    button.append(icon, label);
    button.addEventListener('click', () => {
      if (recent) {
        day = new Date(file.start);
        month = new Date(day.getFullYear(), day.getMonth(), 1);
        renderCalendar();
      }
      selectVideo(file, Math.max(0, (dayBounds(day)[0] - file.start) / 1000));
      const title = byId('player-title');
      title.focus({ preventScroll: true });
      title.scrollIntoView({ block: 'nearest' });
    });
    row.append(button);
    list.append(row);
  }
}

for (const mode of ['day', 'recent']) {
  byId(`filter-${mode}`).addEventListener('click', () => {
    libraryMode = mode;
    renderLibrary();
  });
}

function showLibrary(files, jumpToLatest = true) {
  recordings = files.sort((first, second) => first.start - second.start);
  if (jumpToLatest) {
    day = new Date(recordings.at(-1)?.start ?? Date.now());
    month = new Date(day.getFullYear(), day.getMonth(), 1);
  }

  if (selected) {
    const updated = recordings.find((file) => file.id === selected.id);
    if (updated) {
      updated.duration ||= selected.duration;
      selected = updated;
    } else {
      clearPlayer();
    }
  }

  byId('login').hidden = true;
  byId('page-heading').hidden = false;
  byId('workspace').hidden = false;
  renderCalendar();
  renderDay();
}

function setSyncBusy(busy) {
  syncButton.disabled = busy;
  syncButton.setAttribute('aria-busy', String(busy));
  syncLabel.textContent = busy ? 'Atualizando…' : needsReconnect ? 'Reconectar Google' : 'Atualizar do Drive';
}

async function syncLibrary({ background = false } = {}) {
  if (!session || request) return;
  const currentSession = session;
  const currentRequest = new AbortController();
  request = currentRequest;
  setSyncBusy(true);
  try {
    const files = await listRecordings(currentSession.token, currentRequest.signal);
    if (session !== currentSession) return;

    const incoming = files.map(recording).filter(Boolean);
    const showLatest = firstDriveSync || (recordings.length === 0 && incoming.length > 0);
    firstDriveSync = false;
    if (showLatest) libraryMode = 'day';
    showLibrary(incoming, showLatest);
    const resume = resumeAfterReconnect;
    resumeAfterReconnect = undefined;
    const previous = resume && recordings.find((file) => file.id === resume.id);
    if (previous) {
      day = resume.day;
      month = new Date(day.getFullYear(), day.getMonth(), 1);
      renderCalendar();
      renderDay();
      selectVideo(previous, resume.offset);
    } else if (showLatest && recordings.length && !recordings.at(-1).historical) {
      selectVideo(recordings.at(-1), 0);
    }
    byId('sync-time').textContent = `Atualizado às ${shortClock.format(new Date())}`;
    const label = incoming.length === 1 ? '1 vídeo' : `${incoming.length} vídeos`;
    byId('library-label').textContent = `Google Drive · ${label}`;
    if (!incoming.length) {
      setNotice('Nenhuma gravação do CameraGuard foi encontrada no Drive desta conta.');
    } else if (!background && !previous) {
      setNotice();
    }
  } catch (error) {
    if (session !== currentSession || error.name === 'AbortError') return;
    if (error.status === 401) {
      expireSession();
      return;
    }
    byId('sync-time').textContent = 'Falha ao atualizar';
    if (!background) setNotice(error.message);
  } finally {
    if (request === currentRequest) {
      request = undefined;
      setSyncBusy(false);
    }
  }
}

function showWelcome() {
  demoActive = false;
  previewConnect.hidden = true;
  byId('workspace').hidden = true;
  byId('page-heading').hidden = true;
  byId('login').hidden = false;

  byId('open-demo').hidden = !previewMode;
  const poster = byId('login-poster');
  poster.hidden = !previewMode;
  if (previewMode) poster.src = './demo-poster.jpg';
}

function showPreview() {
  demoActive = true;
  libraryMode = 'day';
  previewConnect.hidden = false;
  byId('library-label').textContent = 'Demonstração · gravações fictícias';
  const today = new Date();
  const sample = (daysAgo, hour, minute, name) => ({
    id: `demo-${daysAgo}-${hour}`, name, captured: true, duration: 8,
    start: new Date(today.getFullYear(), today.getMonth(), today.getDate() - daysAgo, hour, minute).getTime(),
  });

  showLibrary([
    sample(2, 7, 40, 'Entrada · início da manhã'),
    sample(1, 8, 15, 'Entrada · manhã'),
    sample(1, 12, 30, 'Garagem · meio-dia'),
    sample(1, 17, 55, 'Corredor · fim da tarde'),
  ]);
  setNotice();
  const first = recordingsOnDay(recordings, day)[0];
  if (first) selectVideo(first, 0);
}

function setGoogleBusy(busy) {
  for (const button of [connect, previewConnect]) {
    button.disabled = busy || !oauth;
    button.setAttribute('aria-busy', String(busy));
    button.querySelector('span').textContent = busy ? 'Aguardando Google…' : 'Continuar com Google';
  }
}

async function connectGoogle() {
  if (!oauth || syncButton.disabled) return;
  if (needsReconnect) setSyncBusy(true);
  setGoogleBusy(true);
  setNotice();
  try {
    const authorized = await authorize(oauth, googleClientId);
    if (!Number.isFinite(authorized.expires) || authorized.expires <= Date.now()) {
      throw new Error('O Google retornou uma sessão inválida. Tente conectar novamente.');
    }

    clearPlayer();
    demoActive = false;
    firstDriveSync = true;
    libraryMode = 'day';
    session = authorized;
    needsReconnect = false;
    previewConnect.hidden = true;
    byId('sign-out').hidden = false;
    byId('sync').hidden = false;
    byId('library-label').textContent = 'Google Drive';
    expiryTimer = setTimeout(expireSession, session.expires - Date.now());
    syncTimer = setInterval(() => {
      if (document.visibilityState === 'visible') syncLibrary({ background: true });
    }, 60000);
    showLibrary([]);
    setNotice('Buscando gravações no Google Drive…');
    await syncLibrary();
  } catch (error) {
    if (error.name !== 'AbortError') setNotice(error.message);
  } finally {
    setGoogleBusy(false);
    setSyncBusy(false);
  }
}

connect.addEventListener('click', connectGoogle);
previewConnect.addEventListener('click', connectGoogle);
byId('open-demo').addEventListener('click', showPreview);
syncButton.addEventListener('click', () => needsReconnect ? connectGoogle() : syncLibrary());
byId('sign-out').addEventListener('click', () => endSession('Você saiu do Google.'));
for (const [id, increment] of [['previous-month', -1], ['next-month', 1]]) {
  byId(id).addEventListener('click', () => {
    month = new Date(month.getFullYear(), month.getMonth() + increment, 1);
    renderCalendar();
  });
}

for (const [id, delta] of [['step-back', -10], ['step-forward', 10]]) {
  byId(id).addEventListener('click', () => {
    if (Number.isFinite(video.duration)) video.currentTime = Math.max(0, Math.min(video.duration, video.currentTime + delta));
  });
}
byId('play-toggle').addEventListener('click', async () => {
  if (!video.paused) video.pause();
  else {
    try { await video.play(); }
    catch (error) {
      if (error.name !== 'AbortError') setNotice('Aguarde a gravação carregar para reproduzir.');
    }
  }
});
byId('play-speed').addEventListener('change', () => {
  video.playbackRate = Number(byId('play-speed').value);
});
for (const event of ['play', 'pause', 'ended']) {
  video.addEventListener(event, () => {
    byId('play-toggle').textContent = video.paused || video.ended ? 'Reproduzir' : 'Pausar';
  });
}

video.addEventListener('loadedmetadata', () => {
  if (!selected) return;
  if (Number.isFinite(video.duration) && video.duration > 0) selected.duration = video.duration;
  if (initialPosition && Number.isFinite(video.duration)) video.currentTime = Math.min(initialPosition, video.duration);
  initialPosition = undefined;
  updatePosition();
  renderDay();
});
video.addEventListener('timeupdate', updatePosition);
video.addEventListener('seeked', updatePosition);
video.addEventListener('error', () => {
  if (selected && video.error) {
    setNotice(demoActive ? 'Não foi possível reproduzir o vídeo de demonstração.' :
      'Não foi possível reproduzir este vídeo. Você pode abrir o arquivo no Google Drive.');
  }
});

const install = byId('install');
window.addEventListener('beforeinstallprompt', (event) => {
  event.preventDefault();
  installPrompt = event;
  install.hidden = false;
});
window.addEventListener('appinstalled', () => {
  installPrompt = undefined;
  install.hidden = true;
});
install.addEventListener('click', async () => {
  if (!installPrompt) return;
  const prompt = installPrompt;
  installPrompt = undefined;
  install.hidden = true;
  try { await prompt.prompt(); }
  catch { setNotice('Use o menu do navegador para instalar o CameraGuard.'); }
});

async function start() {
  showWelcome();
  if (!('serviceWorker' in navigator)) {
    if (previewMode) return;
    setNotice('Abra o CameraGuard em um navegador com suporte à PWA.');
    return;
  }

  navigator.serviceWorker.addEventListener('message', (event) => {
    if (event.source !== navigator.serviceWorker.controller) return;
    if (event.data?.type === 'media-auth' && event.ports[0]) {
      const active = session && session.expires > Date.now() &&
        !selected?.historical && selected?.id === event.data.id;
      event.ports[0].postMessage(active ? session.token : null);
    }
    if (event.data?.type === 'hls-manifest' && event.ports[0]) {
      const active = session && session.expires > Date.now() && selected?.historical && selected.id === event.data.id;
      event.ports[0].postMessage(active ? historicalMedia?.manifest ?? null : null);
    }
    if (event.data?.type === 'hls-segment' && event.ports[0]) {
      const current = session;
      const media = historicalMedia;
      const [port] = event.ports;
      if (!current || current.expires <= Date.now() || !media || selected?.id !== event.data.id) {
        port.postMessage(null);
        return;
      }
      media.resolve(event.data.index).then((id) => {
        port.postMessage(id && session === current && historicalMedia === media ? { id, token: current.token } : null);
      }, (error) => {
        port.postMessage(null);
        if (error.status === 401 && session === current) expireSession();
      });
    }
    if (event.data?.type === 'media-expired' && selected?.id === event.data.id) expireSession();
  });

  try {
    const registration = await navigator.serviceWorker.register('./sw.js', { updateViaCache: 'none' });
    if (previewMode) {
      setInterval(() => {
        if (document.visibilityState === 'visible') registration.update().catch(() => {});
      }, 30000);
    }
    if (!googleClientId) {
      if (!previewMode) setNotice('O login Google aguarda a configuração do cliente OAuth Web.');
      return;
    }
    oauth = await loadGoogle();
    setGoogleBusy(false);
  } catch (error) {
    setNotice(error.message || 'Não foi possível inicializar o CameraGuard.');
  }
}

start();
