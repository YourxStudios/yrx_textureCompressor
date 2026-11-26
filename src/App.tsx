import { useEffect, useMemo, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";
import { open } from "@tauri-apps/plugin-dialog";
import { Button } from "./components/ui/button";
import { Card } from "./components/ui/card";
import { Progress } from "./components/ui/progress";
import {
  Activity,
  ArrowUpRight,
  Check,
  CheckCircle2,
  CircleAlert,
  Clock3,
  FileImage,
  Folder,
  FolderOpen,
  Gauge,
  LoaderCircle,
  PackageCheck,
  Play,
  ScanSearch,
  Sparkles,
  TerminalSquare,
  X,
} from "lucide-react";

type RunState = "idle" | "running" | "completed" | "cancelled" | "failed";

type WorkerEvent = {
  type: string;
  level?: string;
  message?: string;
  file?: string;
  texture?: string;
  totalFiles?: number;
  processedFiles?: number;
  convertedFiles?: number;
  convertedTextures?: number;
  skippedTextures?: number;
  failedFiles?: number;
  elapsedMilliseconds?: number;
  cancelled?: boolean;
  outputFolder?: string;
  exception?: string;
};

type LogEntry = {
  id: number;
  time: string;
  message: string;
  level: string;
};

const initialStats = {
  totalFiles: 0,
  processedFiles: 0,
  convertedFiles: 0,
  convertedTextures: 0,
  skippedTextures: 0,
  failedFiles: 0,
};

function formatDuration(seconds: number) {
  if (!Number.isFinite(seconds) || seconds < 0) return "—";
  const total = Math.floor(seconds);
  const hours = Math.floor(total / 3600);
  const minutes = Math.floor((total % 3600) / 60);
  const remainder = total % 60;
  if (hours > 0) return `${hours}h ${minutes}m`;
  if (minutes > 0) return `${minutes}m ${remainder}s`;
  return `${remainder}s`;
}

function App() {
  const [inputFolder, setInputFolder] = useState("");
  const [outputFolder, setOutputFolder] = useState("");
  const [runState, setRunState] = useState<RunState>("idle");
  const [stats, setStats] = useState(initialStats);
  const [currentFile, setCurrentFile] = useState("");
  const [logs, setLogs] = useState<LogEntry[]>([]);
  const [startedAt, setStartedAt] = useState<number | null>(null);
  const [finishedElapsedSeconds, setFinishedElapsedSeconds] = useState(0);
  const [now, setNow] = useState(Date.now());

  const elapsedSeconds =
    startedAt === null ? finishedElapsedSeconds : (now - startedAt) / 1000;
  const remainingFiles = Math.max(0, stats.totalFiles - stats.processedFiles);
  const estimatedSeconds =
    stats.processedFiles > 0 && remainingFiles > 0
      ? (elapsedSeconds / stats.processedFiles) * remainingFiles
      : 0;
  const progress =
    stats.totalFiles > 0
      ? Math.min(100, (stats.processedFiles / stats.totalFiles) * 100)
      : 0;

  const statusLabel = useMemo(() => {
    if (runState === "running") return "Optimizing assets";
    if (runState === "completed") return "Optimization complete";
    if (runState === "cancelled") return "Run cancelled";
    if (runState === "failed") return "Run failed";
    return "Ready to optimize";
  }, [runState]);

  useEffect(() => {
    if (runState !== "running") return;
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [runState]);

  useEffect(() => {
    let unlisten: (() => void) | undefined;
    let alive = true;

    listen<WorkerEvent>("processing-event", ({ payload }) => {
      if (!alive) return;
      const event = payload;
      if (event.message) {
        setLogs((current) =>
          [
            ...current,
            {
              id: Date.now() + Math.random(),
              time: new Date().toLocaleTimeString([], {
                hour: "2-digit",
                minute: "2-digit",
                second: "2-digit",
              }),
              message: event.message!,
              level: event.level ?? "info",
            },
          ].slice(-400),
        );
      }

      if (event.type === "scanComplete") {
        setStats((current) => ({ ...current, totalFiles: event.totalFiles ?? 0 }));
      } else if (event.type === "fileStarted") {
        setCurrentFile(event.file ?? "");
      } else if (event.type === "progress") {
        setStats((current) => ({
          ...current,
          totalFiles: event.totalFiles ?? current.totalFiles,
          processedFiles: event.processedFiles ?? current.processedFiles,
          convertedFiles: event.convertedFiles ?? current.convertedFiles,
          convertedTextures: event.convertedTextures ?? current.convertedTextures,
          skippedTextures: event.skippedTextures ?? current.skippedTextures,
          failedFiles: event.failedFiles ?? current.failedFiles,
        }));
      } else if (event.type === "completed") {
        setFinishedElapsedSeconds(
          event.elapsedMilliseconds === undefined
            ? 0
            : event.elapsedMilliseconds / 1000,
        );
        setStats((current) => ({
          ...current,
          totalFiles: event.totalFiles ?? current.totalFiles,
          processedFiles: event.processedFiles ?? current.processedFiles,
          convertedFiles: event.convertedFiles ?? current.convertedFiles,
          convertedTextures: event.convertedTextures ?? current.convertedTextures,
          skippedTextures: event.skippedTextures ?? current.skippedTextures,
          failedFiles: event.failedFiles ?? current.failedFiles,
        }));
        setRunState(event.cancelled ? "cancelled" : "completed");
        setStartedAt(null);
      } else if (event.type === "fatal") {
        setRunState("failed");
        setStartedAt(null);
      }
    })
      .then((stop) => {
        if (alive) unlisten = stop;
        else stop();
      })
      .catch((error) => {
        console.error("Could not subscribe to worker events:", error);
      });

    return () => {
      alive = false;
      unlisten?.();
    };
  }, []);

  async function chooseFolder(kind: "input" | "output") {
    try {
      const selected = await open({
        directory: true,
        multiple: false,
        title: kind === "input" ? "Select input asset folder" : "Select output folder",
      });
      if (typeof selected !== "string") return;
      if (kind === "input") setInputFolder(selected);
      else setOutputFolder(selected);
    } catch (error) {
      addLocalLog(`Folder picker failed: ${String(error)}`, "error");
    }
  }

  function addLocalLog(message: string, level = "info") {
    setLogs((current) =>
      [
        ...current,
        {
          id: Date.now() + Math.random(),
          time: new Date().toLocaleTimeString([], {
            hour: "2-digit",
            minute: "2-digit",
            second: "2-digit",
          }),
          message,
          level,
        },
      ].slice(-400),
    );
  }

  async function start() {
    if (!inputFolder || !outputFolder || runState === "running") return;
    setStats(initialStats);
    setCurrentFile("");
    setLogs([]);
    setFinishedElapsedSeconds(0);
    setStartedAt(Date.now());
    setNow(Date.now());
    setRunState("running");
    try {
      await invoke("start_processing", {
        inputFolder,
        outputFolder,
      });
    } catch (error) {
      setRunState("failed");
      setStartedAt(null);
      addLocalLog(`Could not start processing: ${String(error)}`, "error");
    }
  }

  async function cancel() {
    try {
      await invoke("cancel_processing");
      addLocalLog("Cancellation requested.", "warning");
    } catch (error) {
      addLocalLog(`Could not cancel processing: ${String(error)}`, "error");
    }
  }

  async function openOutput() {
    if (!outputFolder) return;
    try {
      await invoke("open_output_folder", { path: outputFolder });
    } catch (error) {
      addLocalLog(`Could not open output folder: ${String(error)}`, "error");
    }
  }

  const metrics = [
    { label: "Files processed", value: stats.processedFiles, icon: PackageCheck, tone: "mint", detail: `${stats.totalFiles.toLocaleString("en-US")} TOTAL IN QUEUE` },
    { label: "Remaining", value: remainingFiles, icon: ScanSearch, tone: "slate", detail: "AWAITING PROCESSING" },
    { label: "Files optimized", value: stats.convertedFiles, icon: Sparkles, tone: "mint", detail: "WITH TEXTURE CHANGES" },
    { label: "Textures optimized", value: stats.convertedTextures, icon: FileImage, tone: "mint", detail: "CONVERTED / RESIZED" },
    { label: "Textures skipped", value: stats.skippedTextures, icon: FileImage, tone: "slate", detail: "ALREADY OPTIMAL" },
    { label: "Failed files", value: stats.failedFiles, icon: CircleAlert, tone: "slate", detail: "COPIED TO FAILED" },
  ];

  return (
    <main className="app-shell min-h-screen antialiased">
      <header className="topbar">
        <div className="brand">
          <div className="brand-mark"><Sparkles size={17} strokeWidth={2.2} /></div>
          <div className="brand-copy">
            <span className="brand-name">YRX <span>TEXTURE</span></span>
            <span className="brand-subtitle">ASSET OPTIMIZER</span>
          </div>
        </div>
        <div className="topbar-right">
          <span className="version-pill">DESKTOP <span>v0.1</span></span>
          <span className={`system-indicator ${runState === "running" ? "active" : ""}`}>
            <i /> {runState === "running" ? "PROCESSING" : "SYSTEM READY"}
          </span>
        </div>
      </header>

      <section className="hero">
        <div className="hero-copy">
          <div className="eyebrow"><span className="eyebrow-line" /> TEXTURE PIPELINE <span className="eyebrow-index">/ 01</span></div>
          <h1>Optimize your<br /><em>world.</em></h1>
          <p>Reduce texture weight across your GTA V assets, without touching the geometry that brings them to life.</p>
        </div>
        <div className="hero-art" aria-hidden="true">
          <div className="art-ring ring-one" />
          <div className="art-ring ring-two" />
          <div className="art-ring ring-three" />
          <div className="art-cross cross-a" />
          <div className="art-cross cross-b" />
          <div className="art-center"><Gauge size={35} strokeWidth={1.2} /></div>
          <span className="art-tag tag-top">DDS / DXT5</span>
          <span className="art-tag tag-bottom">RSC7 · YTD</span>
          <span className="art-coord">34° 03' 08.4"N<br />118° 14' 37.2"W</span>
        </div>
        <div className="hero-footnote"><span>01</span> PRECISION TEXTURE OPTIMIZATION <i /></div>
      </section>

      <section className="workspace-grid">
        <Card className="panel paths-panel">
          <div className="panel-heading">
            <div className="section-index">01</div>
            <div>
              <h2>Workspace</h2>
              <p>Choose where to scan and where to save</p>
            </div>
            <FolderOpen className="panel-heading-icon" size={18} />
          </div>
          <div className="path-field">
            <div className="field-title"><span>INPUT FOLDER</span><span className="field-required">REQUIRED</span></div>
            <div className="path-control">
              <Folder size={16} className="path-icon" />
              <span className={inputFolder ? "path-value" : "path-placeholder"}>{inputFolder || "Select folder containing game assets..."}</span>
              <Button variant="outline" size="sm" className="browse-button" onClick={() => chooseFolder("input")} disabled={runState === "running"}>Browse <ArrowUpRight size={13} /></Button>
            </div>
            <div className="field-hint">Recursive scan · .ydr · .ydd · .yft · .ytd</div>
          </div>
          <div className="path-field">
            <div className="field-title"><span>OUTPUT FOLDER</span><span className="field-optional">ORIGINALS UNTOUCHED</span></div>
            <div className="path-control">
              <Folder size={16} className="path-icon output-icon" />
              <span className={outputFolder ? "path-value" : "path-placeholder"}>{outputFolder || "Select destination folder..."}</span>
              <Button variant="outline" size="sm" className="browse-button" onClick={() => chooseFolder("output")} disabled={runState === "running"}>Browse <ArrowUpRight size={13} /></Button>
            </div>
            <div className="field-hint">Directory structure preserved · failures isolated</div>
          </div>
        </Card>

        <Card className="panel status-panel">
          <div className="panel-heading">
            <div className="section-index">02</div>
            <div>
              <h2>Run status</h2>
              <p>Live processing overview</p>
            </div>
            <Activity className="panel-heading-icon" size={18} />
          </div>
          <div className="status-summary">
            <div className={`status-mark ${runState}`}>
              {runState === "running" ? <LoaderCircle className="spin" size={19} /> : runState === "failed" ? <CircleAlert size={18} /> : runState === "completed" ? <CheckCircle2 size={18} /> : <Check size={18} />}
            </div>
            <div className="status-copy">
              <strong>{statusLabel}</strong>
              <span>{runState === "running" ? "Working through the selected asset library" : "Select folders to begin a new run"}</span>
            </div>
            <span className="status-code">{runState === "running" ? "RUN / 01" : "IDLE / 00"}</span>
          </div>
          <div className="progress-meta">
            <span>OVERALL PROGRESS</span>
            <span><b>{Math.round(progress)}</b><small>%</small></span>
          </div>
          <Progress value={progress} />
          <div className="timing-row">
            <div><Clock3 size={14} /><span>ELAPSED</span><b>{formatDuration(elapsedSeconds)}</b></div>
            <div><Activity size={14} /><span>EST. REMAINING</span><b>{runState === "running" ? formatDuration(estimatedSeconds) : "—"}</b></div>
          </div>
        </Card>
      </section>

      <section className="metrics-grid">
        {metrics.map(({ label, value, icon: Icon, tone }, index) => (
          <div className="metric-card" key={label}>
            <div className="metric-top">
              <span>{label}</span>
              <Icon size={16} className={tone === "mint" ? "metric-icon mint" : "metric-icon"} />
            </div>
            <div className="metric-value">{value.toLocaleString("en-US")}<span className="metric-index">0{index + 1}</span></div>
            <div className="metric-bottom"><i className={tone === "mint" ? "dot mint" : "dot"} /> {metrics[index].detail}</div>
          </div>
        ))}
      </section>

      <Card className="panel activity-panel">
        <div className="activity-header">
          <div className="panel-heading compact">
            <div className="section-index">03</div>
            <div>
              <h2>Processing activity</h2>
              <p>Current file and live event stream</p>
            </div>
          </div>
          <div className="activity-tags">
            <span className="live-tag"><i className={runState === "running" ? "pulse" : ""} /> {runState === "running" ? "LIVE" : "STREAM"}</span>
            <span className="event-count">{logs.length.toString().padStart(3, "0")} EVENTS</span>
          </div>
        </div>
        <div className="current-file">
          <div className="current-file-icon"><FileImage size={16} /></div>
          <div className="current-file-copy">
            <span>CURRENT FILE</span>
            <strong title={currentFile}>{currentFile || "Waiting for processing..."}</strong>
          </div>
          {runState === "running" && <span className="processing-chip"><i /> PROCESSING</span>}
        </div>
        <div className="console">
          <div className="console-title"><TerminalSquare size={14} /><span>LIVE CONSOLE</span><span className="console-path">/ output / stream</span></div>
          <div className="console-body">
            {logs.length === 0 ? (
              <div className="console-empty"><span className="prompt-mark">&gt;</span> Waiting for a processing session<span className="cursor" /></div>
            ) : logs.slice(-90).map((entry) => (
              <div className={`console-line ${entry.level}`} key={entry.id}>
                <span className="console-time">{entry.time}</span>
                <span className="console-prompt">›</span>
                <span className="console-message">{entry.message}</span>
              </div>
            ))}
          </div>
        </div>
      </Card>

      <footer className="control-bar">
        <div className="control-note">
          <span className="control-check"><CheckCircle2 size={15} /></span>
          <div><strong>NON-DESTRUCTIVE BY DESIGN</strong><span>Source assets are never modified</span></div>
        </div>
        <div className="control-actions">
          <Button variant="outline" className="secondary-button" onClick={openOutput} disabled={!outputFolder}><FolderOpen size={15} /> Open output</Button>
          {runState === "running" ? (
            <Button variant="destructive" className="cancel-button" onClick={cancel}><X size={15} /> Cancel run</Button>
          ) : (
            <Button className="start-button" onClick={start} disabled={!inputFolder || !outputFolder}>
              <Play size={14} fill="currentColor" /> Start optimization
            </Button>
          )}
        </div>
      </footer>

      <div className="bottom-line"><span>YRX / TEXTURE COMPRESSOR</span><span>BUILT FOR THE LOS SANTOS ASSET PIPELINE <span className="bottom-accent">◆</span></span><span>© 2026</span></div>
    </main>
  );
}

export default App;
