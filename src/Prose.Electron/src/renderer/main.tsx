import "@mindattic/electron-react/styles.css";
import "@mindattic/electron-shell/styles.css";
import { defineApp, mountApp } from "@mindattic/electron-shell";
import contract from "../../contract";

// The windows and their pages come with PRS-T1556; until then the window shows the kit's own Settings page.
const app = defineApp({ name: "Prose", pages: [] });

mountApp(app, "#root", {
  contract,
  role: "electron",
  // Main has no connection to the Hub until PRS-T1555; remove this line there.
  bridge: false,
});
