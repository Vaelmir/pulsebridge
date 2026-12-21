import { useState } from 'react';
import { Check, Copy } from 'lucide-react';

interface CommandBlockProps {
  title: string;
  description: string;
  command: string;
}

function CommandBlock({ title, description, command }: CommandBlockProps) {
  const [copied, setCopied] = useState(false);

  const onCopy = async () => {
    await navigator.clipboard.writeText(command);
    setCopied(true);
    setTimeout(() => setCopied(false), 1800);
  };

  return (
    <div className="bg-[#151A22] border border-[#26303D] rounded-lg p-5 space-y-3">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h3 className="text-sm font-semibold text-[#E6EDF3]">{title}</h3>
          <p className="text-xs text-[#8B949E] mt-1">{description}</p>
        </div>
        <button
          type="button"
          onClick={onCopy}
          className="inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-medium bg-[#1B222C] hover:bg-[#232B36] border border-[#26303D] rounded-md text-[#E6EDF3] whitespace-nowrap shrink-0"
        >
          {copied ? <Check className="w-3.5 h-3.5 text-[#10B981]" /> : <Copy className="w-3.5 h-3.5" />}
          <span>{copied ? 'Copied' : 'Copy Command'}</span>
        </button>
      </div>
      <pre className="bg-[#0E1116] border border-[#26303D] rounded-md p-3 text-xs font-mono text-[#10B981] overflow-x-auto">
        {command}
      </pre>
    </div>
  );
}

export function BuildInstallGuide() {
  return (
    <div className="space-y-6">
      <div className="bg-[#151A22] border border-[#26303D] rounded-lg p-5 space-y-2">
        <h2 className="text-base font-semibold text-[#E6EDF3]">
          Environment & Device Installation Notice
        </h2>
        <p className="text-sm text-[#8B949E] leading-relaxed">
          PulseBridge targets native Windows 11 x64 (.NET 10 WPF + NAudio WASAPI), native Linux x64 (.NET 10 Avalonia + PulseAudio/PipeWire monitor capture), and native Android 14+ (Kotlin + Jetpack Compose + AudioTrack). The native toolchains were installed and verified in this workspace on Windows 11 and Linux (PipeWire 1.6), and the debug APK was installed on a connected Infinix X6852 where Wi-Fi streaming and <code>AudioTrack</code> playback were exercised. On a clean machine, install .NET 10 SDK, JDK 17, and Android SDK Platform 35 / Build-Tools 35.0.0, then use the commands below.
        </p>
      </div>

      <div className="grid grid-cols-1 lg:grid-cols-2 gap-6">
        <CommandBlock
          title="1. Build Windows Self-Contained Executable"
          description="Compiles PulseBridge.Windows as a single-file x64 executable in PulseBridge/dist/windows/PulseBridge.exe."
          command={`cd PulseBridge\\windows
.\build-windows.ps1
.\publish-windows.ps1`}
        />

        <CommandBlock
          title="2. Build Linux Self-Contained Executable"
          description="build-linux.sh compiles and runs the C# protocol tests; publish-linux.sh produces the single-file x64 executable in PulseBridge/dist/linux/PulseBridge. Requires a PulseAudio or PipeWire (pipewire-pulse) audio server."
          command={`cd PulseBridge/linux
./build-linux.sh
./publish-linux.sh`}
        />

        <CommandBlock
          title="3. Build Android Debug APK"
          description="Requires JDK 17 and Android SDK (API 35). The repo includes the Gradle wrapper; generates PulseBridge/dist/android/PulseBridge-debug.apk and runs JVM unit tests."
          command={`cd PulseBridge\\android
 .\\build-android.ps1`}
        />

        <CommandBlock
          title="4. Install APK to Infinix Note 40 5G via ADB"
          description="Connect your phone with USB Debugging enabled and install the compiled APK."
          command={`adb devices
adb install -r PulseBridge\\dist\\android\\PulseBridge-debug.apk`}
        />

        <CommandBlock
          title="5. Allow UDP Port 39200 (Windows / Linux firewalls)"
          description="Windows: run in an elevated Administrator PowerShell. Linux: allow inbound UDP 39200 in ufw/firewalld so Android discovery and audio packets are permitted on your LAN."
          command={`# Windows (Administrator PowerShell)
netsh advfirewall firewall add rule name="PulseBridge UDP 39200" dir=in action=allow protocol=UDP localport=39200 profile=private

# Linux (ufw)
sudo ufw allow 39200/udp

# Linux (firewalld)
sudo firewall-cmd --permanent --add-port=39200/udp && sudo firewall-cmd --reload`}
        />

        <CommandBlock
          title="6. Verify the Build"
          description="Runs the TypeScript protocol/integration tests, C# xUnit tests, and Android JVM unit tests."
          command={`npm test
dotnet test PulseBridge\\tests\\protocol-tests\\PulseBridge.Tests\\PulseBridge.Tests.csproj
cd PulseBridge\\android
.\\gradlew.bat :app:testDebugUnitTest`}
        />
      </div>
    </div>
  );
}