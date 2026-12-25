/**
 * Tagged beat prose to editor HTML, and the edited DOM back to tagged prose.
 *
 * A line-for-line port of three pieces that must keep agreeing with it while the Blazor Writer lives:
 * - toHtml: ProseRenderer.ToHtml (Prose.Core/Ui/ProseRenderer.cs)
 * - parseRuns, stripFormatting: ProseInline (MindAttic.Export/Text/ProseInline.cs)
 * - toTagged: serialize() in Prose.WriterUi/wwwroot/js/writer.js
 *
 * Prose is authored text and may hold any character, so toHtml escapes all of it. The only elements it
 * ever writes are p, br, strong, em, u, s and span.ent.
 *
 * The pair is not lossless for every input, and the port keeps today's behaviour. Text comes back changed when
 * it holds nested emphasis (split into runs that look the same, except that "*a**b**c*", with no spaces
 * between, loses its bold), emphasis around nothing but spaces ("* * *"), an entity tag that is malformed or
 * has attributes other than repo and guid, an "&", "<" or ">" in repo, a non-breaking space, a carriage
 * return, or paragraph breaks and edge spaces beyond one blank line.
 */

// ── Inline emphasis (ProseInline) ────────────────────────────────────────────

/** Bit flags, with ProseInline.Style's values. */
export const Style = { None: 0, Italic: 1, Bold: 2, Underline: 4, Strikethrough: 8 } as const;

/** A run of text in one combination of styles. Its text is source.slice(start, start + text.length). */
export interface Run {
  start: number;
  text: string;
  style: number;
}

/**
 * Splits text into styled runs: **bold**, *italic*, ~~strikethrough~~ and <u>underline</u>. A marker with no
 * partner stays in the text as literal characters.
 */
export function parseRuns(text: string): Run[] {
  const runs: Run[] = [];
  let style: number = Style.None;
  let start = 0;
  let i = 0;

  // Everything between two markers is literal, so a run is always one slice of the source.
  const flush = (): void => {
    if (i > start) runs.push({ start, text: text.slice(start, i), style });
  };
  const toggle = (flag: number, markerLength: number): void => {
    flush();
    style ^= flag;
    i += markerLength;
    start = i;
  };
  // Opening needs a closing marker later on; closing always matches.
  const matches = (marker: string, flag: number): boolean =>
    text.startsWith(marker, i) && ((style & flag) !== 0 || closes(text, i + marker.length, marker));

  while (i < text.length) {
    // Longest marker first: "**" must win over "*".
    if (matches("**", Style.Bold)) toggle(Style.Bold, 2);
    // A "**" that opened nothing is two literal asterisks, never an empty italic pair.
    else if (text.startsWith("**", i)) i += 2;
    else if (matches("~~", Style.Strikethrough)) toggle(Style.Strikethrough, 2);
    else if (matches("*", Style.Italic)) toggle(Style.Italic, 1);
    // The search for </u> starts at the <u> itself, as in the C#.
    else if (!(style & Style.Underline) && text.startsWith("<u>", i) && closes(text, i, "</u>"))
      toggle(Style.Underline, 3);
    else if (style & Style.Underline && text.startsWith("</u>", i)) toggle(Style.Underline, 4);
    else i++;
  }
  flush();
  return runs;
}

/** The words with every emphasis marker removed. */
export function stripFormatting(text: string): string {
  return parseRuns(text)
    .map((run) => run.text)
    .join("");
}

function closes(text: string, from: number, marker: string): boolean {
  if (marker !== "*") return text.includes(marker, from);
  // A single "*" is closed only by a single "*", not by half of a later "**".
  for (let k = from; k < text.length; k++) {
    if (text[k] !== "*") continue;
    if (text[k + 1] !== "*") return true;
    k++;
  }
  return false;
}

// ── Tagged prose to HTML (ProseRenderer) ─────────────────────────────────────

// .NET's \b, which counts every Unicode letter; JavaScript's counts ASCII only. .NET reads UTF-16 units, so
// a character outside the BMP is never a word character to it.
const WORD = String.raw`(?![\u{10000}-\u{10FFFF}])[\p{L}\p{Mn}\p{Nd}\p{Pc}\u200C\u200D]`;
const ENTITY_TAG = new RegExp(String.raw`<entity(?!${WORD})[^>]*>(.*?)</entity>`, "gsu");
const GUID_ATTR = new RegExp(String.raw`(?<!${WORD})guid="([^"]*)"`, "u");
const REPO_ATTR = new RegExp(String.raw`(?<!${WORD})repo="([^"]*)"`, "u");

