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

export function rewriteDailyManifest(text, resolve, mediaRoot = '../private-media/') {
  if (!text.trimStart().startsWith('#EXTM3U')) throw new Error('Playlist diária inválida.');
  const ids = new Set();
  const rewrite = (path) => {
    const id = segmentPath.test(path) ? resolve(path) : null;
    if (!validId(id)) throw new Error('Há fragmentos da gravação que ainda não estão disponíveis no Drive.');
    ids.add(id);
    return `${mediaRoot}${id}`;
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
  const indexes = new Map();
  const paths = [];
  const { manifest } = rewriteDailyManifest(text, (path) => {
    if (!indexes.has(path)) {
      indexes.set(path, String(paths.length));
      paths.push(path);
    }
    return indexes.get(path);
  }, `../private-hls-media/${file.id}/`);

  const children = (parent, query) =>
    listFiles(token, signal, `trashed = false and '${parent}' in parents and ${query}`, 'id,name');
  async function folder(parent, name) {
    const entries = await children(parent, `mimeType = '${folderMime}' and name = '${name}'`);
    const id = entries.find((entry) => validId(entry.id))?.id;
    if (!id) throw new Error('Há pastas da gravação que ainda não estão disponíveis no Drive.');
    return id;
  }

  const byEpoch = new Map();
  const slots = paths.map((path) => {
    const [, session, epoch, name] = path.split('/');
    const key = `${session}/${epoch}`;
    if (!byEpoch.has(key)) byEpoch.set(key, { session, epoch, names: [], batches: new Map() });
    const group = byEpoch.get(key);
    const slot = { group, name, batch: Math.floor(group.names.length / 24) };
    group.names.push(name);
    return slot;
  });

  let root;
  const sessionFolders = new Map();
  async function resolveBatch(group, batch) {
    root ??= folder(file.parent, 'epochs').catch((error) => { root = undefined; throw error; });
    const rootId = await root;
    if (!sessionFolders.has(group.session)) {
      sessionFolders.set(group.session, folder(rootId, group.session).catch((error) => {
        sessionFolders.delete(group.session);
        throw error;
      }));
    }
    const sessionId = await sessionFolders.get(group.session);
    group.folder ??= folder(sessionId, group.epoch).catch((error) => { group.folder = undefined; throw error; });
    const directory = await group.folder;
    const names = group.names.slice(batch * 24, (batch + 1) * 24);
    const matches = names.map((name) => `name = '${name}'`).join(' or ');
    const entries = await children(directory, `(${matches})`);
    return new Map(entries.filter((entry) => validId(entry.id)).map((entry) => [entry.name, entry.id]));
  }

  return {
    manifest,
    async previewMedia(source) {
      const first = source === undefined
        ? paths.findIndex((path) => path.endsWith('.m4s'))
        : Number(/\/(\d+)$/.exec(source)?.[1]);
      const segment = paths[first];
      if (!segment?.endsWith('.m4s')) return null;
      const init = indexes.get(segment.replace(/[^/]+$/, 'init.mp4'));
      if (init === undefined) return null;
      const ids = await Promise.all([this.resolve(Number(init)), this.resolve(first)]);
      if (ids.some((id) => !id)) return null;
      const blobs = await Promise.all(ids.map(async (id) => {
        const media = await fetch(`${endpoint}/${id}?alt=media`, {
          headers: { Authorization: `Bearer ${token}` }, signal, cache: 'no-store',
        });
        if (!media.ok) throw new Error('Prévia indisponível.');
        return media.blob();
      }));
      return new Blob(blobs, { type: 'video/mp4' });
    },
    duration: [...text.matchAll(/^#EXTINF:(\d+(?:\.\d+)?),/gm)]
      .reduce((total, match) => total + Number(match[1]), 0),
    async resolve(index) {
      const slot = slots[index];
      if (!slot) return null;
      const { group, batch, name } = slot;
      if (!group.batches.has(batch)) {
        group.batches.set(batch, resolveBatch(group, batch).catch((error) => {
          group.batches.delete(batch);
          throw error;
        }));
      }
      const ids = await group.batches.get(batch);
      if (!ids.has(name)) group.batches.delete(batch);
      return ids.get(name) ?? null;
    },
  };
}
