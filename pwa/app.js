const byId = (id) => document.getElementById(id);
const input = byId('files');
const search = byId('search');
const list = byId('recordings');
const video = byId('video');
const notice = byId('notice');
const install = byId('install');
const recordings = new Map();
const dateFormat = new Intl.DateTimeFormat('pt-BR', { dateStyle: 'medium', timeStyle: 'short' });
const sizeFormat = new Intl.NumberFormat('pt-BR', { maximumFractionDigits: 1 });
const videoExtension = /\.(mp4|webm|mov|m4v|mkv|avi)$/i;
let selected = null;
let objectUrl = null;
let installPrompt = null;

function describe(file) {
  const size = sizeFormat.format(file.size / 1024 ** 2);
  return file.lastModified ? `${dateFormat.format(file.lastModified)} · ${size} MB` : `${size} MB`;
}

function setNotice(message) {
  notice.textContent = message;
  notice.hidden = !message;
}

function selectRecording(file) {
  selected = file;
  video.pause();
  video.removeAttribute('src');
  video.load();
  if (objectUrl) URL.revokeObjectURL(objectUrl);
  objectUrl = null;
  video.hidden = !file;
  byId('details').hidden = !file;
  byId('no-video').hidden = Boolean(file);
  byId('playback-error').hidden = true;

  if (file) {
    byId('file-name').textContent = file.name;
    byId('file-info').textContent = describe(file);
    video.setAttribute('aria-label', file.name);
    objectUrl = URL.createObjectURL(file);
    video.src = objectUrl;
  }

  for (const card of list.querySelectorAll('button')) {
    card.setAttribute('aria-pressed', String(card.file === selected));
  }
}

function renderLibrary() {
  const query = search.value.trim().toLocaleLowerCase('pt-BR');
  const matches = [...recordings.values()]
    .filter((file) => file.name.toLocaleLowerCase('pt-BR').includes(query))
    .sort((first, second) => second.lastModified - first.lastModified || first.name.localeCompare(second.name, 'pt-BR'));
  const hasRecordings = recordings.size > 0;

  list.replaceChildren();
  for (const file of matches) {
    const item = document.createElement('li');
    const button = document.createElement('button');
    const name = document.createElement('strong');
    const info = document.createElement('span');
    button.type = 'button';
    button.file = file;
    button.setAttribute('aria-pressed', String(file === selected));
    button.addEventListener('click', () => {
      selectRecording(file);
      if (window.matchMedia('(max-width: 680px)').matches) {
        byId('player-title').focus({ preventScroll: true });
        byId('player-title').scrollIntoView({ block: 'start' });
      }
    });
    name.textContent = file.name;
    info.textContent = describe(file);
    button.append(name, info);
    item.append(button);
    list.append(item);
  }

  byId('count').textContent = hasRecordings ? `${matches.length} de ${recordings.size}` : '';
  byId('filter').hidden = !hasRecordings;
  byId('clear').hidden = !hasRecordings;
  byId('empty').hidden = hasRecordings;
  byId('no-results').hidden = !hasRecordings || matches.length > 0;
}

byId('choose').addEventListener('click', () => input.click());
input.addEventListener('change', () => {
  let unsupported = 0;
  let duplicates = 0;
  for (const file of input.files) {
    if (!file.size || (!file.type.startsWith('video/') && !videoExtension.test(file.name))) {
      unsupported++;
      continue;
    }

    const key = JSON.stringify([file.name, file.size, file.lastModified]);
    if (recordings.has(key)) {
      duplicates++;
      continue;
    }

    recordings.set(key, file);
  }

  input.value = '';
  const messages = [];
  if (unsupported) messages.push(`Arquivos vazios ou não reconhecidos como vídeo: ${unsupported}.`);
  if (duplicates) messages.push(`Arquivos já adicionados: ${duplicates}.`);
  setNotice(messages.join(' '));
  renderLibrary();
});

search.addEventListener('input', renderLibrary);
byId('clear').addEventListener('click', () => {
  recordings.clear();
  search.value = '';
  setNotice('');
  selectRecording(null);
  renderLibrary();
  byId('choose').focus();
});

video.addEventListener('error', () => {
  if (selected && video.error) byId('playback-error').hidden = false;
});

window.addEventListener('beforeinstallprompt', (event) => {
  event.preventDefault();
  installPrompt = event;
  install.hidden = false;
});

window.addEventListener('appinstalled', () => {
  installPrompt = null;
  install.hidden = true;
});

install.addEventListener('click', async () => {
  if (!installPrompt) return;
  const prompt = installPrompt;
  installPrompt = null;
  install.hidden = true;
  try {
    await prompt.prompt();
  } catch {
    setNotice('A instalação não pôde ser aberta. Consulte o menu do navegador.');
  }
});

if ('serviceWorker' in navigator) {
  navigator.serviceWorker.register('./sw.js').catch(() => {
    setNotice('O modo offline está indisponível nesta sessão.');
  });
}
