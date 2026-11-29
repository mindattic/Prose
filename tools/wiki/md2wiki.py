"""Markdown docs -> MediaWiki: turns MindAttic.Docs (every repo's README + docs/**/*.md, MAT-T351) into the MindAttic
Docs wiki at https://mindattic.com/wiki/docs/ (MAT-T353), and writes the wiki's llms.txt.

Source layout (a folder, normally an export of MindAttic.Docs's HEAD):
  index.md                     the hub's own front page -> Main Page (one is generated when it is missing)
  <Repo>/index.md              the repo's README -> page "<Repo>"
  <Repo>/docs/<path>.md        -> page "<Repo>/<path>" (subpages: "Gadfly/guides/faq")
  <Repo>/**/toc.yml            optional DocFX tables of contents: their names label the repo page's contents list

Every run:
  * secret scan first: API keys, tokens, private keys, connection-string and password assignments are replaced with
    placeholders before anything is converted, so no real value can reach a page or llms.txt (the scan runs again
    over the finished wikitext as a second gate)
  * markdown -> wikitext: relative links to other docs become wiki links (anchors mapped to the heading they name),
    links to github.com/mindattic/<Repo> become the repo's page when the wiki has it, other relative files link to
    the repo on GitHub, relative images are uploaded as File: pages, shields.io badges are shown
  * idempotent: only pages whose text changed are saved (out/pushed.json); pages this sync made before and the
    source no longer has are deleted (out/manifest.json), refusing a mass delete when the source looks broken
  * llms.txt at the wiki root (FTPS), listing every repo page and every page with its raw-wikitext URL

Usage:
  python md2wiki.py --source <dir> --out <state\\out> [--push] [--llms] [--cred %APPDATA%\\MindAttic\\Wiki\\docs.json]
"""
from __future__ import annotations

import argparse
import ftplib
import hashlib
import io
import json
import os
import posixpath
import re
import ssl
import sys
import urllib.parse
from dataclasses import dataclass, field
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
from wikiapi import Wiki  # noqa: E402

from markdown_it import MarkdownIt  # noqa: E402
from markdown_it.tree import SyntaxTreeNode  # noqa: E402

TOOL = "md2wiki"
SITE_URL = "https://mindattic.com/wiki/docs/"
OWNER = "mindattic"
SKIP_DIRS = {"tools", "api", "images", "assets", "node_modules"}
IMAGE_EXT = {".png", ".gif", ".jpg", ".jpeg", ".webp", ".svg"}
BAD_TITLE = re.compile(r"[#<>\[\]|{}\x00-\x1f]")

# ---------------------------------------------------------------------------------------------------------------------
# Secret scan. Same families as MindAttic.Docs's build-hub.ps1 (its first gate), applied again here because this is
# what goes public. A match that is already a placeholder is left alone.
# ---------------------------------------------------------------------------------------------------------------------
PLACEHOLDER = re.compile(r"(?i)(your|xxx|placeholder|example|changeme|dummy|sample|redacted|insert|here|<[^>]*>|\*{3,}|\.\.\.)")
TOKEN_PATTERNS = [
    ("aws-access-key", re.compile(r"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b")),
    ("github-token", re.compile(r"\b(?:gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{50,})\b")),
    ("anthropic-key", re.compile(r"\bsk-ant-[A-Za-z0-9_\-]{20,}")),
    ("openai-key", re.compile(r"\bsk-(?:proj-)?[A-Za-z0-9_\-]{32,}")),
    ("google-api-key", re.compile(r"\bAIza[0-9A-Za-z_\-]{35}\b")),
    ("slack-token", re.compile(r"\bxox[abposr]-[A-Za-z0-9\-]{10,}")),
    ("stripe-key", re.compile(r"\b(?:sk|rk)_(?:live|test)_[A-Za-z0-9]{20,}")),
    ("twilio-key", re.compile(r"\bSK[0-9a-fA-F]{32}\b")),
    ("sendgrid-key", re.compile(r"\bSG\.[A-Za-z0-9_\-]{16,}\.[A-Za-z0-9_\-]{16,}")),
    ("jwt", re.compile(r"\beyJ[A-Za-z0-9_\-]{10,}\.eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}")),
    ("azure-storage-key", re.compile(r"(?i)AccountKey=[A-Za-z0-9+/=]{40,}")),
]
PRIVATE_KEY = re.compile(r"-----BEGIN ([A-Z0-9 ]*PRIVATE KEY)-----.*?-----END \1-----", re.S)
ASSIGNMENT = re.compile(
    r"(?i)\b((?:[a-z0-9_.\-]*?)(?:password|passwd|pwd|secret|token|api[_\-]?key|apikey|access[_\-]?key|client[_\-]?secret))"
    r"(\"?'?\s*[:=]\s*[\"']?)([^\s\"'<>`,;&]{8,})")
CONN_PASSWORD = re.compile(r"(?i)((?:password|pwd)\s*=\s*)([^;\"'\s<>`]{4,})")
URL_CREDENTIAL = re.compile(r"(?i)\b([a-z][a-z0-9+.\-]*://[^/\s:@<>`\"']+:)([^@\s/<>`\"']{4,})(@)")


@dataclass
class Findings:
    items: list[str] = field(default_factory=list)

    def add(self, where: str, kind: str):
        self.items.append(f"{where}: {kind}")