// char.IsWhiteSpace. JavaScript's \s and trim() differ from it: they take U+FEFF and leave U+0085.
const NET_SPACE = String.raw`[\t-\r \u0085\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000]`;
const NET_TRIM = new RegExp(`^${NET_SPACE}+|(?<!${NET_SPACE})${NET_SPACE}+$`, "g");

const EMPTY_HTML = "<p><br></p>";

// Each chip stands in the paragraph as one private-use character while emphasis is parsed, so a marker pair
// around a tag ("*<entity …>Kyle</entity>*") is seen whole.
const FIRST_PLACEHOLDER = 0xe000;
const MAX_CHIPS = 0xf8ff - FIRST_PLACEHOLDER + 1;
const PLACEHOLDER = /[\uE000-\uF8FF]/;
const PLACEHOLDERS = /[\uE000-\uF8FF]/g;

/** The HTML the Display mode edits. Safe to assign to innerHTML whatever the prose holds. */
export function toHtml(tagged: string | null | undefined): string {
  if (!tagged || netTrim(tagged) === "") return EMPTY_HTML;
  return (
    tagged
      .replaceAll("\r\n", "\n")
      .split("\n\n")
      .filter((paragraph) => paragraph !== "")
      .map((paragraph) => `<p>${renderInline(netTrim(paragraph)) || "<br>"}</p>`)
      .join("") || EMPTY_HTML
  );
}

function renderInline(text: string): string {
  // Prose that already holds a private-use character could not be told apart from a placeholder. It is
  // rendered piece by piece between tags, where a marker pair around a tag shows as literal asterisks.
  if (PLACEHOLDER.test(text)) return renderPiecewise(text);

  const chips: string[] = [];
  const flat = text.replace(ENTITY_TAG, (tag: string, inner: string) => {
    const chip = chipHtml(tag, inner);
    // A malformed tag still shows its words; it just doesn't become a chip.
    if (chip === null || chips.length >= MAX_CHIPS) return inner;
    chips.push(chip);
    return String.fromCharCode(FIRST_PLACEHOLDER + chips.length - 1);
  });
  return formatted(flat, chips);
}

function renderPiecewise(text: string): string {
  let html = "";
  let cursor = 0;
  for (const match of text.matchAll(ENTITY_TAG)) {
    const [tag, inner = ""] = match;
    html += formatted(text.slice(cursor, match.index), []);
    html += chipHtml(tag, inner) ?? formatted(inner, []);
    cursor = match.index + tag.length;
  }
  return html + formatted(text.slice(cursor), []);
}

/** The chip for one entity tag, or null when the tag is malformed. */
function chipHtml(tag: string, inner: string): string | null {
  const guid = parseGuid(GUID_ATTR.exec(tag)?.[1] ?? "");
  if (guid === null || inner.includes("<")) return null;
  const repo = REPO_ATTR.exec(tag)?.[1] ?? "";
  return (
    `<span class="ent" contenteditable="false" data-guid="${guid}" data-repo="${escapeHtml(repo)}">` +
    `${escapeHtml(inner)}</span>`
  );
}

function formatted(text: string, chips: readonly string[]): string {
  let html = "";
  for (const run of parseRuns(text)) {
    let piece = escapeHtml(run.text)
      .replaceAll("\n", "<br>")
      .replace(PLACEHOLDERS, (c) => chips[c.charCodeAt(0) - FIRST_PLACEHOLDER] ?? c);
    // Innermost first: the C# nests strong > em > u > s.
    if (run.style & Style.Strikethrough) piece = `<s>${piece}</s>`;
    if (run.style & Style.Underline) piece = `<u>${piece}</u>`;
    if (run.style & Style.Italic) piece = `<em>${piece}</em>`;
    if (run.style & Style.Bold) piece = `<strong>${piece}</strong>`;
    html += piece;
  }
  return html;
}

/**
 * Guid.TryParse for the N, D, B and P formats, as lowercase D. .NET also takes the X format ("{0x…,0x…,…}")
 * and "0x" or "+" inside a group; those are malformed here.
 */
function parseGuid(value: string): string | null {
  const text = netTrim(value);
  const bare = /^\{.*-.*\}$|^\(.*-.*\)$/.test(text) ? text.slice(1, -1) : text;
  const dashed = /^([0-9a-f]{8})-([0-9a-f]{4})-([0-9a-f]{4})-([0-9a-f]{4})-([0-9a-f]{12})$/i;
  const plain = /^([0-9a-f]{8})([0-9a-f]{4})([0-9a-f]{4})([0-9a-f]{4})([0-9a-f]{12})$/i;
  const groups = dashed.exec(bare) ?? plain.exec(bare);
  return groups ? groups.slice(1).join("-").toLowerCase() : null;
}

