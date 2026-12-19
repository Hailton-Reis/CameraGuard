const endpoint = 'https://www.googleapis.com/drive/v3/files';
const scope = 'https://www.googleapis.com/auth/drive.readonly';

export function loadGoogle() {
  return new Promise((resolve, reject) => {
    const script = document.createElement('script');
    script.src = 'https://accounts.google.com/gsi/client';
    script.async = true;
    script.onload = () => resolve(window.google.accounts.oauth2);
    script.onerror = () => reject(new Error('Não foi possível carregar o login do Google.'));
    document.head.append(script);
  });
}

export function authorize(oauth, clientId) {
  return new Promise((resolve, reject) => {
    const client = oauth.initTokenClient({
      client_id: clientId,
      scope,
      include_granted_scopes: false,
      callback: (result) => {
        if (result.error || !result.access_token || !oauth.hasGrantedAllScopes(result, scope)) {
          reject(new Error('Autorize a leitura do Google Drive para localizar as gravações enviadas pelo Windows.'));
          return;
        }
        resolve({ token: result.access_token, expires: Date.now() + Number(result.expires_in) * 1000 });
      },
      error_callback: () => reject(new Error('A janela de login foi fechada ou bloqueada.')),
    });
    client.requestAccessToken({ prompt: 'select_account' });
  });
}

async function listFiles(token, signal, query, fields) {
  const parameters = new URLSearchParams({ q: query, fields: `nextPageToken,files(${fields})`, pageSize: '100' });
  const files = [];
  const seenPages = new Set();

  do {
    const response = await fetch(`${endpoint}?${parameters}`, {
      headers: { Authorization: `Bearer ${token}` }, cache: 'no-store', signal,
    });
    if (!response.ok) {
      const error = new Error(response.status === 401
        ? 'A sessão Google expirou. Conecte novamente.'
        : 'Não foi possível consultar as gravações do Drive.');
      error.status = response.status;
      throw error;
    }

    const page = await response.json();
    files.push(...(page.files ?? []));
    if (!page.nextPageToken) return files;
    if (seenPages.has(page.nextPageToken)) throw new Error('O Drive repetiu uma página de resultados.');
    seenPages.add(page.nextPageToken);
    parameters.set('pageToken', page.nextPageToken);
  } while (true);
}

export function isCameraGuardExport(file) {
  return Boolean(file.appProperties?.captureId) ||
    /^CameraGuard_[a-f0-9]{32}(?:[a-f0-9]{32})?\.mp4$/i.test(file.name ?? '');
}

export async function listRecordings(token, signal) {
  const videoQuery = "trashed = false and mimeType = 'video/mp4'";
  const videoFields = 'id,name,createdTime,appProperties,videoMediaMetadata(durationMillis)';
  const [exports, folders, manifests] = await Promise.all([
    listFiles(token, signal, `${videoQuery} and name contains 'CameraGuard_'`, videoFields),
    listFiles(token, signal, "trashed = false and mimeType = 'application/vnd.google-apps.folder' and name = 'CameraGuard - Capturas API'", 'id'),
    listFiles(token, signal, "trashed = false and name contains 'ASSISTIR_DIA_'", 'id,name,parents'),
  ]);

  const files = new Map(exports.filter(isCameraGuardExport).map((file) => [file.id, file]));
  const folderIds = folders.map((file) => file.id).filter((id) => /^[A-Za-z0-9_-]+$/.test(id ?? ''));
  for (let index = 0; index < folderIds.length; index += 20) {
    const parents = folderIds.slice(index, index + 20).map((id) => `'${id}' in parents`).join(' or ');
    const contents = await listFiles(token, signal, `${videoQuery} and (${parents})`, videoFields);
    for (const file of contents) files.set(file.id, file);
  }

  for (const file of manifests) {
    if (/^ASSISTIR_DIA_\d{2}-\d{2}-\d{4}\.m3u8$/.test(file.name) && validId(file.parents?.[0])) {
      files.set(file.id, { ...file, historical: true });
    }
  }
  return [...files.values()];
}