def looks_real(value: str) -> bool:
    """A value worth redacting: not a placeholder, not a variable reference, has some entropy."""
    if PLACEHOLDER.search(value) or value.startswith(("$", "%", "{", "@", "env:", "process.env", "os.environ")):
        return False
    if re.fullmatch(r"[A-Za-z_][A-Za-z0-9_.]*\(?\)?", value) and not re.search(r"\d", value):
        return False  # a name (password=PasswordBox.Text, token=accessToken), not a value
    if value.lower() in {"true", "false", "null", "none", "required", "optional", "string", "secret", "password"}:
        return False
    if value.startswith(("(", "[", "<", "http://", "https://")):
        return False  # an expression or a link, not a value
    # Real keys and passwords carry digits, or are long mixed-case strings; prose words ("current-password") are not.
    mixed = re.search(r"[a-z]", value) and re.search(r"[A-Z]", value)
    return len(set(value)) >= 6 and (bool(re.search(r"\d", value)) or (len(value) >= 20 and bool(mixed)))


def redact(text: str, where: str, findings: Findings) -> str:
    def block(m):
        findings.add(where, "private key block")
        return f"-----BEGIN {m.group(1)}----- REDACTED -----END {m.group(1)}-----"
    text = PRIVATE_KEY.sub(block, text)
    for name, pat in TOKEN_PATTERNS:
        def tok(m, name=name):
            if PLACEHOLDER.search(m.group(0)):
                return m.group(0)
            findings.add(where, name)
            return f"REDACTED-{name.upper()}"
        text = pat.sub(tok, text)

    def assign(m):
        if not looks_real(m.group(3)) or m.group(3).startswith("REDACTED"):
            return m.group(0)
        findings.add(where, f"{m.group(1)} value")
        return m.group(1) + m.group(2) + "REDACTED"
    text = ASSIGNMENT.sub(assign, text)

    def conn(m):
        if not looks_real(m.group(2)) or m.group(2).startswith("REDACTED"):
            return m.group(0)
        findings.add(where, "connection-string password")
        return m.group(1) + "REDACTED"
    text = CONN_PASSWORD.sub(conn, text)

    def urlcred(m):
        if not looks_real(m.group(2)):
            return m.group(0)
        findings.add(where, "password in a URL")
        return m.group(1) + "REDACTED" + m.group(3)
    return URL_CREDENTIAL.sub(urlcred, text)


# ---------------------------------------------------------------------------------------------------------------------
# The source
# ---------------------------------------------------------------------------------------------------------------------
@dataclass
class Doc:
    repo: str            # "" for the hub's own index.md
    rel: str             # path in the repo, posix: "index.md", "docs/guides/faq.md"
    title: str           # wiki title
    text: str            # markdown, secrets redacted
    slugs: dict[str, str] = field(default_factory=dict)  # github-style anchor -> heading text
    summary: str = ""


def plain_text(node) -> str:
    """The words of an inline node, emphasis and links included, images and markup left out."""
    if node.type in ("text", "code_inline"):
        return node.content
    if node.type in ("softbreak", "hardbreak"):
        return " "
    if node.type in ("image", "html_inline"):
        return ""
    return "".join(plain_text(c) for c in node.children)


def gh_slug(text: str) -> str:
    s = text.strip().lower()
    s = re.sub(r"[^\w\- ]", "", s)
    return s.replace(" ", "-")


def page_title(repo: str, rel: str) -> str:
    if rel == "index.md":
        return repo
    path = rel[:-3]
    if path.startswith("docs/"):
        path = path[5:]
    path = "/".join(BAD_TITLE.sub("-", part).strip() or "-" for part in path.split("/"))
    return f"{repo}/{path}"


def strip_front_matter(text: str) -> str:
    if text.startswith("---\n") or text.startswith("---\r\n"):
        end = re.search(r"\n---\s*\n", text[3:])
        if end:
            return text[3 + end.end():]
    return text


def load(source: Path, findings: Findings) -> tuple[dict[str, Doc], dict[str, dict], Doc | None]:
    """Returns (docs by key "<repo>/<rel>", repos {name: {"toc": [...]}}, the hub index or None)."""
    docs: dict[str, Doc] = {}
    repos: dict[str, dict] = {}
    for d in sorted(p for p in source.iterdir() if p.is_dir()):
        if d.name.startswith((".", "_")) or d.name.lower() in SKIP_DIRS or not (d / "index.md").exists():
            continue
        repos[d.name] = {"toc": toc_names(d)}
        for f in sorted(d.rglob("*.md")):
            rel = f.relative_to(d).as_posix()
            if any(part.startswith((".", "_")) for part in rel.split("/")):
                continue
            raw = f.read_text(encoding="utf-8-sig", errors="replace").replace("\r\n", "\n")
            text = redact(strip_front_matter(raw), f"{d.name}/{rel}", findings)
            docs[f"{d.name}/{rel}"] = Doc(d.name, rel, page_title(d.name, rel), text)
    hub = None
    if (source / "index.md").exists():
        raw = (source / "index.md").read_text(encoding="utf-8-sig", errors="replace").replace("\r\n", "\n")
        hub = Doc("", "index.md", "Main Page", redact(strip_front_matter(raw), "index.md", findings))
    # Two files can land on one title only through the docs/ strip or a character swap: keep the first, say so.
    seen: dict[str, str] = {}
    for key in list(docs):
        t = docs[key].title.lower()
        if t in seen:
            print(f"  title clash: {key} and {seen[t]} both make '{docs[key].title}'; {key} is skipped", flush=True)
            del docs[key]
        else:
            seen[t] = key
    return docs, repos, hub


