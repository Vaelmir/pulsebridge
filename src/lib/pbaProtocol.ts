export const PBA_HEADER_SIZE = 44;
export const PBA_PROTOCOL_VERSION = 1;

export const PACKET_TYPES = [
  { code: 0x01, name: 'DISCOVER_REQUEST' },
  { code: 0x02, name: 'DISCOVER_RESPONSE' },
  { code: 0x03, name: 'CONNECT_REQUEST' },
  { code: 0x04, name: 'CONNECT_ACCEPTED' },
  { code: 0x05, name: 'CONNECT_REJECTED' },
  { code: 0x06, name: 'AUDIO_DATA' },
  { code: 0x07, name: 'HEARTBEAT' },
  { code: 0x08, name: 'HEARTBEAT_RESPONSE' },
  { code: 0x09, name: 'STREAM_STATS' },
  { code: 0x0a, name: 'DISCONNECT' },
] as const;

export const PACKET_FLAGS = {
  NONE: 0x0000,
  TEST_TONE: 0x0001,
  RESAMPLED: 0x0002,
  USB_TRANSPORT: 0x0004,
  SILENCE: 0x0008,
} as const;

export interface PbaHeaderInput {
  packetType: number;
  flags: number;
  sessionIdHex: string;
  sequenceNumber: number;
  captureTimestampNs: bigint;
  sampleRate: number;
  channelCount: number;
  audioFormat: number;
  frameCount: number;
}

export interface DecodedPbaHeader extends PbaHeaderInput {
  magic: string;
  protocolVersion: number;
  expectedAudioBytes: number;
  totalDatagramBytes: number;
}

export function parseSessionIdHex(hex: string): Uint8Array {
  const clean = hex.replace(/[^0-9a-fA-F]/g, '').padEnd(32, '0').slice(0, 32);
  const bytes = new Uint8Array(16);
  for (let i = 0; i < 16; i++) {
    bytes[i] = parseInt(clean.slice(i * 2, i * 2 + 2), 16);
  }
  return bytes;
}

export function formatSessionIdHex(bytes: Uint8Array): string {
  return Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
}

export function encodePbaHeader(input: PbaHeaderInput): Uint8Array {
  const buf = new Uint8Array(PBA_HEADER_SIZE);
  const view = new DataView(buf.buffer);

  buf[0] = 0x50; // P
  buf[1] = 0x42; // B
  buf[2] = 0x41; // A
  buf[3] = 0x31; // 1
  buf[4] = PBA_PROTOCOL_VERSION;
  buf[5] = input.packetType & 0xff;
  view.setUint16(6, input.flags & 0xffff, false);

  const sid = parseSessionIdHex(input.sessionIdHex);
  buf.set(sid, 8);

  view.setUint32(24, input.sequenceNumber >>> 0, false);
  view.setBigInt64(28, input.captureTimestampNs, false);
  view.setUint32(36, input.sampleRate >>> 0, false);
  buf[40] = input.channelCount & 0xff;
  buf[41] = input.audioFormat & 0xff;
  view.setUint16(42, input.frameCount & 0xffff, false);

  return buf;
}

export function decodePbaHeader(bytes: Uint8Array): DecodedPbaHeader | null {
  if (bytes.length < PBA_HEADER_SIZE) return null;
  if (bytes[0] !== 0x50 || bytes[1] !== 0x42 || bytes[2] !== 0x41 || bytes[3] !== 0x31) {
    return null;
  }
  const version = bytes[4];
  if (version !== PBA_PROTOCOL_VERSION) return null;

  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  const packetType = bytes[5];
  if (!PACKET_TYPES.some((t) => t.code === packetType)) return null;

  const flags = view.getUint16(6, false);
  const sessionIdHex = formatSessionIdHex(bytes.subarray(8, 24));
  const sequenceNumber = view.getUint32(24, false);
  const captureTimestampNs = view.getBigInt64(28, false);
  const sampleRate = view.getUint32(36, false);
  const channelCount = bytes[40];
  const audioFormat = bytes[41];
  const frameCount = view.getUint16(42, false);

  const expectedAudioBytes =
    packetType === 0x06 && audioFormat === 1 ? frameCount * channelCount * 2 : 0;

  return {
    magic: 'PBA1',
    protocolVersion: version,
    packetType,
    flags,
    sessionIdHex,
    sequenceNumber,
    captureTimestampNs,
    sampleRate,
    channelCount,
    audioFormat,
    frameCount,
    expectedAudioBytes,
    totalDatagramBytes: PBA_HEADER_SIZE + expectedAudioBytes,
  };
}

export function formatHexRows(bytes: Uint8Array): { offset: string; hex: string; ascii: string }[] {
  const rows: { offset: string; hex: string; ascii: string }[] = [];
  for (let i = 0; i < bytes.length; i += 16) {
    const slice = bytes.subarray(i, i + 16);
    const hex = Array.from(slice, (b) => b.toString(16).padStart(2, '0')).join(' ');
    const ascii = Array.from(slice, (b) => (b >= 32 && b <= 126 ? String.fromCharCode(b) : '.')).join('');
    rows.push({
      offset: `0x${i.toString(16).padStart(4, '0')}`,
      hex,
      ascii,
    });
  }
  return rows;
}
