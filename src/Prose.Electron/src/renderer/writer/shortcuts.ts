import { useShortcut } from "@mindattic/electron-react";
import type { RefObject } from "react";

/** The writer's two views of a beat, as EditorMode: the rendered prose, or its raw markup. */
export type EditorMode = "display" | "markdown";

/** The emphasis commands, by their document.execCommand names. */
export type FormatCommand = "bold" | "italic" | "underline" | "strikeThrough";

/** Each command's name and shortcut, shared by the toolbar's tooltips and useFormattingShortcuts. */
export const formats: Readonly<Record<FormatCommand, { readonly label: string; readonly keys: string }>> = {
  bold: { label: "Bold", keys: "Ctrl+B" },
  italic: { label: "Italic", keys: "Ctrl+I" },
  underline: { label: "Underline", keys: "Ctrl+U" },
  strikeThrough: { label: "Strikethrough", keys: "Ctrl+Shift+X" },
};

/**
 * What the menu bar and the shortcuts ask of the beat editor. A toolbar button reached by keyboard has taken focus,
 * so each command first puts focus and the last selection back in the prose.
 */
export interface EditorCommands {
  /** Display mode toggles the style on the selection; markdown mode wraps the selection in its markers. */
  format(command: FormatCommand): void;
  /** Types text over the selection, in either mode. */
  insert(text: string): void;
}

/**
 * Ctrl+B, Ctrl+I, Ctrl+U and Ctrl+Shift+X while focus is inside `surface`, so they never reach the prose from
 * another field. `surface` is the element around the editor: it must be mounted whenever `enabled` is true, and stay
 * the same element when the mode changes.
 */
export function useFormattingShortcuts(
  surface: RefObject<HTMLElement | null>,
  editor: RefObject<EditorCommands | null>,
  enabled: boolean,
): void {
  const options = { scope: surface, enabled, allowInInputs: true };
  useShortcut(formats.bold.keys, () => editor.current?.format("bold"), options);
  useShortcut(formats.italic.keys, () => editor.current?.format("italic"), options);
  useShortcut(formats.underline.keys, () => editor.current?.format("underline"), options);
  useShortcut(formats.strikeThrough.keys, () => editor.current?.format("strikeThrough"), options);
}
