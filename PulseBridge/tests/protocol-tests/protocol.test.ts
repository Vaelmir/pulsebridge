import test from 'node:test';
import assert from 'node:assert/strict';

/**
 * Executable reference implementation & verification suite matching
 * PulseBridge/protocol/PULSEBRIDGE_PROTOCOL.md bit-for-bit.
 */

export const HEADER_SIZE = 44;
export const PROTOCOL_VERSION = 1;
export const MAGIC = Buffer.from('PBA1', 'ascii');

export const PacketType = {
  DISCOVER_REQUEST: 0x01,
  DISCOVER_RESPONSE: 0x02,
  CONNECT_REQUEST: 0x03,
  CONNECT_ACCEPTED: 0x04,
  CONNECT_REJECTED: 0x05,
  AUDIO_DATA: 0x06,
  HEARTBEAT: 0x07,
  HEARTBEAT_RESPONSE: 0x08,
  STREAM_STATS: 0x09,
  DISCONNECT: 0x0a,
} as const;

export const PacketFlags = {
  NONE: 0x0000,
  TEST_TONE: 0x0001,
  RESAMPLED: 0x0002,
  USB_TRANSPORT: 0x0004,
  SILENCE: 0x0008,
} as const;

export interface PbaHeader {
  protocolVersion: number;
  packetType: number;
  flags: number;
  sessionId: Buffer; // 16 bytes
  sequenceNumber: number; // uint32
  captureTimestampNs: bigint; // int64
  sampleRate: number; // uint32
  channelCount: number; // uint8
  audioFormat: number; // uint8
  frameCount: number; // uint16
}

export function writeHeader(dest: Buffer, h: PbaHeader): number {
  assert.ok(dest.length >= HEADER_SIZE);
  assert.equal(h.sessionId.length, 16);
  MAGIC.copy(dest, 0);
  dest.writeUInt8(h.protocolVersion, 4);
  dest.writeUInt8(h.packetType, 5);
  dest.writeUInt16BE(h.flags & 0xffff, 6);
  h.sessionId.copy(dest, 8);
  dest.writeUInt32BE(h.sequenceNumber >>> 0, 24);
  dest.writeBigInt64BE(h.captureTimestampNs, 28);
  dest.writeUInt32BE(h.sampleRate >>> 0, 36);
  dest.writeUInt8(h.channelCount & 0xff, 40);
  dest.writeUInt8(h.audioFormat & 0xff, 41);
  dest.writeUInt16BE(h.frameCount & 0xffff, 42);
  return HEADER_SIZE;
}

export function tryReadHeader(src: Buffer): PbaHeader | null {
  if (src.length < HEADER_SIZE) return null;
  if (!src.subarray(0, 4).equals(MAGIC)) return null;
  const protocolVersion = src.readUInt8(4);
  if (protocolVersion !== PROTOCOL_VERSION) return null;
  const packetType = src.readUInt8(5);
  if (packetType < 1 || packetType > 10) return null;
  return {
    protocolVersion,
    packetType,
    flags: src.readUInt16BE(6),
    sessionId: Buffer.from(src.subarray(8, 24)),
    sequenceNumber: src.readUInt32BE(24),
    captureTimestampNs: src.readBigInt64BE(28),
    sampleRate: src.readUInt32BE(36),
    channelCount: src.readUInt8(40),
    audioFormat: src.readUInt8(41),
    frameCount: src.readUInt16BE(42),
  };
}

export function compareSequence(a: number, b: number): number {
  return ((a - b) | 0);
}

test('44-byte PBA1 header serializes and deserializes in exact network byte order', () => {
  const sid = Buffer.from('112233445566778899aabbccddeeff00', 'hex');
  const buf = Buffer.alloc(HEADER_SIZE);
  writeHeader(buf, {
    protocolVersion: PROTOCOL_VERSION,
    packetType: PacketType.AUDIO_DATA,
    flags: PacketFlags.TEST_TONE | PacketFlags.RESAMPLED,
    sessionId: sid,
    sequenceNumber: 0x01020304,
    captureTimestampNs: 987654321012345n,
    sampleRate: 48000,
    channelCount: 2,
    audioFormat: 1,
    frameCount: 240,
  });

  assert.equal(buf.subarray(0, 4).toString('ascii'), 'PBA1');
  assert.equal(buf.readUInt8(4), 1);
  assert.equal(buf.readUInt8(5), 0x06);
  assert.equal(buf.readUInt16BE(6), 0x0003);
  assert.equal(buf.readUInt32BE(24), 0x01020304);
  assert.equal(buf.readUInt32BE(36), 48000);
  assert.equal(buf.readUInt16BE(42), 240);

  const decoded = tryReadHeader(buf);
  assert.ok(decoded);
  assert.equal(decoded.sequenceNumber, 0x01020304);
  assert.equal(decoded.captureTimestampNs, 987654321012345n);
  assert.ok(decoded.sessionId.equals(sid));
});

test('header parser rejects bad magic, wrong protocol version, and truncated packets', () => {
  const buf = Buffer.alloc(HEADER_SIZE);
  writeHeader(buf, {
    protocolVersion: 1,
    packetType: PacketType.HEARTBEAT,
    flags: 0,
    sessionId: Buffer.alloc(16, 7),
    sequenceNumber: 1,
    captureTimestampNs: 0n,
    sampleRate: 48000,
    channelCount: 2,
    audioFormat: 1,
    frameCount: 0,
  });

  assert.equal(tryReadHeader(buf.subarray(0, 43)), null);

  const badMagic = Buffer.from(buf);
  badMagic[0] = 0x58;
  assert.equal(tryReadHeader(badMagic), null);

  const badVersion = Buffer.from(buf);
  badVersion[4] = 2;
  assert.equal(tryReadHeader(badVersion), null);
});

test('32-bit wrap-around sequence comparison orders packets accurately', () => {
  assert.ok(compareSequence(1, 0) > 0);
  assert.ok(compareSequence(0, 0xffffffff) > 0);
  assert.ok(compareSequence(0xffffffff, 0) < 0);
  assert.ok(compareSequence(2, 0xfffffffe) > 0);
});

test('1 kHz test-tone generation produces 960-byte 5ms stereo PCM16LE frames at exact 1 kHz', () => {
  const frames = 240;
  const payload = Buffer.alloc(frames * 4);
  let phase = 0;
  const step = (2 * Math.PI * 1000) / 48000;
  for (let i = 0; i < frames; i++) {
    const sample = Math.round(Math.sin(phase) * 0.2 * 32767);
    payload.writeInt16LE(sample, i * 4);
    payload.writeInt16LE(sample, i * 4 + 2);
    phase += step;
  }
  assert.equal(payload.length, 960);
  assert.equal(payload.readInt16LE(0), 0);
  assert.ok(payload.readInt16LE(12 * 4) > 6000);
  assert.ok(payload.readInt16LE(36 * 4) < -6000);
});