def toc_names(repo_dir: Path) -> dict[str, str]:
    """rel path -> the name a DocFX toc.yml gives it."""
    names = {}
    try:
        import yaml
    except ImportError:
        return names
    for toc in repo_dir.rglob("toc.yml"):
        try:
            items = yaml.safe_load(toc.read_text(encoding="utf-8-sig", errors="replace")) or []
        except Exception:
            continue
        base = toc.parent.relative_to(repo_dir).as_posix()
        for item in items if isinstance(items, list) else []:
            if isinstance(item, dict) and isinstance(item.get("href"), str) and item["href"].endswith(".md"):
                rel = posixpath.normpath(posixpath.join(base, item["href"])) if base != "." else item["href"]
                names[rel] = str(item.get("name") or "").strip()
    return names


# ---------------------------------------------------------------------------------------------------------------------
# Markdown -> wikitext
# ---------------------------------------------------------------------------------------------------------------------
MD = MarkdownIt("commonmark", {"html": True}).enable(["table", "strikethrough"])
SAFE_TAGS = {"b", "i", "u", "s", "del", "ins", "sub", "sup", "small", "big", "kbd", "code", "var", "samp", "mark",
             "em", "strong", "q", "abbr", "cite", "br", "wbr", "hr", "div", "span", "p", "center", "blockquote",
             "table", "thead", "tbody", "tfoot", "tr", "td", "th", "caption", "ul", "ol", "li", "dl", "dt", "dd",
             "h1", "h2", "h3", "h4", "h5", "h6", "pre", "ruby", "rt", "rp", "font", "tt", "strike", "bdi", "bdo"}
TAG_RE = re.compile(r"<(/?)([A-Za-z][A-Za-z0-9.\-]*)([^>]*)>")
IMG_TAG = re.compile(r"<img\b([^>]*)/?>", re.I)
A_TAG = re.compile(r"<a\b([^>]*)>(.*?)</a>", re.I | re.S)
ATTR = re.compile(r"""([A-Za-z\-]+)\s*=\s*("([^"]*)"|'([^']*)'|([^\s>]+))""")
ALERT = re.compile(r"^\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]\s*", re.I)


def esc(s: str) -> str:
    """Plain text -> wikitext that shows exactly that text (no markup, no templates, no signatures, no tags)."""
    # Only what wikitext would read as markup is escaped, so pages stay close to the source's size (a host takes edits
    # of about 1 MB at most): an entity-looking &, any <, link and template openers, pipes, signatures, bold/italic.
    s = ESC_AMP.sub("&amp;", s).replace("<", "&lt;").replace("|", "&#124;")
    s = ESC_OPEN.sub("&#91;", s).replace("]]", "&#93;]").replace("{{", "&#123;{").replace("{|", "&#123;|")
    s = s.replace("}}", "&#125;}").replace("~~~", "&#126;~~").replace("''", "&#39;'").replace("__", "&#95;_")
    return s


ESC_AMP = re.compile(r"&(?=#?\w+;)")
ESC_OPEN = re.compile(r"\[(?=\[|[A-Za-z][A-Za-z0-9+.\-]*:|//)")


def html_text(s: str) -> str:
    """Text between allowed HTML tags: entities stay as written, wiki markup does not run."""
    return (s.replace("[", "&#91;").replace("]", "&#93;").replace("{", "&#123;").replace("}", "&#125;")
            .replace("~~~", "&#126;~~").replace("__", "&#95;_"))


def esc_code(s: str) -> str:
    return esc(s).replace("://", "&#58;//")


def line_safe(s: str) -> str:
    """A block that starts with a character wikitext reads as line markup gets a <nowiki/> in front."""
    if s[:1] in ("*", "#", ":", ";", "=", " ") or s.startswith(("----", "{|")):
        return "<nowiki/>" + s
    return s


