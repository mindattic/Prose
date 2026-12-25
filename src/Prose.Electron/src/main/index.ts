import { createApp } from "@mindattic/electron-main";
import { createLaunchHost, LAUNCH_BACKEND } from "./launch";

// No `backend` on purpose: this app never starts, stops or restarts the Hub yet, and quitting it must never stop the
// Hub, which the writer, the CLI and the MCP server share. The kit's `backend` option starts a Hub when it finds none,
// restarts one that dies and, on quit, shuts down and then kills even a Hub it only found running, unless
// `outlivesUi: true`. Finding and starting the Hub is PRS-T1555 (hub.ts beside this file).
void createApp({
  name: "prose",
  title: "Prose",
  logName: "Prose",
  backends: { [LAUNCH_BACKEND]: { endpoint: createLaunchHost().endpoint() } },
});