const validId = (id) => /^[A-Za-z0-9_-]+$/.test(id ?? '');
const folderMime = 'application/vnd.google-apps.folder';
const segmentPath = /^epochs\/s_[a-f0-9]{32}\/e\d{4,}\/(?:init\.mp4|seg_\d+\.m4s)$/i;

export function rewriteDailyManifest(text, resolve) {
  if (!text.trimStart().startsWith('#EXTM3U')) throw new Error('Playlist diária inválida.');
  const ids = new Set();
  const rewrite = (path) => {
    const id = segmentPath.test(path) ? resolve(path) : null;
    if (!validId(id)) throw new Error('Há fragmentos da gravação que ainda não estão disponíveis no Drive.');
    ids.add(id);
    return `../private-media/${id}`;
  };
  const lines = text.trim().split(/\r?\n/).map((line) => {
    const value = line.trim();
    if (value.startsWith('#EXT-X-MAP:')) {
      const path = /^#EXT-X-MAP:URI="([^"]+)"$/.exec(value)?.[1];
      if (!path) throw new Error('Inicialização HLS inválida.');
      return `#EXT-X-MAP:URI="${rewrite(path)}"`;
    }
    if (value && !value.startsWith('#')) return rewrite(value);
    if (/URI\s*=/i.test(value) || /^#EXT-X-(?:KEY|MEDIA|STREAM-INF|I-FRAME-STREAM-INF|PART|PRELOAD-HINT|SESSION-KEY):/.test(value)) {
      throw new Error('A playlist usa um formato diferente da gravação diária do CameraGuard.');
    }
    return value;
  });
  if (!lines.some((line) => line.startsWith('#EXTINF:'))) throw new Error('A gravação deste dia ainda não tem segmentos.');
  if (!lines.includes('#EXT-X-ENDLIST')) lines.push('#EXT-X-ENDLIST');
  return { manifest: lines.join('\n') + '\n', ids };
}

export async function prepareDailyRecording(file, token, signal) {
  if (!validId(file.id) || !validId(file.parent)) throw new Error('Gravação inválida.');
  const response = await fetch(`${endpoint}/${file.id}?alt=media`, {
    headers: { Authorization: `Bearer ${token}` }, signal, cache: 'no-store',
  });
  if (!response.ok) {
    const error = new Error('Não foi possível ler a playlist diária do Drive.');
    error.status = response.status;
    throw error;
  }
  const text = await response.text();
  const paths = [...new Set(text.match(/epochs\/s_[a-f0-9]{32}\/e\d{4,}\/(?:init\.mp4|seg_\d+\.m4s)/gi) ?? [])];
  const needed = new Map();
  for (const path of paths) {
    const [, session, epoch, name] = path.split('/');
    if (!needed.has(session)) needed.set(session, new Map());
    const epochs = needed.get(session);
    if (!epochs.has(epoch)) epochs.set(epoch, new Set());
    epochs.get(epoch).add(name);
  }
  const children = (parent, mimeQuery = '') =>
    listFiles(token, signal, `trashed = false and '${parent}' in parents${mimeQuery}`, 'id,name');
  const folders = (parent) => children(parent, ` and mimeType = '${folderMime}'`);
  const epochsRoot = (await folders(file.parent)).find((item) => item.name === 'epochs' && validId(item.id));
  const resolved = new Map();
  if (epochsRoot && needed.size) {
    const sessions = await folders(epochsRoot.id);
    for (const session of sessions) {
      const wanted = needed.get(session.name);
      if (!wanted || !validId(session.id)) continue;
      for (const epoch of await folders(session.id)) {
        const names = wanted.get(epoch.name);
        if (!names || !validId(epoch.id)) continue;
        for (const item of await children(epoch.id)) {
          if (names.has(item.name)) resolved.set(`epochs/${session.name}/${epoch.name}/${item.name}`, item.id);
        }
      }
    }
  }
  return rewriteDailyManifest(text, (path) => resolved.get(path));
}
