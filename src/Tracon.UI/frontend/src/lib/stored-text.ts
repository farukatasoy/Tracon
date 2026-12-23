/** A trimmed text, or `null` when nothing is left. */
export function orNull(text: string): string | null {
  const trimmed = text.trim();

  return trimmed.length > 0 ? trimmed : null;
}

/**
 * The text a full-replace save sends for a field a text box holds. An untouched box goes back as
 * the record stored it, spaces and line ends included; a changed one is trimmed.
 */
export function keepStored(text: string, stored: string | null | undefined): string | null {
  return text === (stored ?? '') ? (stored ?? null) : orNull(text);
}

/**
 * The same rule for a value the server requires, such as a name: as stored while untouched,
 * trimmed once changed.
 */
export function trimUnlessStored(text: string, stored: string | undefined): string {
  return text === stored ? text : text.trim();
}