class Converter:
    def __init__(self, docs: dict[str, Doc], repos: dict[str, dict], source: Path):
        self.docs, self.repos, self.source = docs, repos, source
        self.by_path = {k.lower(): d for k, d in docs.items()}
        self.repo_lc = {r.lower(): r for r in repos}
        self.files: dict[str, tuple[bytes, str]] = {}  # wiki file name -> (bytes, description)
        self.doc: Doc | None = None
        self.links: set[str] = set()

    # ---- link targets -------------------------------------------------------------------------------------------
    def find_doc(self, repo: str, path: str) -> Doc | None:
        path = path.strip("/")
        cands = [path] if path.endswith(".md") else [path + ".md", path + "/index.md", path + "/README.md"]
        if path.lower() in ("", "readme.md"):
            cands.insert(0, "index.md")
        for c in cands:
            d = self.by_path.get(f"{repo}/{c}".lower())
            if d:
                return d
        return None

    def anchor(self, doc: Doc | None, frag: str) -> str:
        if not frag:
            return ""
        frag = urllib.parse.unquote(frag)
        if doc is not None and frag.lower() in doc.slugs:
            return "#" + doc.slugs[frag.lower()]
        return "#" + frag.replace("-", " ") if doc is None else ""

    def wikilink(self, doc: Doc, frag: str, text: str) -> str:
        a = self.anchor(doc, frag)
        target = (doc.title if doc is not self.doc else "") + a
        if not target:
            return text
        self.links.add(doc.title)
        return f"[[{target}|{text}]]" if text else f"[[{target}]]"

    def link(self, href: str, text: str) -> str:
        href = href.strip()
        if not href:
            return text
        if href.startswith("#"):
            doc = self.doc
            a = self.anchor(doc, href[1:])
            return f"[[{a}|{text}]]" if a else text
        m = re.match(r"https?://github\.com/([^/]+)/([^/#?]+)(?:/(?:blob|tree)/[^/]+/([^#?]*))?/?(?:#(.*))?$", href, re.I)
        if m and m.group(1).lower() == OWNER and m.group(2).lower() in self.repo_lc:
            repo = self.repo_lc[m.group(2).lower()]
            doc = self.find_doc(repo, m.group(3) or "")
            if doc:
                return self.wikilink(doc, m.group(4) or "", text)
        if re.match(r"^[a-z][a-z0-9+.\-]*:", href, re.I):  # http:, https:, mailto: ...
            if href.lower().startswith(("http:", "https:", "mailto:", "ftp:")):
                url = href.replace(" ", "%20").replace("]", "%5D").replace("[", "%5B")
                return f"[{url} {text}]" if text and text != esc(href) else url
            return text
        if self.doc is None:
            return text
        # Relative: within the repo (or the hub), possibly into another repo through ../
        path, _, frag = href.partition("#")
        path = urllib.parse.unquote(path.split("?", 1)[0])
        base = posixpath.dirname(self.doc.rel)
        full = posixpath.normpath(posixpath.join(self.doc.repo, base, path)) if self.doc.repo else posixpath.normpath(path)
        repo, _, inner = full.partition("/")
        repo = self.repo_lc.get(repo.lower(), repo)
        doc = self.find_doc(repo, inner) if repo in self.repos else None
        if doc:
            return self.wikilink(doc, frag, text)
        if full.startswith("..") or repo not in self.repos:
            return text
        inner_src = front_src(repo) if inner == "index.md" else inner
        url = f"https://github.com/{OWNER}/{urllib.parse.quote(repo)}/blob/main/{urllib.parse.quote(inner_src)}"
        return f"[{url} {text or esc(inner_src)}]"

    def image(self, src: str, alt: str) -> str:
        src = src.strip()
        alt_attr = alt.replace("|", " ").replace("]", " ").replace("[", " ")
        if src.lower().startswith(("http://", "https://")):
            u = urllib.parse.urlsplit(src)
            if u.netloc.lower() == "img.shields.io":
                path = u.path if re.search(r"\.(svg|png)$", u.path, re.I) else u.path + ".svg"
                return urllib.parse.urlunsplit(("https", u.netloc, path.replace(" ", "%20"), "", ""))
            return f"[{src.replace(' ', '%20')} {esc(alt) or 'image'}]"
        if self.doc is None:
            return esc(alt)
        path = urllib.parse.unquote(src.split("?", 1)[0].split("#", 1)[0])
        rel = posixpath.normpath(posixpath.join(posixpath.dirname(self.doc.rel), path))
        local = (self.source / self.doc.repo / rel) if self.doc.repo else (self.source / rel)
        ext = posixpath.splitext(rel)[1].lower()
        if ext not in IMAGE_EXT or rel.startswith("..") or not local.is_file():
            return esc(alt)
        stem = re.sub(r"[^A-Za-z0-9.\-]+", "-", f"{self.doc.repo or 'Docs'}-{rel[:-len(ext)]}").strip("-")
        name = f"{stem}{ext}"
        self.files[name] = (local.read_bytes(), f"From {self.doc.repo or 'MindAttic.Docs'}: {rel}. Synced by {TOOL}.")
        return f"[[File:{name}|frameless|upright=2.6|alt={alt_attr}|{alt_attr}]]"

    # ---- inline -------------------------------------------------------------------------------------------------
    def inline(self, node: SyntaxTreeNode) -> str:
        return "".join(self.inl(c) for c in node.children)

    def inl(self, n: SyntaxTreeNode) -> str:
        t = n.type
        if t == "text":
            return esc(n.content)
        if t == "softbreak":
            return " "
        if t == "hardbreak":
            return "<br>"
        if t == "code_inline":
            return f"<code>{esc_code(n.content)}</code>"
        if t == "em":
            return f"<em>{self.inline(n)}</em>"
        if t == "strong":
            return f"<strong>{self.inline(n)}</strong>"
        if t == "s":
            return f"<s>{self.inline(n)}</s>"
        if t == "link":
            return self.link(str(n.attrs.get("href", "")), self.inline(n))
        if t == "image":
            alt = "".join(c.content for c in n.children if c.type == "text") or str(n.attrs.get("alt", ""))
            return self.image(str(n.attrs.get("src", "")), alt)
        if t == "html_inline":
            return self.html(n.content)
        return esc(n.content or "")

    def html(self, raw: str) -> str:
        """HTML in markdown: images and links become wiki ones, tags MediaWiki allows stay, anything else shows as
        text (component examples such as <Component.Textbox/> are documentation, not markup)."""
        if raw.lstrip().startswith("<!--"):
            return raw if raw.rstrip().endswith("-->") else esc(raw)
        # Wiki markup made here (links, images) is parked behind placeholders so the escaping pass below leaves it be.
        parked: list[str] = []

        def park(s: str) -> str:
            parked.append(s)
            return f"\x00{len(parked) - 1}\x00"

        def img(m):
            a = {k.lower(): v1 or v2 or v3 for k, _, v1, v2, v3 in ATTR.findall(m.group(1))}
            return park(self.image(a.get("src", ""), a.get("alt", ""))) if a.get("src") else ""
        raw = IMG_TAG.sub(img, raw)

        def anchor_tag(m):
            a = {k.lower(): v1 or v2 or v3 for k, _, v1, v2, v3 in ATTR.findall(m.group(1))}
            inner = self.html(re.sub(r"\s+", " ", m.group(2)).strip()) if "<" in m.group(2) else html_text(
                re.sub(r"\s+", " ", m.group(2)).strip())
            return park(self.link(a.get("href", ""), inner.replace("|", "&#124;")))
        raw = A_TAG.sub(anchor_tag, raw)

        def lone_a(m):
            # A link tag split from its text (markdown-it gives <a ...> and </a> separately): an id becomes an anchor
            # target, anything else goes (the text between stays).
            a = {k.lower(): v1 or v2 or v3 for k, _, v1, v2, v3 in ATTR.findall(m.group(1) or "")}
            target = a.get("id") or a.get("name")
            return f'<span id="{re.sub(r"[^A-Za-z0-9_.:-]", "", target)}"></span>' if target else ""
        raw = re.sub(r"<a\b([^>]*)>|</a\s*>", lone_a, raw, flags=re.I)

        out, pos = [], 0
        for m in TAG_RE.finditer(raw):
            out.append(html_text(raw[pos:m.start()]))
            if m.group(2).lower() in SAFE_TAGS:
                attrs = re.sub(r"\s(on\w+|style)\s*=\s*(\"[^\"]*\"|'[^']*'|\S+)", "", m.group(3))
                out.append(f"<{m.group(1)}{m.group(2).lower()}{attrs}>")
            else:
                out.append(esc(m.group(0)))
            pos = m.end()
        out.append(html_text(raw[pos:]))
        return re.sub(r"\x00(\d+)\x00", lambda m: parked[int(m.group(1))], "".join(out))

    # ---- blocks -------------------------------------------------------------------------------------------------
    def blocks(self, node: SyntaxTreeNode) -> list[str]:
        out = []
        for c in node.children:
            b = self.block(c)
            if b is not None and b.strip():
                out.append(b)
        return out

    def block(self, n: SyntaxTreeNode) -> str | None:
        t = n.type
        if t == "heading":
            level = int(n.tag[1])
            text = self.inline(n.children[0]) if n.children else ""
            m = re.search(r"\s*&#123;#([\w\-]+)&#125;\s*$", text)
            span = ""
            if m:
                text = text[:m.start()]
                span = f'<span id="{m.group(1)}"></span>'
            text = re.sub(r"(<[^>]*>)|=", lambda x: x.group(1) or "&#61;", text).strip()
            return f"{'=' * level} {span}{text} {'=' * level}"
        if t == "paragraph":
            return line_safe(self.inline(n.children[0]))
        if t in ("fence", "code_block"):
            lang = (n.info or "").strip().split(" ")[0] if t == "fence" else ""
            cls = f' class="md-code lang-{re.sub(r"[^A-Za-z0-9+#-]", "", lang)}"' if lang else ' class="md-code"'
            return f"<pre{cls}>{esc_code(n.content.rstrip(chr(10)))}</pre>"
        if t == "hr":
            return "----"
        if t in ("bullet_list", "ordered_list"):
            return "\n".join(self.list_lines(n, ""))
        if t == "blockquote":
            inner = self.blocks(n)
            if inner:
                m = ALERT.match(re.sub(r"^<nowiki/>", "", inner[0]))
                if m:
                    inner[0] = f"<strong>{m.group(1).title()}:</strong> " + re.sub(r"^<nowiki/>", "", inner[0])[m.end():]
            return "<blockquote>\n" + "\n\n".join(inner) + "\n</blockquote>"
        if t == "table":
            return self.table(n)
        if t == "html_block":
            return self.html(n.content.rstrip("\n"))
        return esc(n.content) if n.content else None

    def list_lines(self, n: SyntaxTreeNode, prefix: str) -> list[str]:
        mark = prefix + ("#" if n.type == "ordered_list" else "*")
        lines = []
        for item in n.children:
            parts, nested = [], []
            for c in item.children:
                if c.type in ("bullet_list", "ordered_list"):
                    nested.extend(self.list_lines(c, mark))
                elif c.type == "paragraph":
                    parts.append(self.inline(c.children[0]))
                else:
                    b = self.block(c)
                    if b:
                        # A code block or table inside an item stays on the item's line (pre is safe there; a table
                        # is not, so it becomes inline HTML through the html() pass of its rendered wikitext).
                        parts.append(b.replace("\n", " ") if c.type != "table" else self.table_html(c))
            text = "<br>".join(p for p in parts if p) if parts else ""
            if nested and not text:
                text = "&#8203;"
            lines.append(f"{mark} {text}".rstrip())
            lines.extend(nested)
        return lines

    def rows(self, n: SyntaxTreeNode):
        for section in n.children:
            for tr in section.children:
                yield [(cell.type == "th", str(cell.attrs.get("style", "")),
                        self.inline(cell.children[0]) if cell.children else "") for cell in tr.children]

    def table(self, n: SyntaxTreeNode) -> str:
        out = ['{| class="wikitable"']
        for i, row in enumerate(self.rows(n)):
            if i:
                out.append("|-")
            for th, style, text in row:
                attr = f'style="{style}" ' if style else ""
                out.append(f"{'!' if th else '|'} {attr}{'| ' if attr else ''}{text or ' '}")
        out.append("|}")
        return "\n".join(out)

    def table_html(self, n: SyntaxTreeNode) -> str:
        cells = "".join("<tr>" + "".join(f"<{'th' if th else 'td'}>{text}</{'th' if th else 'td'}>" for th, _, text in row)
                        + "</tr>" for row in self.rows(n))
        return f'<table class="wikitable">{cells}</table>'

    # ---- a whole page -------------------------------------------------------------------------------------------
    def prepare(self, doc: Doc):
        """Headings (for anchors) and the one-line summary, before any page is converted."""
        tree = SyntaxTreeNode(MD.parse(doc.text))
        for c in tree.children:
            if c.type == "heading" and c.children:
                raw = "".join(x.content for x in c.children[0].children if x.type in ("text", "code_inline"))
                m = re.search(r"\s*\{#([\w\-]+)\}\s*$", raw)
                if m:
                    doc.slugs[m.group(1).lower()] = re.sub(r"\s*\{#[\w\-]+\}\s*$", "", raw).strip()
                    raw = raw[:m.start()]
                doc.slugs.setdefault(gh_slug(raw), raw.strip())
            elif c.type == "paragraph" and not doc.summary:
                kids = [x for x in c.children[0].children if x.type not in ("softbreak", "hardbreak", "image")
                        and not (x.type == "text" and not x.content.strip())]
                if kids and all(x.type == "link" for x in kids):
                    continue  # a row of badges or links, not a sentence
                plain = re.sub(r"\s+", " ", plain_text(c.children[0])).strip()
                if len(plain) > 12:
                    doc.summary = plain
        doc.tree = tree

    def convert(self, doc: Doc) -> str:
        return "\n\n".join(self.convert_blocks(doc))

    def convert_blocks(self, doc: Doc) -> list[str]:
        self.doc = doc
        blocks = self.blocks(doc.tree)
        self.doc = None
        return blocks