function netTrim(text: string): string {
  return text.replace(NET_TRIM, "");
}

function escapeHtml(text: string): string {
  return text.replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;").replaceAll('"', "&quot;");
}

// ── Edited DOM to tagged prose (writer.js) ───────────────────────────────────

// Every tag a browser may emit for a style, and the markers parseRuns reads it back from.
const BOLD = { flag: Style.Bold, open: "**", close: "**" };
const ITALIC = { flag: Style.Italic, open: "*", close: "*" };
const UNDERLINE = { flag: Style.Underline, open: "<u>", close: "</u>" };
const STRIKE = { flag: Style.Strikethrough, open: "~~", close: "~~" };
const EMPHASIS = new Map<string, { flag: number; open: string; close: string }>([
  ["STRONG", BOLD],
  ["B", BOLD],
  ["EM", ITALIC],
  ["I", ITALIC],
  ["U", UNDERLINE],
  ["S", STRIKE],
  ["STRIKE", STRIKE],
  ["DEL", STRIKE],
]);

/**
 * The tagged prose for the children of container: the editor element, or a cloned selection. Only reads the
 * DOM. An element it doesn't know contributes its text.
 */
export function toTagged(container: ParentNode): string {
  const paragraphs: string[] = [];
  collectParagraphs(container, paragraphs);
  // contenteditable emits U+00A0 for a typed run of spaces; stored, it would break every text match.
  return paragraphs
    .map((paragraph) => paragraph.replaceAll("\u00A0", " ").trimEnd())
    .filter((paragraph) => paragraph !== "")
    .join("\n\n");
}

// A run of consecutive inline siblings is one paragraph: after select-all and delete, Chromium types straight
// into the host with no <p>. A block that holds blocks is walked into, not flattened.
function collectParagraphs(container: ParentNode, paragraphs: string[]): void {
  let run = "";
  const flush = (): void => {
    paragraphs.push(run);
    run = "";
  };

  for (const child of container.childNodes) {
    if (isElement(child) && isBlock(child)) {
      flush();
      if (Array.from(child.children).some(isBlock)) collectParagraphs(child, paragraphs);
      else paragraphs.push(serializeNode(child, Style.None));
    } else if (isElement(child) && !isChip(child) && child.querySelector("p, div")) {
      // An inline element around paragraphs: each keeps its own, and the wrapper's emphasis is dropped.
      flush();
      collectParagraphs(child, paragraphs);
    } else {
      run += serializeNode(child, Style.None);
    }
  }
  flush();
}

/** active is the styles already open, so a <b> inside a <b> doesn't emit a "**" that would close the first. */
function serializeNode(node: Node, active: number): string {
  if (node.nodeType === Node.TEXT_NODE) return node.nodeValue ?? "";
  if (!isElement(node)) return "";
  if (node.tagName === "BR") return "\n";

  if (isChip(node)) {
    const guid = node.getAttribute("data-guid") ?? "";
    const repo = node.getAttribute("data-repo") ?? "";
    const inner = node.textContent;
    return guid ? `<entity repo="${escapeHtml(repo)}" guid="${escapeHtml(guid)}">${inner}</entity>` : inner;
  }

  const emphasis = EMPHASIS.get(node.tagName);
  const opens = emphasis !== undefined && (active & emphasis.flag) === 0;
  const inside = opens ? active | emphasis.flag : active;
  let inner = "";
  for (const child of node.childNodes) inner += serializeNode(child, inside);

  // An empty <em> left behind by a deletion must not become a stray "**".
  const body = inner.trim();
  if (!opens || body === "") return inner;

  // Whitespace goes outside the markers: double-clicking a word selects its trailing space too.
  const lead = inner.slice(0, inner.length - inner.trimStart().length);
  const trail = inner.slice(inner.trimEnd().length);
  return lead + emphasis.open + body + emphasis.close + trail;
}

function isElement(node: Node): node is Element {
  return node.nodeType === Node.ELEMENT_NODE;
}

function isChip(element: Element): boolean {
  return element.classList.contains("ent");
}

function isBlock(element: Element): boolean {
  return (element.tagName === "P" || element.tagName === "DIV") && !isChip(element);
}
