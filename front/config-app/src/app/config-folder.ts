import { ExportFile, FileEntry } from './config-api';

/**
 * A folder the browser lets the page write to (File System Access API: Chrome and Edge, after the user picked it and
 * allowed writing). Only what the export uses.
 */
export interface FolderHandle {
  values(): AsyncIterable<{ kind: string; name: string }>;
  getFileHandle(name: string, options?: { create?: boolean }): Promise<FolderFile>;
  removeEntry(name: string): Promise<void>;
}

export interface FolderFile {
  getFile(): Promise<{ text(): Promise<string> }>;
  /** Writes to a copy, swapped in at close: never a half-written file. */
  createWritable(): Promise<{ write(data: string): Promise<void>; close(): Promise<void> }>;
}

type FolderPicker = (options: { id?: string; mode: 'readwrite' }) => Promise<FolderHandle>;

/** The browser can write into a folder the user picks (else the export is a zip download). */
export function canWriteFolders(): boolean {
  return typeof (window as { showDirectoryPicker?: unknown }).showDirectoryPicker === 'function';
}

/** Asks the user for a folder to write to; null if they cancelled. */
export async function pickFolder(): Promise<FolderHandle | null> {
  const picker = (window as unknown as { showDirectoryPicker: FolderPicker }).showDirectoryPicker;
  try {
    return await picker({ id: 'mycelis-config', mode: 'readwrite' });
  } catch (e) {
    if (e instanceof DOMException && e.name === 'AbortError') {
      return null;
    }

    throw e;
  }
}

/**
 * Writes the exported files into `folder`, as the console's export-all does: a file that already holds the same
 * document (line endings aside) is left untouched, nothing but the top-level .json files is read or touched, and the
 * .json files of no collection are listed, or deleted with `remove`.
 */
export async function writeToFolder(
  folder: FolderHandle,
  files: ExportFile[],
  remove: boolean,
): Promise<FileEntry[]> {
  const existing = new Map<string, string>(); // lower case → name: the file systems of Windows and macOS ignore case
  for await (const entry of folder.values()) {
    if (entry.kind === 'file' && isJsonFile(entry.name)) {
      existing.set(entry.name.toLowerCase(), entry.name);
    }
  }

  const entries: FileEntry[] = [];
  for (const file of files) {
    const entry = { collection: file.collection, file: file.file, version: file.version };
    if (file.document === null) {
      entries.push({ ...entry, action: 'failed', error: file.error ?? 'could not be read' });
      continue;
    }

    try {
      const name = existing.get(file.file.toLowerCase());
      if (name !== undefined) {
        const current = await (await (await folder.getFileHandle(name)).getFile()).text();
        if (lf(current) === file.document) {
          entries.push({ ...entry, action: 'unchanged', error: null });
          continue;
        }
      }

      const writable = await (await folder.getFileHandle(name ?? file.file, { create: true })).createWritable();
      await writable.write(file.document);
      await writable.close();
      entries.push({ ...entry, action: 'written', error: null });
    } catch (e) {
      entries.push({ ...entry, action: 'failed', error: (e as Error).message });
    }
  }

  const written = new Set(files.map((f) => f.file.toLowerCase()));
  for (const [lower, name] of existing) {
    if (written.has(lower)) {
      continue;
    }

    const entry = { collection: collectionName(name), file: name, version: null };
    if (!remove) {
      entries.push({ ...entry, action: 'extra', error: null });
      continue;
    }

    try {
      await folder.removeEntry(name);
      entries.push({ ...entry, action: 'deleted', error: null });
    } catch (e) {
      entries.push({ ...entry, action: 'failed', error: (e as Error).message });
    }
  }

  return entries;
}

/**
 * The top-level .json files of a folder picked with `<input type="file" webkitdirectory>`, which gives every file
 * under it: the sub-folders' files (a path with more than one /) are left out, as the console's import-all does.
 */
export async function readPickedFiles(
  files: Iterable<File>,
): Promise<{ name: string; document: string }[]> {
  const picked = [...files].filter(
    (f) => isJsonFile(f.name) && (f.webkitRelativePath || f.name).split('/').length <= 2,
  );
  return Promise.all(picked.map(async (f) => ({ name: f.name, document: await f.text() })));
}

/** The folder's name, from the files picked with it. */
export function pickedFolderName(files: Iterable<File>): string | null {
  for (const file of files) {
    const path = file.webkitRelativePath;
    if (path.includes('/')) {
      return path.slice(0, path.indexOf('/'));
    }
  }

  return null;
}

/** The collection of a file name: %XX (UTF-8) decoded, as the server's ConfigFiles.CollectionName. */
export function collectionName(file: string): string {
  const escaped = file.slice(0, -'.json'.length);
  const bytes: number[] = [];
  const encoder = new TextEncoder();
  for (let i = 0; i < escaped.length; i++) {
    const hex = escaped.slice(i + 1, i + 3);
    if (escaped[i] === '%' && i + 2 < escaped.length && /^[0-9a-fA-F]{2}$/.test(hex)) {
      bytes.push(parseInt(hex, 16));
      i += 2;
    } else {
      const char = String.fromCodePoint(escaped.codePointAt(i)!);
      bytes.push(...encoder.encode(char));
      i += char.length - 1;
    }
  }

  return new TextDecoder().decode(new Uint8Array(bytes));
}

function isJsonFile(name: string): boolean {
  return name.toLowerCase().endsWith('.json') && name.length > '.json'.length;
}

function lf(text: string): string {
  return text.replace(/\r\n?/g, '\n');
}
