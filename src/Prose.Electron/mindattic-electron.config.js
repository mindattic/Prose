import { fileURLToPath } from "node:url";

const folder = (path) => fileURLToPath(new URL(path, import.meta.url));

/**
 * Options for `mindattic-electron` (build, dev, release); everything left out is the kit's default, the version
 * included: the repo's <Version> or vN tag.
 */
export default {
  appName: "Prose",
  main: { bundle: [/^@mindattic\//] },
  renderer: {
    config: {
      // The contract is read from the folder beside this one: it imports this app's Bridge, not the one installed
      // there for the C# generator, and the dev server may serve it.
      resolve: { dedupe: ["@mindattic/electron-bridge"] },
      server: { fs: { allow: [folder("."), folder("../Prose.Electron.Contract")] } },
    },
  },
  builder: {
    appId: "com.mindattic.prose.electron",
    icon: "../../assets/prose-hub.ico",
    config: { productName: "Prose.Electron", executableName: "Prose.Electron" },
  },
};
