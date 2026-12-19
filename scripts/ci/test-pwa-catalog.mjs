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