PART_LIMIT = 200_000  # bytes of wikitext per page: the host refuses edits over ~1 MB and takes minutes to render 600 KB


def split_parts(blocks: list[str], limit: int = PART_LIMIT) -> list[str]:
    """A doc too big for one page becomes several, cut between blocks (a single huge block is cut between lines,
    a <pre> one re-wrapped on each side of the cut)."""
    pieces: list[str] = []
    for b in blocks:
        if len(b.encode("utf-8")) <= limit:
            pieces.append(b)
            continue
        m = re.match(r"(<pre[^>]*>)(.*)</pre>$", b, re.S)
        head, inner, tail = (m.group(1), m.group(2), "</pre>") if m else ("", b, "")
        chunk, size = [], 0
        for line in inner.split("\n"):
            n = len(line.encode("utf-8")) + 1
            if chunk and size + n > limit - 200:
                pieces.append(head + "\n".join(chunk) + tail)
                chunk, size = [], 0
            chunk.append(line)
            size += n
        if chunk:
            pieces.append(head + "\n".join(chunk) + tail)
    parts, cur, size = [], [], 0
    for p in pieces:
        n = len(p.encode("utf-8")) + 2
        if cur and size + n > limit:
            parts.append("\n\n".join(cur))
            cur, size = [], 0
        cur.append(p)
        size += n
    if cur:
        parts.append("\n\n".join(cur))
    return parts or [""]


