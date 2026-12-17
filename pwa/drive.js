const endpoint = 'https://www.googleapis.com/drive/v3/files';
const scope = 'https://www.googleapis.com/auth/drive.file';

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
        if (result.error || !result.access_token) {
          reject(new Error('O acesso ao Google Drive não foi autorizado.'));
          return;
        }
        resolve({ token: result.access_token, expires: Date.now() + Number(result.expires_in) * 1000 });
      },
      error_callback: () => reject(new Error('A janela de login foi fechada ou bloqueada.')),
    });
    client.requestAccessToken({ prompt: 'select_account' });
  });
}

export async function listRecordings(token, signal) {
  const query = {
    q: "trashed = false and mimeType = 'video/mp4' and name contains 'CameraGuard_'",
    fields: 'nextPageToken,files(id,name,createdTime,appProperties)',
    pageSize: '100',
    orderBy: 'createdTime desc',
  };
  const files = new Map();
  const seenPages = new Set();

  do {
    const response = await fetch(`${endpoint}?${new URLSearchParams(query)}`, {
      headers: { Authorization: `Bearer ${token}` }, cache: 'no-store', signal,
    });
    if (!response.ok) {
      const error = new Error(response.status === 401
        ? 'A sessão Google expirou. Conecte novamente.'
        : 'Não foi possível carregar as gravações do Drive.');
      error.status = response.status;
      throw error;
    }
    const page = await response.json();
    for (const file of page.files ?? []) {
      if (file.appProperties?.captureId) files.set(file.id, file);
    }
    query.pageToken = page.nextPageToken;
    if (query.pageToken && seenPages.has(query.pageToken)) throw new Error('O Drive repetiu uma página de resultados.');
    if (query.pageToken) seenPages.add(query.pageToken);
  } while (query.pageToken);

  return [...files.values()];
}
