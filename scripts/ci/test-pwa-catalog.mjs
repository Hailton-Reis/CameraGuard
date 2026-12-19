import test from 'node:test';
import assert from 'node:assert/strict';
import { recording, recordingsOnDay } from '../../pwa/catalog.js';
import { isCameraGuardExport } from '../../pwa/drive.js';

test('an existing export uses its Drive upload time without claiming a capture time', () => {
  const file = recording({ id: 'export', createdTime: '2026-12-17T09:00:00Z', appProperties: { captureId: 'export' } });
  assert.equal(file.start, Date.parse('2026-12-17T09:00:00Z'));
  assert.equal(file.captured, false);
  assert.equal(file.duration, 0);
});

test('only a capture interval is shown on both sides of midnight', () => {
  const capture = recording({ id: 'capture', createdTime: '2026-12-17T09:00:00Z',
    appProperties: { recordedAt: '2026-12-16T23:59:58Z', durationSeconds: '5' } });
  const upload = recording({ id: 'upload', createdTime: '2026-12-16T23:59:58Z',
    appProperties: { durationSeconds: '5' } });
  assert.deepEqual(recordingsOnDay([capture, upload], new Date('2026-12-16T12:00:00Z')), [capture, upload]);
  assert.deepEqual(recordingsOnDay([capture, upload], new Date('2026-12-17T12:00:00Z')), [capture]);
});

test('invalid file IDs and missing dates are excluded from playback', () => {
  assert.equal(recording({ id: 'file/with/path', createdTime: '2026-12-17T09:00:00Z' }), null);
  assert.equal(recording({ id: 'no-timestamp' }), null);
});

test('CameraGuard exports can be found without OAuth-client-private metadata', () => {
  assert.equal(isCameraGuardExport({name: `CameraGuard_${'a'.repeat(64)}.mp4`}), true);
  assert.equal(isCameraGuardExport({name: 'CameraGuard_personal.mp4'}), false);
  assert.equal(isCameraGuardExport({name: 'CameraGuard_renamed.mp4', appProperties: {captureId: 'recognized'}}), true);
});

test('Drive supplies duration while the capture date remains unknown', () => {
  const file = recording({id: 'uploaded', createdTime: '2026-12-17T09:00:00Z',
    videoMediaMetadata: {durationMillis: '2500'}});
  assert.equal(file.duration, 2.5);
  assert.equal(file.captured, false);
});

test('Google login requests read-only access for exports uploaded by Windows', async () => {
  const { authorize } = await import('../../pwa/drive.js');
  const scope = 'https://www.googleapis.com/auth/drive.readonly';
  const oauth = {
    initTokenClient(options) {
      assert.equal(options.scope, scope);
      return {
        requestAccessToken() {
          options.callback({ access_token: 'fixture', expires_in: 60 });
        },
      };
    },
    hasGrantedAllScopes(_result, requestedScope) {
      assert.equal(requestedScope, scope);
      return true;
    },
  };
  assert.equal((await authorize(oauth, 'fixture')).token, 'fixture');
  oauth.hasGrantedAllScopes = () => false;
  await assert.rejects(authorize(oauth, 'fixture'), /Autorize a leitura/);
});

test('the historical recording is indexed by its recording day', () => {
  const historical = recording({ id: 'playlist', historical: true,
    name: 'ASSISTIR_DIA_17-12-2026.m3u8', parents: ['daily-folder'] });
  assert.equal(historical.start, new Date(2026, 11, 17).getTime());
  assert.equal(historical.parent, 'daily-folder');
  assert.deepEqual(recordingsOnDay([historical], new Date(2026, 11, 17)), [historical]);
});

test('the daily playlist resolves private fMP4 chunks and rejects external URLs', async () => {
  const { rewriteDailyManifest } = await import('../../pwa/drive.js');
  const root = `epochs/s_${'a'.repeat(32)}/e0001`;
  const playlist = `#EXTM3U\n#EXT-X-MAP:URI="${root}/init.mp4"\n#EXTINF:10,\n${root}/seg_000000.m4s\n`;
  const resolved = rewriteDailyManifest(playlist, (path) => path.endsWith('init.mp4') ? 'init-id' : 'segment-id');
  assert.match(resolved.manifest, /#EXT-X-MAP:URI="\.\.\/private-media\/init-id"/);
  assert.match(resolved.manifest, /\.\.\/private-media\/segment-id\n#EXT-X-ENDLIST/);
  assert.deepEqual([...resolved.ids], ['init-id', 'segment-id']);
  assert.throws(() => rewriteDailyManifest(playlist.replace(`${root}/seg_000000.m4s`, 'https://example.com/file'), () => 'id'));
  assert.throws(() => rewriteDailyManifest(playlist, () => undefined));
});