# ---------------------------------------------------------------------------------------------------------------------
# Pages
# ---------------------------------------------------------------------------------------------------------------------
WORKSPACE = Path(__file__).resolve().parents[3]
README_POINTER_MARKER = "<!-- mindattic:readme-pointer"


def front_src(repo: str) -> str:
    """The file a repo's front page came from: docs/overview.md once its README is a pointer (MAT-T355), else README.md."""
    readme = WORKSPACE / repo / "README.md"
    try:
        if readme.read_text(encoding="utf-8").lstrip().startswith(README_POINTER_MARKER):
            return "docs/overview.md"
    except OSError:
        pass
    return "README.md"


def src_path(doc: Doc) -> str:
    return front_src(doc.repo) if doc.rel == "index.md" else doc.rel


def source_url(doc: Doc) -> str:
    return f"https://github.com/{OWNER}/{urllib.parse.quote(doc.repo)}/blob/main/{urllib.parse.quote(src_path(doc))}"


def short(text: str, n: int = 200) -> str:
    text = re.sub(r"\s+", " ", text).strip()
    return text if len(text) <= n else text[:n - 1].rsplit(" ", 1)[0] + "…"


def build(source: Path, out: Path):
    findings = Findings()
    docs, repos, hub = load(source, findings)
    conv = Converter(docs, repos, source)
    for d in list(docs.values()) + ([hub] if hub else []):
        conv.prepare(d)
    pages: dict[str, str] = {}
    by_repo: dict[str, list[Doc]] = {r: [] for r in repos}
    for d in docs.values():
        by_repo[d.repo].append(d)

    for repo, items in by_repo.items():
        items.sort(key=lambda d: (d.rel != "index.md", d.title.lower()))
        toc = repos[repo]["toc"]
        for d in items:
            parts = split_parts(conv.convert_blocks(d))
            titles = [d.title] + [f"{d.title}/part {k}" for k in range(2, len(parts) + 1)]
            if len(parts) > 1:
                print(f"  {d.title}: too big for one page, split into {len(parts)}", flush=True)
                for k, (t, text) in enumerate(zip(titles, parts), 1):
                    nav = (f"<div class=\"md2wiki-parts\">Part {k} of {len(parts)}: "
                           + " · ".join(f"[[{x}|{i}]]" if x != t else f"<strong>{i}</strong>"
                                             for i, x in enumerate(titles, 1)) + "</div>")
                    parts[k - 1] = f"{nav}\n\n{text}\n\n{nav}"
                for t, text in zip(titles[1:], parts[1:]):
                    pages[t] = (text + f"\n\n<div class=\"md2wiki-crumb\">Part of [[{d.title}]] in [[{repo}]].</div>"
                                + f"\n\n[[Category:{repo}]]\n")
            body = parts[0]
            foot = [f"<div class=\"md2wiki-source\">From [{source_url(d)} {esc(repo)}/{esc(src_path(d))}]"
                    f" via MindAttic.Docs; synced automatically, so edit the repo, not this page.</div>"]
            if d.rel == "index.md":
                subs = [x for x in items if x is not d]
                if subs:
                    foot.insert(0, "== Pages in this repository ==\n" + "\n".join(
                        f"* [[{x.title}|{esc(toc.get(x.rel) or x.title.split('/', 1)[1])}]]"
                        + (f" — {esc(short(x.summary, 140))}" if x.summary else "") for x in subs))
            else:
                foot.insert(0, f"<div class=\"md2wiki-crumb\">Part of [[{repo}]].</div>")
            pages[d.title] = body + "\n\n" + "\n\n".join(foot) + f"\n\n[[Category:{repo}]]\n"

    for repo in by_repo:
        pages[f"Category:{repo}"] = (f"Every page of the [[{repo}]] docs, from the {esc(repo)} repo's README and docs/ "
                                     f"([https://github.com/{OWNER}/{urllib.parse.quote(repo)} GitHub]).\n")

    # Main Page: the hub's index.md, plus any repo it does not link, so every repo is one click from the front.
    conv.links = set()
    main = conv.convert(hub) if hub else ("'''MindAttic Docs''' is the one searchable place for the documentation of "
                                          "every MindAttic repository: each repo's README and docs, kept in step with "
                                          "[https://github.com/mindattic/MindAttic.Docs MindAttic.Docs].")
    missing = [r for r in repos if r not in conv.links]
    if missing:
        main += ("\n\n== " + ("Every repository" if not hub else "More repositories") + " ==\n" + "\n".join(
            f"* [[{r}]]" + (f" — {esc(short(by_repo[r][0].summary, 160))}" if by_repo[r] and by_repo[r][0].summary else "")
            for r in repos if r in missing))
    main += ("\n\n<div class=\"md2wiki-source\">Search every repo's docs with the box at the top. For LLMs and scripts: "
             f"[{SITE_URL}llms.txt llms.txt] lists every page with its raw-text URL.</div>\n")
    pages["Main Page"] = main

    # The second gate: the finished wikitext goes through the same scan.
    for title in list(pages):
        pages[title] = redact(pages[title], f"wikitext {title}", findings)

    out.mkdir(parents=True, exist_ok=True)
    (out / "pages.json").write_text(json.dumps(pages, ensure_ascii=False, indent=0), encoding="utf-8")
    (out / "secret-scan.txt").write_text("\n".join(findings.items) + ("\n" if findings.items else ""), encoding="utf-8")
    print(f"repos {len(repos)}  docs {len(docs)}  pages {len(pages)}  files {len(conv.files)}  "
          f"secret-scan redactions {len(findings.items)}", flush=True)
    for f in findings.items[:50]:
        print(f"  redacted {f}", flush=True)
    return pages, conv.files, by_repo, hub


