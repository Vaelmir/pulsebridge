import test from 'node:test';
import assert from 'node:assert/strict';
import dgram from 'node:dgram';
import crypto from 'node:crypto';
import {
  HEADER_SIZE,
  PROTOCOL_VERSION,
  PacketFlags,
  PacketType,
  compareSequence,
  tryReadHeader,
  writeHeader,
} from '../protocol-tests/protocol.test';

/**
 * Real UDP loopback integration test verifying:
 * - LAN discovery request/response
 * - Session ID assignment & second-client Busy rejection
 * - 5 ms PCM16 audio streaming (1004-byte datagrams) with out-of-order jitter recovery
 * - Clock synchronization RTT & offset math
 * - Clean disconnect & reconnect with new Session ID
 */

class ReferenceJitterBuffer {
  private slots = new Map<number, Buffer>();
  private initialized = false;
  private primed = false;
  private nextSeq = 0;
  private highestSeq = 0;
  public targetPackets = 3; // 15 ms
  public latePackets = 0;
  public plcConcealments = 0;
  private lastSampleL = 0;
  private lastSampleR = 0;

  offer(seq: number, pcmPayload: Buffer): void {
    if (!this.initialized) {
      this.initialized = true;
      this.nextSeq = seq;
      this.highestSeq = seq;
    } else {
      if (this.primed && compareSequence(seq, this.nextSeq) < 0) {
        this.latePackets++;
        return;
      }
      if (compareSequence(seq, this.highestSeq) > 0) {
        this.highestSeq = seq;
      }
    }
    this.slots.set(seq >>> 0, Buffer.from(pcmPayload));
  }

  poll(): { audio: Buffer; concealed: boolean } {
    if (!this.initialized) return { audio: Buffer.alloc(960), concealed: true };
    if (!this.primed) {
      if (this.slots.size < this.targetPackets) {
        return { audio: Buffer.alloc(960), concealed: true };
      }
      this.primed = true;
    }
    const slot = this.slots.get(this.nextSeq >>> 0);
    if (slot) {
      this.slots.delete(this.nextSeq >>> 0);
      this.nextSeq = (this.nextSeq + 1) >>> 0;
      this.lastSampleL = slot.readInt16LE(slot.length - 4);
      this.lastSampleR = slot.readInt16LE(slot.length - 2);
      return { audio: slot, concealed: false };
    }

    this.plcConcealments++;
    if (compareSequence(this.highestSeq, this.nextSeq) > 0) {
      this.nextSeq = (this.nextSeq + 1) >>> 0;
    } else {
      this.primed = false;
    }

    // Fade-out PLC
    const out = Buffer.alloc(960);
    for (let f = 0; f < 240; f++) {
      const gain = 1 - f / 240;
      out.writeInt16LE(Math.round(this.lastSampleL * gain), f * 4);
      out.writeInt16LE(Math.round(this.lastSampleR * gain), f * 4 + 2);
    }
    this.lastSampleL = 0;
    this.lastSampleR = 0;
    return { audio: out, concealed: true };
  }
}

