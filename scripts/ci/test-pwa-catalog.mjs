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

test('historical playback fetches metadata first and resolves only the requested segment batch', async (t) => {
  const { prepareDailyRecording } = await import('../../pwa/drive.js');
  const session = `s_${'a'.repeat(32)}`;
  const epoch = `epochs/${session}/e0001`;
  const playlist = [
    '#EXTM3U', `#EXT-X-MAP:URI="${epoch}/init.mp4"`,
    ...Array.from({ length: 48 }, (_, index) => ['#EXTINF:10,', `${epoch}/seg_${index}.m4s`]).flat(),
  ].join('\n');
  const queries = [];
  t.mock.method(globalThis, 'fetch', async (request) => {
    const url = new URL(request);
    if (url.searchParams.has('alt')) {
      assert.ok(url.pathname.endsWith('/playlist'));
      queries.push('manifest');
      return new Response(playlist);
    }
    const query = url.searchParams.get('q');
    queries.push(query);
    const entries = {
      day: [{ id: 'root', name: 'epochs' }],
      root: [{ id: 'session', name: session }],
      session: [{ id: 'epoch', name: 'e0001' }],
      epoch: [...query.matchAll(/name = '([^']+)'/g)].map(([, name], index) => ({ id: `fragment-${index}`, name })),
    };
    return Response.json({ files: entries[/'([^']+)' in parents/.exec(query)[1]] });
  });
  const media = await prepareDailyRecording({ id: 'playlist', parent: 'day' }, 'token');
  assert.deepEqual(queries, ['manifest']);
  assert.equal(media.duration, 480);
  assert.match(media.manifest, /private-hls-media\/playlist\/1/);
  await Promise.all([media.resolve(0), media.resolve(1)]);
  assert.equal(queries.length, 5);
  assert.doesNotMatch(queries.at(-1), /seg_47\.m4s/);
  await media.resolve(2);
  assert.equal(queries.length, 5);
  await media.resolve(48);
  assert.equal(queries.length, 6);
  assert.match(queries.at(-1), /seg_47\.m4s/);
});

test('historical timeline preserves camera gaps without adding them to video offsets', async () => {
  const { historicalIntervals, cameraTime } = await import('../../pwa/catalog.js');
  const playlist = [
    '#EXTM3U', '#EXT-X-PROGRAM-DATE-TIME:2026-12-15T09:00:00Z', '#EXTINF:5,', 'first',
    '#EXTINF:5,', 'second', '#EXT-X-DISCONTINUITY',
    '#EXT-X-PROGRAM-DATE-TIME:2026-12-15T11:00:00Z', '#EXTINF:10,', 'third',
  ].join('\n');
  const intervals = historicalIntervals(playlist);
  assert.deepEqual(intervals.map(({ start, offset, duration }) => [new Date(start).toISOString(), offset, duration]),
    [['2026-12-15T09:00:00.000Z', 0, 10], ['2026-12-15T11:00:00.000Z', 10, 10]]);
  assert.equal(cameraTime(intervals, 15), Date.parse('2026-12-15T11:00:05Z'));
});
