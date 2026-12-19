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
  const [exports, folders] = await Promise.all([
    listFiles(token, signal, `${videoQuery} and name contains 'CameraGuard_'`, videoFields),
    listFiles(token, signal, "trashed = false and mimeType = 'application/vnd.google-apps.folder' and name = 'CameraGuard - Capturas API'", 'id'),
  ]);

  const files = new Map(exports.filter(isCameraGuardExport).map((file) => [file.id, file]));
  const folderIds = folders.map((file) => file.id).filter((id) => /^[A-Za-z0-9_-]+$/.test(id ?? ''));
  for (let index = 0; index < folderIds.length; index += 20) {
    const parents = folderIds.slice(index, index + 20).map((id) => `'${id}' in parents`).join(' or ');
    const contents = await listFiles(token, signal, `${videoQuery} and (${parents})`, videoFields);
    for (const file of contents) files.set(file.id, file);
  }

  return [...files.values()];
}