def llms_txt(by_repo: dict[str, list[Doc]], pages: dict[str, str]) -> str:
    def raw(title: str) -> str:
        return f"{SITE_URL}index.php?title={urllib.parse.quote(title.replace(' ', '_'), safe='/:')}&action=raw"

    lines = ["# MindAttic Docs", "",
             "> The documentation of every MindAttic repository (each repo's README and docs), in one searchable "
             "MediaWiki, synced automatically from https://github.com/mindattic/MindAttic.Docs. Secrets are replaced "
             "with placeholders before publishing.", "",
             "Every page is readable as plain wikitext: `" + SITE_URL + "index.php?title=<Page_title>&action=raw`. "
             "Search: `" + SITE_URL + "api.php?action=query&list=search&srsearch=<words>&format=json`. "
             "Rendered pages: `" + SITE_URL + "index.php/<Page_title>`. The front page is " + raw("Main Page") + ".",
             "", "## Repositories", ""]
    for repo, items in by_repo.items():
        home = next((d for d in items if d.rel == "index.md"), None)
        desc = short(home.summary, 180) if home and home.summary else "Documentation."
        lines.append(f"- [{repo}]({raw(repo)}): {desc} ({len(items)} page{'s' if len(items) != 1 else ''})")
    lines += ["", "## Pages", ""]
    for repo, items in by_repo.items():
        for d in items:
            if d.rel != "index.md" and d.title in pages:
                lines.append(f"- [{d.title}]({raw(d.title)})" + (f": {short(d.summary, 140)}" if d.summary else ""))
    return "\n".join(lines) + "\n"


