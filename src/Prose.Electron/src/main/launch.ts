import { spawn } from "node:child_process";
import { existsSync, readFileSync, statSync } from "node:fs";
import { join } from "node:path";
import { BridgeError } from "@mindattic/electron-bridge";
import type { ResultOf } from "@mindattic/electron-bridge/contract";
import { createNodeHost, type NodeHost } from "@mindattic/electron-bridge/node";
import { shell } from "electron";
import type contract from "../../contract";

type Contract = typeof contract;
type LaunchMethod = "launch.kdpPublish" | "launch.cli" | "launch.browser";

/** The backend name the renderer reaches these methods by: `ipcTransport(LAUNCH_BACKEND)`. */
export const LAUNCH_BACKEND = "desktop";

const HUB_URL = "http://127.0.0.1:5900";
const REPO_DIR = "D:\\Projects\\MindAttic\\Prose";

export interface LaunchHostOptions {
  /** Resolves once the Hub answers, or throws with a message for the user. Default: checks it, and never starts it. */
  readonly ensureHub?: () => Promise<void>;
}

/**
 * The launch.* methods of the Prose contract, answered in Main because they start desktop programs. None takes a
 * parameter: Main works out every path and address, so the page can never choose what runs. Ports OpenKdp, OpenCli and
 * OpenHubDashboard from src/Prose.Launcher/MainWindow.xaml.cs.
 */
export function createLaunchHost({ ensureHub = requireHub }: LaunchHostOptions = {}): NodeHost {
  const host = createNodeHost({ name: "Prose.Desktop" });
  const map = (method: LaunchMethod, open: () => Promise<void>): void => {
    host.mapMethod<Record<string, never>, ResultOf<Contract, LaunchMethod>>(method, async () => {
      await ensureHub();
      await open();
      return { ok: true };
    });
  };
  map("launch.kdpPublish", openKdpPublish);
  map("launch.cli", openCli);
  map("launch.browser", () => shell.openExternal(`${HUB_URL}/app`));
  return host;
}

/** /api/health answers 503 when the database is unreachable, so only a 200 means the Hub is usable. */
async function requireHub(): Promise<void> {
  const healthy = await fetch(`${HUB_URL}/api/health`, { signal: AbortSignal.timeout(3000) }).then(
    (response) => response.ok,
    () => false,
  );
  if (!healthy) throw new BridgeError("hostUnavailable", `Prose Hub is not answering on ${HUB_URL}.`);
}

/** KdpPublish has its own repo and deploy: the one Release copy at `<Release folder>\KdpPublish`. */
async function openKdpPublish(): Promise<void> {
  const folder = join(releaseFolder(), "KdpPublish");
  const target = join(folder, "KdpPublish.exe");
  if (!isFile(target)) {
    throw new BridgeError(
      "notFound",
      `KdpPublish is not deployed in ${folder}. Deploy it from the KdpPublish repo (/release).`,
    );
  }
  // Shell-executed like the old Launcher, with the program's own folder as its working directory.
  const failure = await shell.openPath(target);
  if (failure) throw new BridgeError("internal", `KdpPublish did not start: ${failure}`);
}

/** Claude Code in the Prose repo: in Windows Terminal when it is installed, a plain PowerShell window otherwise. */
async function openCli(): Promise<void> {
  if (!existsSync(REPO_DIR)) throw new BridgeError("notFound", `${REPO_DIR} does not exist.`);
  try {
    await start("wt.exe", ["-d", REPO_DIR, "claude"]);
  } catch {
    try {
      // `start` gives PowerShell a console of its own. Spawned directly it gets none from a windowed app and exits.
      await start("cmd.exe", ["/d", "/c", "start", "", "powershell.exe", "-NoExit", "-Command", "claude"]);
    } catch (error) {
      throw new BridgeError("internal", `Claude Code did not start: ${String(error)}`, { cause: error });
    }
  }
}

/** Starts a program that outlives this app; rejects when Windows cannot start it. */
function start(file: string, args: readonly string[]): Promise<void> {
  return new Promise((resolve, reject) => {
    const child = spawn(file, args, { cwd: REPO_DIR, detached: true, stdio: "ignore" });
    child.once("error", reject);
    child.once("spawn", () => {
      child.unref();
      resolve();
    });
  });
}

/**
 * The machine's Release folder (MAT-T550): MINDATTIC_RELEASE, else setup.json's ReleaseFolder, else
 * `<Temp folder>\Apps` (MINDATTIC_TEMP, else setup.json's TempFolder, else R:\), the same chain as the workspace's
 * paths.ps1.
 */
export function releaseFolder(env: NodeJS.ProcessEnv = process.env): string {
  if (env.MINDATTIC_RELEASE?.trim()) return env.MINDATTIC_RELEASE;
  const setup = readSetup(env.LOCALAPPDATA);
  if (setup.ReleaseFolder) return setup.ReleaseFolder;
  const temp = env.MINDATTIC_TEMP?.trim() ? env.MINDATTIC_TEMP : setup.TempFolder;
  return join(temp?.trim() ? temp : "R:\\", "Apps");
}

/** setup.json's two folders; a missing or unreadable file, or a value that is not text, counts as not set. */
function readSetup(localAppData: string | undefined): { ReleaseFolder?: string; TempFolder?: string } {
  if (!localAppData) return {};
  try {
    const text = readFileSync(join(localAppData, "MindAttic", "Setup", "setup.json"), "utf8");
    const setup = JSON.parse(text.replace(/^\uFEFF/, "")) as Record<string, unknown> | null;
    const folder = (name: string) => {
      const value = setup?.[name];
      return typeof value === "string" ? { [name]: value } : {};
    };
    return { ...folder("ReleaseFolder"), ...folder("TempFolder") };
  } catch {
    return {};
  }
}

function isFile(path: string): boolean {
  return statSync(path, { throwIfNoEntry: false })?.isFile() ?? false;
}
