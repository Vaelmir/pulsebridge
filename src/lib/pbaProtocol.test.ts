import test from 'node:test';
import assert from 'node:assert/strict';
import {
  PBA_HEADER_SIZE,
  PACKET_FLAGS,
  decodePbaHeader,
  encodePbaHeader,
  formatHexRows,
} from './pbaProtocol';

test('encodes and decodes 44-byte PBA1 header in network byte order', () => {
  const encoded = encodePbaHeader({
    packetType: 0x06,
    flags: PACKET_FLAGS.TEST_TONE | PACKET_FLAGS.USB_TRANSPORT,
    sessionIdHex: '112233445566778899aabbccddeeff00',
    sequenceNumber: 42,
    captureTimestampNs: 9876543210n,
    sampleRate: 48000,
    channelCount: 2,
    audioFormat: 1,
    frameCount: 240,
  });

  assert.equal(encoded.length, PBA_HEADER_SIZE);
  const decoded = decodePbaHeader(encoded);
  assert.ok(decoded);
  assert.equal(decoded.magic, 'PBA1');
  assert.equal(decoded.packetType, 0x06);
  assert.equal(decoded.flags, 0x0005);
  assert.equal(decoded.sequenceNumber, 42);
  assert.equal(decoded.captureTimestampNs, 9876543210n);
  assert.equal(decoded.sampleRate, 48000);
  assert.equal(decoded.channelCount, 2);
  assert.equal(decoded.frameCount, 240);
  assert.equal(decoded.expectedAudioBytes, 960);
  assert.equal(decoded.totalDatagramBytes, 1004);

  const hexRows = formatHexRows(encoded);
  assert.equal(hexRows.length, 3);
  assert.ok(hexRows[0].ascii.startsWith('PBA1'));
});

test('rejects invalid magic or version bytes', () => {
  const encoded = encodePbaHeader({
    packetType: 0x07,
    flags: 0,
    sessionIdHex: '00'.repeat(16),
    sequenceNumber: 1,
    captureTimestampNs: 0n,
    sampleRate: 48000,
    channelCount: 2,
    audioFormat: 1,
    frameCount: 0,
  });

  const badMagic = new Uint8Array(encoded);
  badMagic[0] = 0x41;
  assert.equal(decodePbaHeader(badMagic), null);

  const badVersion = new Uint8Array(encoded);
  badVersion[4] = 9;
  assert.equal(decodePbaHeader(badVersion), null);
});
