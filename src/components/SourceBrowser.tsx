import { useEffect, useMemo, useState } from 'react';
import { Check, Copy, Download } from 'lucide-react';

const rawModules = import.meta.glob<string>(
  [
    '/PulseBridge/windows/PulseBridge.Core/**/*.{cs,csproj}',
    '/PulseBridge/windows/PulseBridge.Windows/**/*.{cs,xaml,csproj}',
    '/PulseBridge/windows/*.{sln,ps1}',
    '/PulseBridge/linux/PulseBridge.Linux/**/*.{cs,axaml,csproj}',
    '/PulseBridge/linux/*.{sln,sh}',
    '/PulseBridge/android/app/src/**/*.{kt,kts,xml,pro}',
    '/PulseBridge/android/app/proguard-rules.pro',
    '/PulseBridge/android/*.{gradle,kts,properties,ps1}',
    '/PulseBridge/android/gradle/wrapper/gradle-wrapper.properties',
    '/PulseBridge/protocol/**/*.md',
    '/PulseBridge/tests/**/*.{cs,ts}',
    '/PulseBridge/README.md',
  ],
  { query: '?raw', import: 'default' }
);

export function SourceBrowser() {
  const filePaths = useMemo(() => Object.keys(rawModules).sort(), []);
  const [filter, setFilter] = useState<'all' | 'windows' | 'linux' | 'android' | 'protocol' | 'tests'>('all');
  const [search, setSearch] = useState('');
  const [selectedPath, setSelectedPath] = useState<string>(
    filePaths.find((p) => p.endsWith('PULSEBRIDGE_PROTOCOL.md')) ?? filePaths[0] ?? ''
  );
  const [content, setContent] = useState<string>('');
  const [loading, setLoading] = useState<boolean>(false);
  const [copied, setCopied] = useState<boolean>(false);

  const visiblePaths = useMemo(() => {
    return filePaths.filter((p) => {
      if (filter === 'windows' && !p.startsWith('/PulseBridge/windows/')) return false;
      if (filter === 'linux' && !p.startsWith('/PulseBridge/linux/')) return false;
      if (filter === 'android' && !p.startsWith('/PulseBridge/android/')) return false;
      if (filter === 'protocol' && !p.startsWith('/PulseBridge/protocol/') && !p.endsWith('/README.md')) return false;
      if (filter === 'tests' && !p.startsWith('/PulseBridge/tests/')) return false;
      if (search.trim() && !p.toLowerCase().includes(search.trim().toLowerCase())) return false;
      return true;
    });
  }, [filePaths, filter, search]);

  useEffect(() => {
    let cancelled = false;
    if (!selectedPath || !rawModules[selectedPath]) return;
    setLoading(true);
    rawModules[selectedPath]()
      .then((text) => {
        if (!cancelled) {
          setContent(text);
          setLoading(false);
        }
      })
      .catch(() => {
        if (!cancelled) {
          setContent('Unable to read file contents.');
          setLoading(false);
        }
      });
    return () => {
      cancelled = true;
    };
  }, [selectedPath]);

  const handleCopy = async () => {
    if (!content) return;
    await navigator.clipboard.writeText(content);
    setCopied(true);
    setTimeout(() => setCopied(false), 1800);
  };

  const handleDownloadFile = () => {
    if (!content || !selectedPath) return;
    const fileName = selectedPath.split('/').pop() ?? 'file.txt';
    const blob = new Blob([content], { type: 'text/plain;charset=utf-8' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = fileName;
    a.click();
    URL.revokeObjectURL(url);
  };

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div className="flex items-center gap-1 p-1 bg-[#151A22] border border-[#26303D] rounded-lg">
          {(
            [
              ['all', 'All Files'],
              ['windows', 'Windows'],
              ['linux', 'Linux'],
              ['android', 'Android'],
              ['protocol', 'Protocol'],
              ['tests', 'Tests'],
            ] as const
          ).map(([id, label]) => (
            <button
              key={id}
              type="button"
              onClick={() => setFilter(id)}
              className={`px-3 py-1.5 text-xs font-medium rounded-md whitespace-nowrap shrink-0 transition-colors ${
                filter === id
                  ? 'bg-[#232B36] text-[#E6EDF3]'
                  : 'text-[#8B949E] hover:text-[#E6EDF3]'
              }`}
            >
              {label}
            </button>
          ))}
        </div>

        <input
          type="search"
          value={search}
          onChange={(e) => setSearch(e.target.value)}
          placeholder="Filter by file path..."
          aria-label="Filter source files by path"
          className="w-full sm:w-64 bg-[#151A22] border border-[#26303D] rounded-md px-3 py-2 text-xs text-[#E6EDF3] placeholder:text-[#8B949E]"
        />
      </div>

      <div className="grid grid-cols-1 lg:grid-cols-12 gap-4">
        <div className="lg:col-span-4 bg-[#151A22] border border-[#26303D] rounded-lg p-3 max-h-[540px] overflow-y-auto">
          <div className="text-xs text-[#8B949E] px-2 pb-2 border-b border-[#26303D]">
            {visiblePaths.length} native files
          </div>
          {visiblePaths.length === 0 ? (
            <div className="p-4 text-xs text-[#8B949E]">No files match the current filter.</div>
          ) : (
            <ul className="mt-2 space-y-1">
              {visiblePaths.map((p) => {
                const active = p === selectedPath;
                const rel = p.replace('/PulseBridge/', '');
                const lastSlash = rel.lastIndexOf('/');
                const fileName = lastSlash >= 0 ? rel.slice(lastSlash + 1) : rel;
                const dirName = lastSlash >= 0
                  ? rel.slice(0, lastSlash).replace('android/app/src/main/java/com/pulsebridge/android', 'android/.../pulsebridge')
                  : 'root';
                return (
                  <li key={p}>
                    <button
                      type="button"
                      onClick={() => setSelectedPath(p)}
                      className={`w-full text-left px-2.5 py-2 rounded-md transition-colors ${
                        active
                          ? 'bg-[#065F46]/40 text-[#E6EDF3] border border-[#10B981]/50'
                          : 'text-[#8B949E] hover:text-[#E6EDF3] hover:bg-[#1B222C]'
                      }`}
                      title={rel}
                    >
                      <div className="text-xs font-mono text-[#E6EDF3] truncate">{fileName}</div>
                      <div className="text-[11px] font-mono text-[#8B949E] truncate">{dirName}</div>
                    </button>
                  </li>
                );
              })}
            </ul>
          )}
        </div>

        <div className="lg:col-span-8 bg-[#151A22] border border-[#26303D] rounded-lg flex flex-col max-h-[540px]">
          <div className="flex items-center justify-between gap-3 px-4 py-3 border-b border-[#26303D]">
            <span className="text-xs font-mono text-[#E6EDF3] truncate">
              {selectedPath.replace('/PulseBridge/', '')}
            </span>
            <div className="flex items-center gap-2 shrink-0">
              <button
                type="button"
                onClick={handleCopy}
                className="inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-medium bg-[#1B222C] hover:bg-[#232B36] border border-[#26303D] rounded-md text-[#E6EDF3] whitespace-nowrap shrink-0"
              >
                {copied ? <Check className="w-3.5 h-3.5 text-[#10B981]" /> : <Copy className="w-3.5 h-3.5" />}
                <span>{copied ? 'Copied' : 'Copy'}</span>
              </button>
              <button
                type="button"
                onClick={handleDownloadFile}
                className="inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-medium bg-[#065F46] hover:bg-[#047857] rounded-md text-white whitespace-nowrap shrink-0"
              >
                <Download className="w-3.5 h-3.5" />
                <span>Download</span>
              </button>
            </div>
          </div>

          <pre className="p-4 text-xs font-mono text-[#E6EDF3] overflow-auto flex-1 leading-relaxed">
            {loading ? 'Loading source file...' : content}
          </pre>
        </div>
      </div>
    </div>
  );
}
