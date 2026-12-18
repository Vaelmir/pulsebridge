import { useMemo, useState } from 'react';
import {
  PACKET_FLAGS,
  PACKET_TYPES,
  decodePbaHeader,
  encodePbaHeader,
  formatHexRows,
} from '../lib/pbaProtocol';

export function ProtocolInspector() {
  const [packetType, setPacketType] = useState<number>(0x06);
  const [sequenceNumber, setSequenceNumber] = useState<number>(1024);
  const [sampleRate, setSampleRate] = useState<number>(48000);
  const [channelCount, setChannelCount] = useState<number>(2);
  const [frameCount, setFrameCount] = useState<number>(240);
  const [flagTestTone, setFlagTestTone] = useState<boolean>(true);
  const [flagResampled, setFlagResampled] = useState<boolean>(false);
  const [flagUsb, setFlagUsb] = useState<boolean>(false);
  const [sessionIdHex, setSessionIdHex] = useState<string>('112233445566778899aabbccddeeff00');

  const flags =
    (flagTestTone ? PACKET_FLAGS.TEST_TONE : 0) |
    (flagResampled ? PACKET_FLAGS.RESAMPLED : 0) |
    (flagUsb ? PACKET_FLAGS.USB_TRANSPORT : 0);

  const encodedBytes = useMemo(
    () =>
      encodePbaHeader({
        packetType,
        flags,
        sessionIdHex,
        sequenceNumber,
        captureTimestampNs: 1_250_000_000n,
        sampleRate,
        channelCount,
        audioFormat: 1,
        frameCount: packetType === 0x06 ? frameCount : 0,
      }),
    [packetType, flags, sessionIdHex, sequenceNumber, sampleRate, channelCount, frameCount]
  );

  const decoded = useMemo(() => decodePbaHeader(encodedBytes), [encodedBytes]);
  const hexRows = useMemo(() => formatHexRows(encodedBytes), [encodedBytes]);

  return (
    <div className="space-y-6">
      <div className="grid grid-cols-1 lg:grid-cols-12 gap-6 items-stretch">
        <section className="lg:col-span-5 bg-[#151A22] border border-[#26303D] rounded-lg p-5 space-y-4">
          <div>
            <h2 className="text-base font-semibold text-[#E6EDF3]">PBA1 Packet Builder</h2>
            <p className="text-xs text-[#8B949E] mt-1">
              Encode a live 44-byte network-byte-order header identical to C# and Kotlin implementations.
            </p>
          </div>

          <div className="space-y-3">
            <div>
              <label htmlFor="pkt-type" className="block text-xs text-[#8B949E] mb-1">
                Packet Type
              </label>
              <select
                id="pkt-type"
                value={packetType}
                onChange={(e) => setPacketType(Number(e.target.value))}
                className="w-full bg-[#0E1116] border border-[#26303D] rounded-md px-3 py-2 text-sm text-[#E6EDF3] font-mono"
              >
                {PACKET_TYPES.map((t) => (
                  <option key={t.code} value={t.code}>
                    0x{t.code.toString(16).padStart(2, '0').toUpperCase()} - {t.name}
                  </option>
                ))}
              </select>
            </div>

            <div className="grid grid-cols-2 gap-3">
              <div>
                <label htmlFor="seq-num" className="block text-xs text-[#8B949E] mb-1">
                  Sequence Number
                </label>
                <input
                  id="seq-num"
                  type="number"
                  min={0}
                  max={4294967295}
                  value={sequenceNumber}
                  onChange={(e) => setSequenceNumber(Math.max(0, Number(e.target.value) || 0))}
                  className="w-full bg-[#0E1116] border border-[#26303D] rounded-md px-3 py-2 text-sm text-[#E6EDF3] font-mono"
                />
              </div>
              <div>
                <label htmlFor="sample-rate" className="block text-xs text-[#8B949E] mb-1">
                  Sample Rate (Hz)
                </label>
                <input
                  id="sample-rate"
                  type="number"
                  min={8000}
                  max={192000}
                  value={sampleRate}
                  onChange={(e) => setSampleRate(Math.max(8000, Number(e.target.value) || 48000))}
                  className="w-full bg-[#0E1116] border border-[#26303D] rounded-md px-3 py-2 text-sm text-[#E6EDF3] font-mono"
                />
              </div>
            </div>

            <div className="grid grid-cols-2 gap-3">
              <div>
                <label htmlFor="channels" className="block text-xs text-[#8B949E] mb-1">
                  Channel Count
                </label>
                <input
                  id="channels"
                  type="number"
                  min={1}
                  max={8}
                  value={channelCount}
                  onChange={(e) => setChannelCount(Math.max(1, Math.min(8, Number(e.target.value) || 2)))}
                  className="w-full bg-[#0E1116] border border-[#26303D] rounded-md px-3 py-2 text-sm text-[#E6EDF3] font-mono"
                />
              </div>
              <div>
                <label htmlFor="frame-count" className="block text-xs text-[#8B949E] mb-1">
                  Frames / Packet (5 ms = 240)
                </label>
                <input
                  id="frame-count"
                  type="number"
                  min={0}
                  max={960}
                  value={frameCount}
                  onChange={(e) => setFrameCount(Math.max(0, Math.min(960, Number(e.target.value) || 0)))}
                  className="w-full bg-[#0E1116] border border-[#26303D] rounded-md px-3 py-2 text-sm text-[#E6EDF3] font-mono"
                />
              </div>
            </div>

            <div>
              <label htmlFor="session-id" className="block text-xs text-[#8B949E] mb-1">
                16-Byte Session ID (Hex)
              </label>
              <input
                id="session-id"
                type="text"
                value={sessionIdHex}
                onChange={(e) => setSessionIdHex(e.target.value)}
                className="w-full bg-[#0E1116] border border-[#26303D] rounded-md px-3 py-2 text-xs text-[#E6EDF3] font-mono"
              />
            </div>

            <div className="pt-1 space-y-2">
              <span className="block text-xs text-[#8B949E]">Header Flags</span>
              <label className="flex items-center gap-2 text-sm text-[#E6EDF3] cursor-pointer">
                <input
                  type="checkbox"
                  checked={flagTestTone}
                  onChange={(e) => setFlagTestTone(e.target.checked)}
                />
                <span>TEST_TONE (0x0001)</span>
              </label>
              <label className="flex items-center gap-2 text-sm text-[#E6EDF3] cursor-pointer">
                <input
                  type="checkbox"
                  checked={flagResampled}
                  onChange={(e) => setFlagResampled(e.target.checked)}
                />
                <span>RESAMPLED (0x0002)</span>
              </label>
              <label className="flex items-center gap-2 text-sm text-[#E6EDF3] cursor-pointer">
                <input
                  type="checkbox"
                  checked={flagUsb}
                  onChange={(e) => setFlagUsb(e.target.checked)}
                />
                <span>USB_TRANSPORT (0x0004)</span>
              </label>
            </div>
          </div>
        </section>

        <section className="lg:col-span-7 bg-[#151A22] border border-[#26303D] rounded-lg p-5 space-y-4 flex flex-col justify-between">
          <div className="space-y-4">
            <div>
              <h2 className="text-base font-semibold text-[#E6EDF3]">44-Byte Wire Output</h2>
              <p className="text-xs text-[#8B949E] mt-1">
                Big-endian header bytes followed by little-endian PCM16 stereo payload.
              </p>
            </div>

            <div className="bg-[#0E1116] border border-[#26303D] rounded-md p-4 overflow-x-auto">
              <table className="w-full text-xs font-mono text-left">
                <thead>
                  <tr className="text-[#8B949E] border-b border-[#26303D]">
                    <th className="pb-2 pr-4">Offset</th>
                    <th className="pb-2 pr-4">Hex Bytes</th>
                    <th className="pb-2">ASCII</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-[#1D2430]">
                  {hexRows.map((row) => (
                    <tr key={row.offset}>
                      <td className="py-2 pr-4 text-[#06B6D4]">{row.offset}</td>
                      <td className="py-2 pr-4 text-[#E6EDF3] whitespace-nowrap">{row.hex}</td>
                      <td className="py-2 text-[#10B981]">{row.ascii}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </div>

          {decoded && (
            <div className="grid grid-cols-2 sm:grid-cols-4 gap-4 pt-4 border-t border-[#26303D] text-xs">
              <div>
                <div className="text-[#8B949E]">Magic / Version</div>
                <div className="font-mono text-sm text-[#E6EDF3] mt-1">
                  {decoded.magic} v{decoded.protocolVersion}
                </div>
              </div>
              <div>
                <div className="text-[#8B949E]">Flags Mask</div>
                <div className="font-mono text-sm text-[#E6EDF3] mt-1">
                  0x{decoded.flags.toString(16).padStart(4, '0')}
                </div>
              </div>
              <div>
                <div className="text-[#8B949E]">PCM Payload</div>
                <div className="font-mono text-sm text-[#E6EDF3] mt-1">
                  {decoded.expectedAudioBytes} B
                </div>
              </div>
              <div>
                <div className="text-[#8B949E]">UDP Datagram</div>
                <div className="font-mono text-sm text-[#10B981] mt-1">
                  {decoded.totalDatagramBytes} B (&lt;1200)
                </div>
              </div>
            </div>
          )}
        </section>
      </div>
    </div>
  );
}
