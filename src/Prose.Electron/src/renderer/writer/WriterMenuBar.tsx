import { Toolbar, ToolButton, usePersistedState, useTheme, type ToolbarItem } from "@mindattic/electron-react";
import { scale as tokens } from "@mindattic/electron-tokens";
import { useLayoutEffect, useMemo, type CSSProperties, type RefObject } from "react";
import { formats, useFormattingShortcuts, type EditorCommands, type EditorMode, type FormatCommand } from "./shortcuts";

export interface WriterMenuBarProps {
  /** The beat editor the formatting commands go to. */
  readonly editor: RefObject<EditorCommands | null>;
  /** The element around the editor, where the formatting shortcuts work; see useFormattingShortcuts. */
  readonly surface: RefObject<HTMLElement | null>;
  /** A beat is open: shows the view modes and the formatting toolbar. */
  readonly hasBeat: boolean;
  readonly mode: EditorMode;
  readonly onModeChange: (mode: EditorMode) => void;
  /** The styles at the caret, shown as pressed. */
  readonly activeFormats: ReadonlySet<FormatCommand>;
}

const glyphs: Readonly<Record<FormatCommand, { readonly text: string; readonly style: CSSProperties }>> = {
  bold: { text: "B", style: { fontWeight: 700 } },
  italic: { text: "I", style: { fontStyle: "italic" } },
  underline: { text: "U", style: { textDecoration: "underline" } },
  strikeThrough: { text: "S", style: { textDecoration: "line-through" } },
};

const commands: readonly FormatCommand[] = ["bold", "italic", "underline", "strikeThrough"];

const barStyle: CSSProperties = {
  display: "flex",
  flexWrap: "wrap",
  alignItems: "center",
  justifyContent: "flex-end",
  gap: "var(--ma-space-6)",
  padding: "var(--ma-space-2) var(--ma-space-4)",
  background: "var(--ma-chrome)",
};
const groupStyle: CSSProperties = { display: "flex", alignItems: "center", gap: "var(--ma-space-1)" };
const percentStyle: CSSProperties = { minWidth: "3.2em", textAlign: "center", color: "var(--ma-muted)" };

/** The chrome above the editor: view mode, text size, theme and the formatting toolbar. */
export function WriterMenuBar({ editor, surface, hasBeat, mode, onModeChange, activeFormats }: WriterMenuBarProps) {
  const [textSize, stepTextSize] = useTextSize();
  // The Shell saves the theme choice and shares it with its Settings page and the app's other windows.
  const { theme, themes, setTheme } = useTheme();
  const dark = themes.find((t) => t.name === theme)?.kind !== "light";

  useFormattingShortcuts(surface, editor, hasBeat);

  const formatting = useMemo<ToolbarItem[]>(
    () => [
      ...commands.map((command): ToolbarItem => {
        const { label, keys } = formats[command];
        return {
          id: command,
          type: "toggle",
          label,
          title: `${label} (${keys})`,
          icon: <Glyph {...glyphs[command]} />,
          pressed: activeFormats.has(command),
          onClick: () => editor.current?.format(command),
        };
      }),
      { id: "em-dash-separator", type: "separator" },
      {
        id: "em-dash",
        label: "Insert an em dash",
        icon: <Glyph text="—" />,
        onClick: () => editor.current?.insert("—"),
      },
    ],
    [activeFormats, editor],
  );

  return (
    <>
      <header style={barStyle}>
        {hasBeat && (
          <div role="group" aria-label="View mode" style={groupStyle}>
            <ToolButton
              toggle
              pressed={mode === "display"}
              onPressedChange={() => {
                onModeChange("display");
              }}
            >
              Display
            </ToolButton>
            <ToolButton
              toggle
              pressed={mode === "markdown"}
              onPressedChange={() => {
                onModeChange("markdown");
              }}
            >
              Markdown
            </ToolButton>
          </div>
        )}
        <div role="group" aria-label="Text size" style={groupStyle}>
          <ToolButton
            title="Smaller text"
            aria-label="Make the text smaller"
            onClick={() => {
              stepTextSize(-1);
            }}
          >
            A−
          </ToolButton>
          <span role="status" style={percentStyle}>
            {Math.round(textSize * 100)}%
          </span>
          <ToolButton
            title="Larger text"
            aria-label="Make the text larger"
            onClick={() => {
              stepTextSize(1);
            }}
          >
            A+
          </ToolButton>
        </div>
        <ToolButton
          toggle
          pressed={dark}
          onPressedChange={() => {
            setTheme(dark ? "light" : "dark");
          }}
          title="Light / dark"
          aria-label="Dark theme"
        >
          {dark ? "☀" : "☾"}
        </ToolButton>
      </header>
      {hasBeat && (
        // Cancelling mousedown keeps a click from taking focus, and with it the selection, out of the prose.
        <Toolbar
          label="Formatting"
          items={formatting}
          onMouseDown={(event) => {
            event.preventDefault();
          }}
        />
      )}
    </>
  );
}

/** A letter as a toolbar icon, in the text font: the kit draws icons in its icon font. */
function Glyph({ text, style }: { readonly text: string; readonly style?: CSSProperties }) {
  return <span style={{ fontFamily: "var(--ma-font-family)", ...style }}>{text}</span>;
}

// ── Text size ────────────────────────────────────────────────────────────────

const TEXT_SIZE_KEY = "prose.writer.scale";
const TEXT_SIZE_STEP = 0.1;
/** 200% is what WCAG 1.4.4 asks for; below 90% the buttons get too small to hit. */
const MIN_TEXT_SIZE = 0.9;
const MAX_TEXT_SIZE = 2;

/** To the nearest step, so repeated steps don't drift off it, and within the limits. */
function clampTextSize(size: number): number {
  const stepped = Math.round(size / TEXT_SIZE_STEP) * TEXT_SIZE_STEP;
  return Math.min(MAX_TEXT_SIZE, Math.max(MIN_TEXT_SIZE, stepped));
}

function readTextSize(text: string): number {
  return clampTextSize(Number(text) || 1);
}

/**
 * The saved text size as a multiplier, and a function that steps it down (-1) or up (1). It scales every kit font
 * size in the window, and is there as --ui-scale for sizes that aren't the kit's.
 */
function useTextSize(): [number, (direction: -1 | 1) => void] {
  const [size, setSize] = usePersistedState(TEXT_SIZE_KEY, 1, { deserialize: readTextSize });

  useLayoutEffect(() => {
    const root = document.documentElement.style;
    root.setProperty("--ui-scale", String(size));
    for (const [name, px] of Object.entries(tokens.text))
      root.setProperty(`--ma-text-${name}`, `${String(px * size)}px`);
  }, [size]);

  return [
    size,
    (direction) => {
      setSize((current) => clampTextSize(current + direction * TEXT_SIZE_STEP));
    },
  ];
}
