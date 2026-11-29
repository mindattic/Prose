"""The MediaWiki API client every wiki sync here shares: log in, read pages, push only what changed, upload files,
delete and purge. prose2wiki.py (a Prose universe's wiki) and md2wiki.py (the MindAttic Docs wiki, MAT-T353) both
use it; it knows nothing about either's content.

The login is a Vault file %APPDATA%\\MindAttic\\Wiki\\<name>.json: {api, site, user, password}.
"""
from __future__ import annotations

import hashlib
import json
import sys
import time
from pathlib import Path


def sha1(data: bytes) -> str:
    return hashlib.sha1(data).hexdigest()


def size_label(n: int) -> str:
    return f"{n / 1048576:.1f} MB" if n >= 1048576 else f"{max(1, n // 1024)} KB"


class Wiki:
    def __init__(self, cred_path: Path, agent: str = "prose2wiki/1.0", tool: str = "prose2wiki"):
        import requests
        self.cred = json.loads(Path(cred_path).read_text(encoding="utf-8-sig"))  # a Vault file saved by PowerShell 5 has a BOM
        self.api = self.cred["api"]
        self.tool = tool
        self.s = requests.Session()
        self.s.headers["User-Agent"] = agent
        token = self.get(action="query", meta="tokens", type="login")["query"]["tokens"]["logintoken"]
        r = self.post(action="clientlogin", username=self.cred["user"], password=self.cred["password"],
                      logintoken=token, loginreturnurl=self.cred.get("site", self.api))
        if r.get("clientlogin", {}).get("status") != "PASS":
            sys.exit(f"login failed: {r.get('clientlogin', {}).get('status') or r.get('error', {}).get('code')}")
        self.csrf = self.get(action="query", meta="tokens")["query"]["tokens"]["csrftoken"]

    def get(self, **params):
        return self._call("get", params)

    def post(self, **data):
        return self._call("post", data)

    def _call(self, method, params):
        params = {**params, "format": "json", "formatversion": "2"}
        # A big edit goes as multipart: form-encoding can triple wikitext's size, and the mindattic.com host refuses
        # request bodies over about 1 MB (HTTP 413).
        big = method == "post" and sum(len(str(v)) for v in params.values()) > 200_000
        for attempt in range(6):
            try:
                if method == "get":
                    r = self.s.get(self.api, params=params, timeout=60)
                elif big:
                    r = self.s.post(self.api, files={k: (None, str(v)) for k, v in params.items()}, timeout=300)
                else:
                    r = self.s.post(self.api, data=params, timeout=120)
                if r.status_code == 413:
                    return {"error": {"code": "toolarge", "info": "HTTP 413: the host refused a request this big"}}
                if r.status_code in (429, 500, 502, 503, 504):
                    raise RuntimeError(f"HTTP {r.status_code}")
                body = r.json()
                if body.get("error", {}).get("code") in ("maxlag", "ratelimited"):
                    raise RuntimeError(body["error"]["code"])
                return body
            except Exception as e:  # network / host throttling: back off and retry
                wait = 2 ** attempt
                print(f"  retry in {wait}s: {e}", flush=True)
                time.sleep(wait)
        sys.exit("the wiki API kept failing")

    def current(self, titles: list[str]) -> dict[str, str]:
        found = {}
        for i in range(0, len(titles), 50):
            r = self.get(action="query", prop="revisions", rvprop="content", rvslots="main", titles="|".join(titles[i:i + 50]))
            for p in r.get("query", {}).get("pages", []):
                if not p.get("missing") and p.get("revisions"):
                    found[p["title"]] = p["revisions"][0]["slots"]["main"]["content"]
        return found

    def all_pages(self, namespace: int = 0) -> list[str]:
        """Every page title in a namespace (redirects included)."""
        titles, cont = [], {}
        while True:
            r = self.get(action="query", list="allpages", apnamespace=namespace, aplimit="max", **cont)
            titles += [p["title"] for p in r.get("query", {}).get("allpages", [])]
            if "continue" not in r:
                return titles
            cont = r["continue"]

    def sync_files(self, files: list[tuple[str, bytes, str]]):
        """Uploads each (name, content, description) whose content the wiki doesn't already hold."""
        live = {}
        names = [n for n, _, _ in files]
        for i in range(0, len(names), 50):
            r = self.get(action="query", prop="imageinfo", iiprop="sha1", titles="|".join(f"File:{n}" for n in names[i:i + 50]))
            for p in r.get("query", {}).get("pages", []):
                if p.get("imageinfo"):
                    live[p["title"][5:]] = p["imageinfo"][0]["sha1"]
            for n in r.get("query", {}).get("normalized", []):  # "File:x" -> "File:X"
                if n["to"][5:] in live:
                    live[n["from"][5:]] = live[n["to"][5:]]
        todo = [(n, d, desc) for n, d, desc in files if live.get(n) != sha1(d)]
        print(f"{len(todo)} of {len(files)} files changed since the last upload", flush=True)
        failed = 0
        for name, data, desc in todo:
            for attempt in range(4):
                try:
                    r = self.s.post(self.api, data={"action": "upload", "filename": name, "comment": self.tool,
                                                    "text": desc, "ignorewarnings": "1", "token": self.csrf,
                                                    "format": "json", "formatversion": "2"},
                                    files={"file": (name, data)}, timeout=600).json()
                    break
                except Exception as e:
                    print(f"  retry {name}: {e}", flush=True)
                    time.sleep(2 ** attempt)
            else:
                r = {"error": "network"}
            ok = r.get("upload", {}).get("result") == "Success"
            failed += not ok
            print(f"  {'uploaded' if ok else 'FAILED'} {name} ({size_label(len(data))})"
                  + ("" if ok else f": {r.get('error', r)}"), flush=True)
        if failed:
            print(f"  {failed} upload(s) failed", flush=True)
        return failed

    def delete(self, titles: list[str], reason: str):
        failed = 0
        for title in titles:
            r = self.post(action="delete", title=title, reason=reason, token=self.csrf)
            ok = "delete" in r or r.get("error", {}).get("code") == "missingtitle"
            failed += not ok
            print(f"  {'deleted' if ok else 'FAILED to delete'} {title}", flush=True)
        return failed

    def purge(self, titles: list[str], batch: int = 20, workers: int = 1):
        """Re-render pages and refresh their link tables: pages saved before the pages they link to still show those
        links red until purged (the wiki's own job queue gets there eventually, slowly, on shared hosting)."""
        from concurrent.futures import ThreadPoolExecutor
        chunks = [titles[i:i + batch] for i in range(0, len(titles), batch)]
        with ThreadPoolExecutor(max_workers=max(1, workers)) as pool:
            for n, _ in enumerate(pool.map(
                    lambda c: self.post(action="purge", titles="|".join(c), forcelinkupdate="1"), chunks), 1):
                if n % 50 == 0 or n == len(chunks):
                    print(f"  purged {min(n * batch, len(titles))}/{len(titles)}", flush=True)

    def push(self, pages: dict[str, str], summary: str, state_path: Path, delay: float, workers: int = 1) -> int:
        """Saves every page whose text changed since the last push (state_path: title -> sha1). Returns the failures."""
        from concurrent.futures import ThreadPoolExecutor
        state = json.loads(state_path.read_text(encoding="utf-8")) if state_path.exists() else {}
        # Pages a person edited on the wiki whose proposals wikireconcile.py has not had decided yet: the sync does
        # not write over them (PRS-T1048). held.json maps title -> the held revision id.
        held_path = state_path.parent / "held.json"
        held = json.loads(held_path.read_text(encoding="utf-8")) if held_path.exists() else {}
        if held:
            print(f"{len(held)} page(s) held for a decision on people's edits (wikireconcile.py)", flush=True)
        todo = [t for t, text in pages.items() if t not in held and state.get(t) != hashlib.sha1(text.encode()).hexdigest()]
        # Templates and site CSS/JS go first and alone: a page saved before its template caches red links.
        site = [t for t in todo if t.startswith(("Template:", "MediaWiki:"))]
        rest = [t for t in todo if t not in set(site)]
        print(f"{len(todo)} of {len(pages)} pages changed since the last push", flush=True)
        done = errors = 0

        def save(title: str, live: dict[str, str]) -> tuple[str, str | None]:
            text = pages[title]
            if live.get(title, "").rstrip() == text.rstrip():
                return title, None
            r = self.post(action="edit", title=title, text=text, summary=summary, bot="1", token=self.csrf, maxlag="5")
            time.sleep(delay)
            return title, None if r.get("edit", {}).get("result") == "Success" else str(r.get("error", r))

        with ThreadPoolExecutor(max_workers=max(1, workers)) as pool:
            for group, parallel in ((site, False), (rest, True)):
                for i in range(0, len(group), 50):
                    batch = group[i:i + 50]
                    live = self.current(batch)
                    results = (pool.map(lambda t: save(t, live), batch) if parallel
                               else (save(t, live) for t in batch))
                    for title, error in results:
                        if error:
                            errors += 1
                            print(f"  FAILED {title}: {error}", flush=True)
                            continue
                        state[title] = hashlib.sha1(pages[title].encode()).hexdigest()
                        done += 1
                    state_path.write_text(json.dumps(state), encoding="utf-8")
                    print(f"  {done}/{len(todo)} pushed, {errors} failed", flush=True)
        return errors
