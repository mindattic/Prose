import { defineContract, t } from '@mindattic/electron-bridge/contract';

// The Prose Electron contract (PRS-T1549, docs/SPEC.md section 9). One namespace per area: hub here; writer, read,
// wiki, texts, discuss, findings, ledger, speech, observer, codex and kdp are added by the tickets split from
// PRS-T1549. `npm run build` writes the C# into src/Prose.Hub/Bridge/Generated (Prose.Contract.g.cs records and
// constants, Prose.Methods.g.cs IProseMethods), which the Hub implements in Hosting/ProseBridgeMethods.cs.
// Framing, hello, tokens, snapshot/patch and resume are the kit's, not declared here.

const none = () => t.object({});

const hubHealth = t
  .object({
    status: t.enum(['ok', 'unhealthy']).named('HubHealthStatus'),
    reason: t.nullable(t.string().describe('db_unreachable or db_error when unhealthy.')),
    detail: t.nullable(t.string()),
    checkedAt: t.string().describe('ISO 8601 UTC time.'),
  })
  .describe("hub.health's result: the same fail-closed contract as GET /api/health; ok means the Hub can reach its database.")
  .named('HubHealth');

export default defineContract({
  name: 'Prose',
  namespace: 'Prose.Hub.Bridge.Generated',
  methods: {
    'hub.health': {
      params: none(),
      result: hubHealth,
      description: 'Checks the database the way /api/health does and records the result in the hub slice.',
    },
    'hub.info': {
      params: none(),
      result: t
        .object({
          app: t.string(),
          host: t.string(),
          pid: t.integer(),
          build: t.nullable(t.string()),
          startedAt: t.string().describe('ISO 8601 UTC time.'),
          baseUrl: t.string(),
          bridge: t.string(),
        })
        .named('HubInfo'),
      description: 'Which Hub answered: process, build, start time and addresses.',
    },
    'hub.stop': {
      params: none(),
      result: t.object({ stopping: t.boolean() }).named('HubStopResult'),
      description: 'Stops the Hub, as the tray does: the answer goes out first, then every session is closed.',
    },
  },
  state: {
    hub: t
      .object({
        status: t.enum(['starting', 'running', 'stopping']).named('HubStatus'),
        pid: t.integer(),
        build: t.nullable(t.string()),
        startedAt: t.string().describe('ISO 8601 UTC time.'),
        baseUrl: t.string(),
        health: t.nullable(hubHealth),
      })
      .describe('The hub slice: whether the Hub is starting, running or stopping, which process and build it is, and the last health check.')
      .named('HubState'),
  },
});