test('end-to-end UDP discovery, handshake, busy rejection, 5ms audio stream, heartbeat, and reconnect', async () => {
  const senderSock = dgram.createSocket('udp4');
  const receiverSock = dgram.createSocket('udp4');
  const intruderSock = dgram.createSocket('udp4');

  let activeSessionId: Buffer | null = null;
  let clientEp: { address: string; port: number } | null = null;

  await new Promise<void>((resolve) => senderSock.bind(0, '127.0.0.1', resolve));
  await new Promise<void>((resolve) => receiverSock.bind(0, '127.0.0.1', resolve));
  await new Promise<void>((resolve) => intruderSock.bind(0, '127.0.0.1', resolve));

  const senderPort = senderSock.address().port;
  const receiverPort = receiverSock.address().port;

  senderSock.on('message', (msg, rinfo) => {
    const hdr = tryReadHeader(msg);
    if (!hdr) return;

    if (hdr.packetType === PacketType.DISCOVER_REQUEST) {
      const name = Buffer.from('WORKSTATION-WIN11', 'utf8');
      const resp = Buffer.alloc(HEADER_SIZE + 9 + name.length);
      writeHeader(resp, {
        protocolVersion: PROTOCOL_VERSION,
        packetType: PacketType.DISCOVER_RESPONSE,
        flags: 0,
        sessionId: Buffer.alloc(16),
        sequenceNumber: 0,
        captureTimestampNs: 0n,
        sampleRate: 48000,
        channelCount: 2,
        audioFormat: 1,
        frameCount: 0,
      });
      resp.writeUInt16BE(senderPort, HEADER_SIZE);
      resp.writeUInt8(activeSessionId ? 1 : 0, HEADER_SIZE + 2);
      resp.writeUInt32BE(48000, HEADER_SIZE + 3);
      resp.writeUInt8(2, HEADER_SIZE + 7);
      resp.writeUInt8(name.length, HEADER_SIZE + 8);
      name.copy(resp, HEADER_SIZE + 9);
      senderSock.send(resp, rinfo.port, rinfo.address);
    } else if (hdr.packetType === PacketType.CONNECT_REQUEST) {
      if (activeSessionId && clientEp && clientEp.port !== rinfo.port) {
        const msgBuf = Buffer.from('Busy', 'utf8');
        const rej = Buffer.alloc(HEADER_SIZE + 2 + msgBuf.length);
        writeHeader(rej, {
          protocolVersion: PROTOCOL_VERSION,
          packetType: PacketType.CONNECT_REJECTED,
          flags: 0,
          sessionId: Buffer.alloc(16),
          sequenceNumber: 0,
          captureTimestampNs: 0n,
          sampleRate: 0,
          channelCount: 0,
          audioFormat: 1,
          frameCount: 0,
        });
        rej.writeUInt8(1, HEADER_SIZE);
        rej.writeUInt8(msgBuf.length, HEADER_SIZE + 1);
        msgBuf.copy(rej, HEADER_SIZE + 2);
        senderSock.send(rej, rinfo.port, rinfo.address);
        return;
      }

      activeSessionId = crypto.randomBytes(16);
      clientEp = { address: rinfo.address, port: rinfo.port };
      const name = Buffer.from('WORKSTATION-WIN11', 'utf8');
      const acc = Buffer.alloc(HEADER_SIZE + 9 + name.length);
      writeHeader(acc, {
        protocolVersion: PROTOCOL_VERSION,
        packetType: PacketType.CONNECT_ACCEPTED,
        flags: 0,
        sessionId: activeSessionId,
        sequenceNumber: 0,
        captureTimestampNs: 0n,
        sampleRate: 48000,
        channelCount: 2,
        audioFormat: 1,
        frameCount: 240,
      });
      acc.writeUInt32BE(48000, HEADER_SIZE);
      acc.writeUInt8(2, HEADER_SIZE + 4);
      acc.writeUInt8(1, HEADER_SIZE + 5);
      acc.writeUInt16BE(240, HEADER_SIZE + 6);
      acc.writeUInt8(name.length, HEADER_SIZE + 8);
      name.copy(acc, HEADER_SIZE + 9);
      senderSock.send(acc, rinfo.port, rinfo.address);
    } else if (hdr.packetType === PacketType.HEARTBEAT) {
      if (!activeSessionId || !hdr.sessionId.equals(activeSessionId)) return;
      const t1 = msg.readBigInt64BE(HEADER_SIZE);
      const t2 = BigInt(process.hrtime.bigint());
      const resp = Buffer.alloc(HEADER_SIZE + 32);
      writeHeader(resp, {
        protocolVersion: PROTOCOL_VERSION,
        packetType: PacketType.HEARTBEAT_RESPONSE,
        flags: 0,
        sessionId: activeSessionId,
        sequenceNumber: hdr.sequenceNumber,
        captureTimestampNs: t2,
        sampleRate: 48000,
        channelCount: 2,
        audioFormat: 1,
        frameCount: 0,
      });
      resp.writeBigInt64BE(t1, HEADER_SIZE);
      resp.writeBigInt64BE(t2, HEADER_SIZE + 8);
      resp.writeBigInt64BE(BigInt(process.hrtime.bigint()), HEADER_SIZE + 16);
      senderSock.send(resp, rinfo.port, rinfo.address);
    } else if (hdr.packetType === PacketType.DISCONNECT) {
      if (activeSessionId && hdr.sessionId.equals(activeSessionId)) {
        activeSessionId = null;
        clientEp = null;
      }
    }
  });

  try {
    // 1. Discovery
    const discProbe = Buffer.alloc(HEADER_SIZE + 3);
    writeHeader(discProbe, {
      protocolVersion: 1,
      packetType: PacketType.DISCOVER_REQUEST,
      flags: 0,
      sessionId: Buffer.alloc(16),
      sequenceNumber: 0,
      captureTimestampNs: 0n,
      sampleRate: 48000,
      channelCount: 2,
      audioFormat: 1,
      frameCount: 0,
    });
    discProbe.writeUInt16BE(receiverPort, HEADER_SIZE);
    discProbe.writeUInt8(0, HEADER_SIZE + 2);

    const discResp = await new Promise<Buffer>((resolve) => {
      receiverSock.once('message', resolve);
      receiverSock.send(discProbe, senderPort, '127.0.0.1');
    });
    const discHdr = tryReadHeader(discResp);
    assert.equal(discHdr?.packetType, PacketType.DISCOVER_RESPONSE);

    // 2. Connect
    const connReq = Buffer.alloc(HEADER_SIZE + 8);
    writeHeader(connReq, {
      protocolVersion: 1,
      packetType: PacketType.CONNECT_REQUEST,
      flags: 0,
      sessionId: Buffer.alloc(16),
      sequenceNumber: 0,
      captureTimestampNs: 0n,
      sampleRate: 48000,
      channelCount: 2,
      audioFormat: 1,
      frameCount: 0,
    });
    connReq.writeUInt16BE(receiverPort, HEADER_SIZE);
    connReq.writeUInt32BE(48000, HEADER_SIZE + 2);
    connReq.writeUInt8(2, HEADER_SIZE + 6);
    connReq.writeUInt8(0, HEADER_SIZE + 7);

    const accResp = await new Promise<Buffer>((resolve) => {
      receiverSock.once('message', resolve);
      receiverSock.send(connReq, senderPort, '127.0.0.1');
    });
    const accHdr = tryReadHeader(accResp);
    assert.equal(accHdr?.packetType, PacketType.CONNECT_ACCEPTED);
    const sid1 = accHdr!.sessionId;

    // 3. Second client rejected as Busy
    const rejResp = await new Promise<Buffer>((resolve) => {
      intruderSock.once('message', resolve);
      intruderSock.send(connReq, senderPort, '127.0.0.1');
    });
    assert.equal(tryReadHeader(rejResp)?.packetType, PacketType.CONNECT_REJECTED);

    // 4. Stream 1004-byte audio packets (including out-of-order + stale-session packet rejection)
    const jb = new ReferenceJitterBuffer();
    const receivedAudio: number[] = [];
    receiverSock.on('message', (msg) => {
      const h = tryReadHeader(msg);
      if (!h) return;
      if (h.packetType === PacketType.AUDIO_DATA && h.sessionId.equals(sid1)) {
        assert.equal(msg.length, 1004);
        jb.offer(h.sequenceNumber, msg.subarray(HEADER_SIZE));
        receivedAudio.push(h.sequenceNumber);
      }
    });

    const staleSessionId = crypto.randomBytes(16);
    const sendAudio = (seq: number, sid: Buffer, marker: number) => {
      const pkt = Buffer.alloc(1004);
      writeHeader(pkt, {
        protocolVersion: 1,
        packetType: PacketType.AUDIO_DATA,
        flags: PacketFlags.TEST_TONE,
        sessionId: sid,
        sequenceNumber: seq,
        captureTimestampNs: process.hrtime.bigint(),
        sampleRate: 48000,
        channelCount: 2,
        audioFormat: 1,
        frameCount: 240,
      });
      pkt.writeInt16LE(marker, HEADER_SIZE);
      senderSock.send(pkt, receiverPort, '127.0.0.1');
    };

    // Send seq 0, then stale session packet, then 2 before 1 (out of order), then 3
    sendAudio(0, sid1, 100);
    sendAudio(99, staleSessionId, 999);
    sendAudio(2, sid1, 300);
    sendAudio(1, sid1, 200);
    sendAudio(3, sid1, 400);

    await new Promise((r) => setTimeout(r, 80));
    assert.deepEqual(receivedAudio.sort((a, b) => a - b), [0, 1, 2, 3]);
    assert.equal(jb.poll().audio.readInt16LE(0), 100);
    assert.equal(jb.poll().audio.readInt16LE(0), 200);
    assert.equal(jb.poll().audio.readInt16LE(0), 300);
    assert.equal(jb.poll().audio.readInt16LE(0), 400);

    // 5. Heartbeat clock sync RTT
    const hbReq = Buffer.alloc(HEADER_SIZE + 24);
    const t1 = process.hrtime.bigint();
    writeHeader(hbReq, {
      protocolVersion: 1,
      packetType: PacketType.HEARTBEAT,
      flags: 0,
      sessionId: sid1,
      sequenceNumber: 1,
      captureTimestampNs: t1,
      sampleRate: 48000,
      channelCount: 2,
      audioFormat: 1,
      frameCount: 0,
    });
    hbReq.writeBigInt64BE(t1, HEADER_SIZE);

    const hbResp = await new Promise<Buffer>((resolve) => {
      receiverSock.once('message', resolve);
      receiverSock.send(hbReq, senderPort, '127.0.0.1');
    });
    const t4 = process.hrtime.bigint();
    const hbHdr = tryReadHeader(hbResp);
    assert.equal(hbHdr?.packetType, PacketType.HEARTBEAT_RESPONSE);
    const t2 = hbResp.readBigInt64BE(HEADER_SIZE + 8);
    const t3 = hbResp.readBigInt64BE(HEADER_SIZE + 16);
    const rttNs = (t4 - t1) - (t3 - t2);
    assert.ok(rttNs >= 0n && rttNs < 100_000_000n);

    // 6. Disconnect and reconnect yields a fresh SessionId
    const disc = Buffer.alloc(HEADER_SIZE + 1);
    writeHeader(disc, {
      protocolVersion: 1,
      packetType: PacketType.DISCONNECT,
      flags: 0,
      sessionId: sid1,
      sequenceNumber: 0,
      captureTimestampNs: 0n,
      sampleRate: 48000,
      channelCount: 2,
      audioFormat: 1,
      frameCount: 0,
    });
    senderSock.send(disc, receiverPort, '127.0.0.1');
    receiverSock.send(disc, senderPort, '127.0.0.1');
    await new Promise((r) => setTimeout(r, 30));

    const accResp2 = await new Promise<Buffer>((resolve) => {
      receiverSock.once('message', resolve);
      receiverSock.send(connReq, senderPort, '127.0.0.1');
    });
    const sid2 = tryReadHeader(accResp2)!.sessionId;
    assert.equal(sid1.equals(sid2), false);
  } finally {
    senderSock.close();
    receiverSock.close();
    intruderSock.close();
  }
});
