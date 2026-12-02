# /deploy — Prose has no hosted deploy; use /redeploy

Azure is fully decommissioned (MAT-T297): there is no `prose` App Service, no Azure SQL, and no
CI/CD pipeline left to fire. Prose's own `.github/workflows/azure-deploy.yml` (the three-stage
build → migrate → deploy pipeline this command used to shim into via MindAttic.Deploy) was removed
(PRS-T1136). Prose's data is local LocalDB only, and its audio lives on local disk via
MindAttic.Storage, not Azure Blob Storage (PRS-T1408). There is nothing left to push to and nothing
left to run `npm run deploy -- --app prose` against.

`MindAttic.Deploy/projects.json` (sibling repo at `D:\Projects\MindAttic\MindAttic.Deploy`) still
carries a `prose` app profile naming that now-deleted workflow (`disabled: false` as of
2026-12-02) — that file lives in a different repo and is stale; fixing it is out of scope for this
command and is tracked separately.

What "deploy Prose" means today is republishing the three local desktop apps (Hub, Writer,
Launcher). That is **`/redeploy`** — see `.agent/commands/redeploy.md` and run that instead.
