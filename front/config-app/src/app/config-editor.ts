import { Component, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { Observable } from 'rxjs';
import { firstValueFrom } from 'rxjs';
import {
  ChangeResult,
  ConfigApi,
  ConfigDocument,
  FileEntry,
  Resolution,
  configError,
} from './config-api';
import {
  canWriteFolders,
  pickFolder,
  pickedFolderName,
  readPickedFiles,
  writeToFolder,
} from './config-folder';
import { JsonEditor } from './json-editor';

export type ConfigView = 'document' | 'values' | 'resolved';

/** What the last action said: a success, an error, or a conflict (someone else changed what was being edited). */
interface Message {
  kind: 'ok' | 'error' | 'conflict';
  text: string;
}

/** A value being edited in the Values view; `version` null for a new key (it must not exist yet). */
/** An import checked by a dry run, waiting for the user to confirm it. */
interface ImportPreview {
  folder: string | null;
  files: { name: string; document: string }[];
  remove: boolean;
  entries: FileEntry[];
}

interface ValueEdit {
  key: string;
  text: string;
  version: number | null;
}

/**
 * One environment's configuration store: its collections (JSON documents), edited whole in a JSON editor or one value
 * at a time, and resolved (references replaced) on demand. A save is refused when a value it was edited from changed
 * meanwhile; the editor says so and offers to reload.
 */
@Component({
  selector: 'app-config-editor',
  imports: [JsonEditor, NgTemplateOutlet],
  templateUrl: './config-editor.html',
  styleUrl: './config-editor.css',
})
export class ConfigEditor {
  private readonly api = inject(ConfigApi);

  /** The store's metadata version: the collection list is read again when it changes. */
  readonly metadataVersion = input(0);
  /** The latest version of collections (at least the open one), to notice changes made by others. */
  readonly dataVersions = input<ReadonlyMap<string, number>>(new Map());
  /** The collection opened (null: none), for the caller to follow its version. */
  readonly opened = output<string | null>();

  protected readonly collections = signal<string[] | null>(null);
  protected readonly listError = signal<string | null>(null);
  protected readonly selected = signal<string | null>(null);
  protected readonly doc = signal<ConfigDocument | null>(null);
  protected readonly draft = signal('');
  protected readonly view = signal<ConfigView>('document');
  protected readonly busy = signal(false);
  protected readonly message = signal<Message | null>(null);

  protected readonly resolution = signal<Resolution | null>(null);
  protected readonly resolveError = signal<string | null>(null);
  /** Values resolved one by one in the Values view, by key: the resolved JSON, or the error. */
  protected readonly resolvedValues = signal<
    ReadonlyMap<string, { json?: string; error?: string }>
  >(new Map());

  protected readonly editing = signal<ValueEdit | null>(null);
  protected readonly newCollection = signal('');
  protected readonly renaming = signal<string | null>(null);

  /** The Files panel (export to a folder, import from one) is shown instead of a collection. */
  protected readonly filesOpen = signal(false);
  protected readonly canWriteFolders = canWriteFolders();
  protected readonly zipUrl = this.api.exportZipUrl;
  protected readonly removeOnExport = signal(false);
  protected readonly removeOnImport = signal(false);
  protected readonly filesBusy = signal(false);
  protected readonly filesError = signal<string | null>(null);
  protected readonly importPreview = signal<ImportPreview | null>(null);
  /** What the last export or import did. */
  protected readonly filesReport = signal<{ title: string; entries: FileEntry[] } | null>(null);

  /** A new value is being typed in (its row is shown instead of the Add button). */
  protected readonly adding = computed(() => this.editing()?.version === null);

  protected readonly dirty = computed(
    () => this.doc() !== null && this.draft() !== this.doc()!.document,
  );

  /** Why the draft can not be saved (not JSON, or not an object), or null. */
  protected readonly draftError = computed(() => {
    try {
      const value: unknown = JSON.parse(this.draft());
      return value !== null && typeof value === 'object' && !Array.isArray(value)
        ? null
        : 'A configuration document is a JSON object.';
    } catch (e) {
      return (e as Error).message;
    }
  });

  /** The version of this node's copy, when it is ahead of the document shown: someone changed it meanwhile. */
  protected readonly newerVersion = computed(() => {
    const doc = this.doc();
    const remote = doc ? this.dataVersions().get(doc.name) : undefined;
    return doc && remote !== undefined && remote > doc.version ? remote : null;
  });

  constructor() {
    effect(() => {
      this.metadataVersion();
      untracked(() => this.loadList());
    });

    // A change made elsewhere: shown again at once if nothing is being edited here, else announced.
    effect(() => {
      if (
        this.newerVersion() !== null &&
        untracked(() => !this.dirty() && !this.editing() && !this.busy())
      ) {
        untracked(() => this.reload(true));
      }
    });
  }

  protected loadList(): void {
    this.api.list().subscribe({
      next: (list) => {
        this.collections.set(list.collections);
        this.listError.set(null);
        const selected = this.selected();
        if (selected !== null && !list.collections.includes(selected)) {
          this.select(null);
        }
      },
      error: (e) => this.listError.set(configError(e).error),
    });
  }

  protected select(name: string | null): void {
    if (name !== null && name === this.selected()) {
      return;
    }

    if (this.dirty() && !confirm(`Drop the unsaved changes to '${this.selected()}'?`)) {
      return;
    }

    this.filesOpen.set(false);
    this.selected.set(name);
    this.opened.emit(name);
    this.doc.set(null);
    this.draft.set('');
    this.message.set(null);
    this.renaming.set(null);
    this.clearValueState();
    if (name !== null) {
      this.reload(false);
    }
  }

  /** Reads the selected document again; `quiet` keeps the current message (a refresh, not an action). */
  protected reload(quiet: boolean): void {
    const name = this.selected();
    if (name === null) {
      return;
    }

    this.api.read(name).subscribe({
      next: (doc) => {
        if (this.selected() !== name) {
          return;
        }

        // the editor keeps \n only: a server on Windows writes \r\n, which would look like an edit
        const normalized = {
          ...doc,
          document: lf(doc.document),
          values: doc.values.map((v) => ({ ...v, json: lf(v.json) })),
        };
        this.doc.set(normalized);
        this.draft.set(normalized.document);
        this.clearValueState();
        if (!quiet) {
          this.message.set(null);
        }

        if (this.view() === 'resolved') {
          this.resolve();
        }
      },
      error: (e) => this.message.set({ kind: 'error', text: configError(e).error }),
    });
  }

  protected show(view: ConfigView): void {
    this.view.set(view);
    if (view === 'resolved') {
      this.resolve();
    }
  }

  protected format(): void {
    try {
      this.draft.set(JSON.stringify(JSON.parse(this.draft()), null, 2) + '\n');
    } catch {
      // draftError already says why
    }
  }

  protected revert(): void {
    this.draft.set(this.doc()?.document ?? '');
    this.message.set(null);
  }

  /** Saves the whole draft, on condition that every value it was edited from is unchanged. */
  protected save(): void {
    const doc = this.doc();
    if (!doc || this.draftError()) {
      return;
    }

    const versions = Object.fromEntries(doc.values.map((v) => [v.key, v.version]));
    this.run(this.api.save(doc.name, this.draft(), versions), 'Saved');
  }

  protected startEdit(key: string, json: string, version: number): void {
    this.editing.set({ key, text: json, version });
  }

  protected startAdd(): void {
    this.editing.set({ key: '', text: '', version: null });
  }

  protected setEditKey(key: string): void {
    this.editing.update((e) => (e ? { ...e, key } : e));
  }

  protected setEditText(text: string): void {
    this.editing.update((e) => (e ? { ...e, text } : e));
  }

  /** Saves the value being edited: an existing one only if unchanged since read, a new one only if still absent. */
  protected saveValue(): void {
    const name = this.selected();
    const edit = this.editing();
    if (name === null || !edit || !edit.key.trim()) {
      return;
    }

    this.run(
      this.api.setValue(name, edit.key.trim(), edit.text, edit.version ?? 0),
      `Saved '${edit.key.trim()}'`,
    );
  }

  protected deleteValue(key: string, version: number): void {
    const name = this.selected();
    if (name === null || !confirm(`Delete '${key}' from '${name}'?`)) {
      return;
    }

    this.run(this.api.deleteValue(name, key, version), `Deleted '${key}'`);
  }

  protected resolveValue(key: string): void {
    const name = this.selected();
    if (name === null) {
      return;
    }

    this.api.resolve(name, key).subscribe({
      next: (r) => this.resolvedValues.update((m) => new Map(m).set(key, { json: r.json })),
      error: (e) =>
        this.resolvedValues.update((m) => new Map(m).set(key, { error: configError(e).error })),
    });
  }

  protected resolve(): void {
    const name = this.selected();
    if (name === null) {
      return;
    }

    this.api.resolve(name).subscribe({
      next: (r) => {
        this.resolution.set(r);
        this.resolveError.set(null);
      },
      error: (e) => {
        this.resolution.set(null);
        this.resolveError.set(configError(e).error);
      },
    });
  }

  protected resolvedVersions(r: Resolution): string {
    return Object.entries(r.versions)
      .map(([collection, version]) => `${collection} v${version}`)
      .join(' · ');
  }

  protected create(): void {
    const name = this.newCollection().trim();
    if (!name) {
      return;
    }

    this.busy.set(true);
    this.api.create(name, null).subscribe({
      next: () => {
        this.busy.set(false);
        this.newCollection.set('');
        this.collections.update((c) => (c && !c.includes(name) ? [...c, name] : c));
        this.select(name);
        this.message.set({ kind: 'ok', text: `Created '${name}'` });
      },
      error: (e) => this.fail(e),
    });
  }

  protected rename(): void {
    const name = this.selected();
    const newName = this.renaming()?.trim();
    if (name === null || !newName || newName === name) {
      this.renaming.set(null);
      return;
    }

    this.busy.set(true);
    this.api.rename(name, newName).subscribe({
      next: () => {
        this.busy.set(false);
        this.renaming.set(null);
        this.collections.update((c) => c?.map((n) => (n === name ? newName : n)) ?? c);
        this.selected.set(newName);
        this.reload(true);
        this.message.set({ kind: 'ok', text: `Renamed to '${newName}'` });
      },
      error: (e) => this.fail(e),
    });
  }

  protected remove(): void {
    const name = this.selected();
    if (name === null || !confirm(`Remove the collection '${name}' and every value in it?`)) {
      return;
    }

    this.busy.set(true);
    this.api.remove(name).subscribe({
      next: () => {
        this.busy.set(false);
        this.collections.update((c) => c?.filter((n) => n !== name) ?? c);
        this.selected.set(null);
        this.doc.set(null);
        this.message.set({ kind: 'ok', text: `Removed '${name}'` });
      },
      error: (e) => this.fail(e),
    });
  }

  /** Runs a data change, then reads the document again; a conflict keeps the draft so nothing typed is lost. */
  private run(change: Observable<ChangeResult>, done: string): void {
    this.busy.set(true);
    change.subscribe({
      next: (result) => {
        this.busy.set(false);
        this.editing.set(null);
        this.message.set(
          result.status === 'unchanged'
            ? { kind: 'ok', text: 'Nothing changed' }
            : result.status === 'notReplicated'
              ? {
                  kind: 'error',
                  text: `${done} as v${result.version} on the master, but no replica confirmed it yet`,
                }
              : { kind: 'ok', text: `${done} as v${result.version}` },
        );
        this.reload(true);
      },
      error: (e) => this.fail(e),
    });
  }

  private fail(failure: unknown): void {
    this.busy.set(false);
    const e = configError(failure);
    this.message.set(
      e.status === 409 && e.key
        ? {
            kind: 'conflict',
            text: `${e.error} Someone else changed it: reload to see their version (your edits stay until then).`,
          }
        : { kind: 'error', text: e.error },
    );
  }

  protected openFiles(): void {
    if (this.dirty() && !confirm(`Drop the unsaved changes to '${this.selected()}'?`)) {
      return;
    }

    this.selected.set(null);
    this.doc.set(null);
    this.draft.set('');
    this.message.set(null);
    this.filesOpen.set(true);
  }

  /** Writes every collection into a folder the user picks (Chrome, Edge). */
  protected async exportToFolder(): Promise<void> {
    await this.runFiles(async () => {
      const folder = await pickFolder();
      if (folder === null) {
        return;
      }

      const files = await firstValueFrom(this.api.exportAll());
      const entries = await writeToFolder(folder, files, this.removeOnExport());
      this.filesReport.set({ title: 'Exported', entries });
    });
  }

  /** Reads the top-level .json files of the folder picked, and asks the server what importing them would do. */
  protected async previewImport(input: HTMLInputElement): Promise<void> {
    const picked = [...(input.files ?? [])];
    input.value = ''; // the same folder can be picked again
    if (picked.length === 0) {
      return;
    }

    await this.runFiles(async () => {
      const files = await readPickedFiles(picked);
      const remove = this.removeOnImport();
      if (files.length === 0 && remove) {
        throw new Error('No .json file in that folder: an import would remove every collection.');
      }

      const entries = await firstValueFrom(this.api.importAll(files, remove, true));
      this.importPreview.set({ folder: pickedFolderName(picked), files, remove, entries });
    });
  }

  protected async confirmImport(): Promise<void> {
    const preview = this.importPreview();
    if (preview === null) {
      return;
    }

    await this.runFiles(async () => {
      const entries = await firstValueFrom(this.api.importAll(preview.files, preview.remove, false));
      this.importPreview.set(null);
      this.filesReport.set({ title: 'Imported', entries });
      this.loadList();
    });
  }

  /** Counts per action, e.g. "2 written, 1 unchanged". */
  protected summary(entries: FileEntry[]): string {
    const counts = new Map<string, number>();
    for (const e of entries) {
      counts.set(this.label(e), (counts.get(this.label(e)) ?? 0) + 1);
    }

    return [...counts].map(([action, count]) => `${count} ${action}`).join(', ') || 'nothing';
  }

  /** An action as shown: an extra file or collection is kept. */
  protected label(entry: FileEntry): string {
    return entry.action === 'extra' ? 'kept' : entry.action;
  }

  protected hasFailures(entries: FileEntry[]): boolean {
    return entries.some((e) => e.action === 'failed');
  }

  private async runFiles(work: () => Promise<void>): Promise<void> {
    this.filesBusy.set(true);
    this.filesError.set(null);
    this.filesReport.set(null);
    try {
      await work();
    } catch (e) {
      this.filesError.set(e instanceof Error && !('status' in e) ? e.message : configError(e).error);
    } finally {
      this.filesBusy.set(false);
    }
  }

  private clearValueState(): void {
    this.editing.set(null);
    this.resolvedValues.set(new Map());
    this.resolution.set(null);
    this.resolveError.set(null);
  }
}

/** Text with \n line endings, as the editor keeps it. */
function lf(text: string): string {
  return text.replace(/\r\n?/g, '\n');
}
