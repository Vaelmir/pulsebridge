import { useState } from 'react';
import { BuildInstallGuide } from './components/BuildInstallGuide';
import { ProtocolInspector } from './components/ProtocolInspector';
import { SourceBrowser } from './components/SourceBrowser';

type TabId = 'overview' | 'install' | 'protocol' | 'sources';

export default function App() {
  const [activeTab, setActiveTab] = useState<TabId>('overview');

  return (
    <div className="min-h-screen bg-[#0E1116] text-[#E6EDF3] flex flex-col">
      {/* Three-zone top bar */}
      <header className="border-b border-[#26303D] bg-[#0E1116]">
        <div className="max-w-7xl mx-auto px-4 sm:px-6 py-3.5 flex flex-wrap md:flex-nowrap items-center justify-between gap-4 md:gap-8">
          <a
            href="#overview"
            onClick={(e) => {
              e.preventDefault();
              setActiveTab('overview');
            }}
            className="text-lg font-bold tracking-tight text-[#E6EDF3] whitespace-nowrap shrink-0"
          >
            PulseBridge
          </a>

          <nav className="order-3 md:order-2 w-full md:w-auto flex flex-wrap items-center gap-x-5 gap-y-2 border-t border-[#1D2430] pt-2.5 md:border-t-0 md:pt-0">
            {(
              [
                ['overview', 'Overview'],
                ['install', 'Build & Install'],
                ['protocol', 'Protocol Inspector'],
                ['sources', 'Source Browser'],
              ] as const
            ).map(([id, label]) => (
              <button
                key={id}
                type="button"
                onClick={() => setActiveTab(id)}
                className={`text-sm font-medium whitespace-nowrap shrink-0 transition-colors pb-0.5 ${
                  activeTab === id
                    ? 'text-[#10B981] border-b border-[#10B981]'
                    : 'text-[#8B949E] hover:text-[#E6EDF3]'
                }`}
              >
                {label}
              </button>
            ))}
          </nav>

          <button
            type="button"
            onClick={() => setActiveTab('install')}
            className="order-2 md:order-3 px-4 py-2 text-xs font-semibold bg-[#065F46] hover:bg-[#047857] text-white rounded-md whitespace-nowrap shrink-0 transition-colors"
          >
            Device Setup
          </button>
        </div>
      </header>

      <main className="flex-1 max-w-7xl w-full mx-auto px-6 py-8">
        {activeTab === 'overview' && (
          <div className="space-y-8">
            <section className="grid grid-cols-1 lg:grid-cols-12 gap-6 items-stretch">
              <div className="lg:col-span-7 bg-[#151A22] border border-[#26303D] rounded-lg p-6 flex flex-col justify-between space-y-6">
                <div className="space-y-3">
                  <div className="text-xs text-[#8B949E]">
                    Windows 11 x64 · Infinix Note 40 5G · Local Wi-Fi &amp; USB ADB
                  </div>
                  <h1 className="text-2xl sm:text-3xl font-bold text-[#E6EDF3] text-balance">
                    Native Low-Latency Windows-to-Android Audio Streaming
                  </h1>
                  <p className="text-sm text-[#8B949E] leading-relaxed">
                    PulseBridge consists of two native applications sharing a fixed 44-byte binary UDP protocol (<code className="text-[#E6EDF3]">PBA1</code>): a .NET 10 WPF desktop sender using event-driven WASAPI loopback and a Kotlin Jetpack Compose Android receiver driving <code className="text-[#E6EDF3]">AudioTrack</code> in <code className="text-[#E6EDF3]">MODE_STREAM</code> low-latency mode.
                  </p>
                </div>

                <div className="flex flex-wrap items-center gap-3">
                  <button
                    type="button"
                    onClick={() => setActiveTab('install')}
                    className="px-4 py-2 text-sm font-semibold bg-[#065F46] hover:bg-[#047857] text-white rounded-md whitespace-nowrap shrink-0"
                  >
                    Build &amp; Install to Device
                  </button>
                  <button
                    type="button"
                    onClick={() => setActiveTab('sources')}
                    className="px-4 py-2 text-sm font-medium bg-[#1B222C] hover:bg-[#232B36] border border-[#26303D] text-[#E6EDF3] rounded-md whitespace-nowrap shrink-0"
                  >
                    Browse Native Source
                  </button>
                </div>
              </div>

              <div className="lg:col-span-5 bg-[#151A22] border border-[#26303D] rounded-lg p-6 flex flex-col justify-between space-y-4">
                <h2 className="text-base font-semibold text-[#E6EDF3]">
                  Pipeline Architecture
                </h2>
                <div className="divide-y divide-[#26303D] text-xs">
                  <div className="py-2.5 flex items-center justify-between gap-4">
                    <span className="text-[#8B949E]">Windows Capture</span>
                    <span className="font-mono text-[#E6EDF3]">WASAPI Loopback · MMCSS Pro Audio</span>
                  </div>
                  <div className="py-2.5 flex items-center justify-between gap-4">
                    <span className="text-[#8B949E]">Audio Stream</span>
                    <span className="font-mono text-[#E6EDF3]">48,000 Hz · Stereo · PCM16 LE</span>
                  </div>
                  <div className="py-2.5 flex items-center justify-between gap-4">
                    <span className="text-[#8B949E]">Packet Cadence</span>
                    <span className="font-mono text-[#E6EDF3]">5 ms · 240 frames · 1,004 B UDP</span>
                  </div>
                  <div className="py-2.5 flex items-center justify-between gap-4">
                    <span className="text-[#8B949E]">Android Playback</span>
                    <span className="font-mono text-[#E6EDF3]">AudioTrack STREAM · 15 ms Jitter</span>
                  </div>
                  <div className="py-2.5 flex items-center justify-between gap-4">
                    <span className="text-[#8B949E]">Default Ports</span>
                    <span className="font-mono text-[#10B981]">UDP 39200 / USB TCP 39201</span>
                  </div>
                </div>
              </div>
            </section>

            <section className="grid grid-cols-1 md:grid-cols-2 gap-6">
              <div className="bg-[#151A22] border border-[#26303D] rounded-lg p-5 space-y-2">
                <div className="text-xs text-[#8B949E]">Deliverable A · PulseBridge/windows/</div>
                <h3 className="text-base font-semibold text-[#E6EDF3]">
                  Windows Sender (PulseBridge.exe)
                </h3>
                <p className="text-xs text-[#8B949E] leading-relaxed">
                  Enumerates active WASAPI render endpoints, converts/resamples mix formats to 48 kHz PCM16 without blocking the capture thread, bounds backlog in a lock-free SPSC ring buffer, includes a 1 kHz test-tone generator, and runs in the Windows system tray.
                </p>
              </div>

              <div className="bg-[#151A22] border border-[#26303D] rounded-lg p-5 space-y-2">
                <div className="text-xs text-[#8B949E]">Deliverable B · PulseBridge/android/</div>
                <h3 className="text-base font-semibold text-[#E6EDF3]">
                  Android Receiver (com.pulsebridge.android)
                </h3>
                <p className="text-xs text-[#8B949E] leading-relaxed">
                  Jetpack Compose Material 3 receiver backed by a foreground <code className="text-[#E6EDF3]">mediaPlayback</code> service, <code className="text-[#E6EDF3]">AudioDeviceCallback</code> route detection with Bluetooth latency warning, preallocated circular jitter buffer with fade PLC, and <code className="text-[#E6EDF3]">AudioTrack</code> underrun monitoring.
                </p>
              </div>
            </section>
          </div>
        )}

        {activeTab === 'install' && <BuildInstallGuide />}
        {activeTab === 'protocol' && <ProtocolInspector />}
        {activeTab === 'sources' && <SourceBrowser />}
      </main>
    </div>
  );
}