def ftp_put(data: bytes, remote_dir: str, name: str):
    c = json.loads(Path(os.path.expandvars(r"%APPDATA%\MindAttic\Ftp\ftp.json")).read_text(encoding="utf-8-sig"))
    ctx = ssl.create_default_context()
    ctx.check_hostname, ctx.verify_mode = False, ssl.CERT_NONE
    f = ftplib.FTP_TLS(context=ctx)
    f.connect(c["host"], int(c.get("port") or 21))
    f.login(c["user"], c["password"])
    f.prot_p()
    f.cwd(remote_dir)
    f.storbinary(f"STOR {name}", io.BytesIO(data))
    size = f.size(name)
    f.quit()
    return size


def main():
    p = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    p.add_argument("--source", required=True, help="the MindAttic.Docs tree (an export of its HEAD)")
    p.add_argument("--out", required=True, help="state folder: pages.json, pushed.json, manifest.json, llms.txt")
    p.add_argument("--cred", default=os.path.expandvars(r"%APPDATA%\MindAttic\Wiki\docs.json"))
    p.add_argument("--push", action="store_true", help="save changed pages, upload images, delete pages gone upstream")
    p.add_argument("--llms", action="store_true", help="put llms.txt live at the wiki root (FTPS) when it changed")
    p.add_argument("--server-dir", default="/mindattic.com/wiki/docs", help="the wiki's folder on the FTP server")
    p.add_argument("--workers", type=int, default=4)
    p.add_argument("--delay", type=float, default=0.2)
    p.add_argument("--allow-mass-delete", action="store_true",
                   help="delete even when more than a third of the pages this sync made would go")
    args = p.parse_args()
    out = Path(args.out)
    pages, files, by_repo, hub = build(Path(args.source), out)
    if not by_repo:
        sys.exit("no repos in the source (a folder per repo with an index.md); nothing pushed")
    llms = llms_txt(by_repo, pages)
    findings = Findings()
    llms = redact(llms, "llms.txt", findings)
    (out / "llms.txt").write_text(llms, encoding="utf-8")

    failed = 0
    if args.push:
        wiki = Wiki(Path(args.cred), agent=f"{TOOL}/1.0 (MindAttic.Docs wiki sync)", tool=TOOL)
        manifest_path = out / "manifest.json"
        manifest = json.loads(manifest_path.read_text(encoding="utf-8")) if manifest_path.exists() else {"pages": [], "files": []}
        if files:
            failed += wiki.sync_files([(n, d, desc) for n, (d, desc) in files.items()])
        before = set(manifest["pages"])
        failed += wiki.push(pages, f"{TOOL}: sync from MindAttic.Docs", out / "pushed.json", args.delay, args.workers)
        created = set(pages) - before
        stale = sorted(before - set(pages) - {"Main Page"})
        if stale and len(stale) > max(10, len(before) // 3) and not args.allow_mass_delete:
            print(f"  NOT deleting {len(stale)} of {len(before)} pages: the source looks incomplete "
                  f"(rerun with --allow-mass-delete if this is real)", flush=True)
            stale = []
        if stale:
            print(f"{len(stale)} page(s) gone from MindAttic.Docs", flush=True)
            failed += wiki.delete(stale, f"{TOOL}: no longer in MindAttic.Docs")
            pushed = json.loads((out / "pushed.json").read_text(encoding="utf-8"))
            for t in stale:
                pushed.pop(t, None)
            (out / "pushed.json").write_text(json.dumps(pushed), encoding="utf-8")
        stale_files = sorted(set(manifest.get("files", [])) - set(files))
        if stale_files:
            failed += wiki.delete([f"File:{n}" for n in stale_files], f"{TOOL}: no longer in MindAttic.Docs")
        manifest_path.write_text(json.dumps({"pages": sorted(set(pages) | (before - set(pages) if not stale else set())),
                                             "files": sorted(files)}, indent=0), encoding="utf-8")
        if created:
            # Pages saved before the pages they link to show red links until re-rendered: purge the ones linking
            # to a page made this run.
            linking = sorted(t for t, text in pages.items()
                             if any(f"[[{c}|" in text or f"[[{c}]]" in text or f"[[{c}#" in text for c in created))
            print(f"purging {len(linking)} page(s) that link to the {len(created)} new one(s)", flush=True)
            wiki.purge(linking, workers=args.workers)
    if args.llms:
        import requests
        live = requests.get(f"{SITE_URL}llms.txt", timeout=60)
        data = llms.encode("utf-8")
        if live.status_code == 200 and live.content == data:
            print("llms.txt: unchanged", flush=True)
        else:
            size = ftp_put(data, args.server_dir, "llms.txt")
            check = requests.get(f"{SITE_URL}llms.txt", params={"v": hashlib.sha1(data).hexdigest()[:8]}, timeout=60)
            ok = size == len(data) and check.status_code == 200 and check.content == data
            print(f"llms.txt: {size} of {len(data)} bytes; served {'identically' if ok else 'DIFFERENTLY'}", flush=True)
            failed += not ok
    if failed:
        sys.exit(f"{failed} failure(s); see above")


if __name__ == "__main__":
    main()
