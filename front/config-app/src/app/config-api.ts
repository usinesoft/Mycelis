import { Injectable, inject, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse, HttpParams } from '@angular/common/http';
import { Observable, map } from 'rxjs';

/** Shapes of the configuration application's API (see back/src/Mycelis.Config.App/ConfigApi.cs). */
export interface CollectionList {
  collections: string[];
  metadataVersion: number;
}

export interface ConfigValue {
  key: string;
  /** The version of the change that last put the value: sent back to change it only if nobody else did meanwhile. */
  version: number;
  /** The value's JSON, indented. */
  json: string;
}

export interface ConfigDocument {
  name: string;
  /** The collection's version on its master when read. */
  version: number;
  master: string | null;
  /** The whole document, indented. */
  document: string;
  values: ConfigValue[];
}

export interface ChangeResult {
  /** done, unchanged, or notReplicated (applied on the master, no replica confirmed it yet). */
  status: string;
  version: number;
}

export interface Resolution {
  json: string;
  /** The version of every collection the resolution read. */
  versions: Record<string, number>;
}

/** A collection as a file of an export: its document (\n line endings), or why it could not be read. */
export interface ExportFile {
  collection: string;
  /** The file's name: the collection's name and .json, with %XX for what a file system may refuse. */
  file: string;
  version: number | null;
  document: string | null;
  error: string | null;
}

export type FileAction = 'written' | 'unchanged' | 'extra' | 'deleted' | 'failed';

/** What an import or export did, or would do (dry run), with one collection or file. */
export interface FileEntry {
  collection: string;
  file: string;
  action: FileAction;
  version: number | null;
  error: string | null;
}

/** An error answer: for a conflict (409), the value that changed and its version now (0: removed). */
export interface ConfigError {
  error: string;
  key?: string | null;
  version?: number | null;
}

/** The error of a failed call, from its answer or from the transport. */
export function configError(failure: unknown): ConfigError & { status: number } {
  if (failure instanceof HttpErrorResponse) {
    const body = failure.error as Partial<ConfigError> | null;
    if (body && typeof body === 'object' && typeof body.error === 'string') {
      return { status: failure.status, error: body.error, key: body.key, version: body.version };
    }

    return {
      status: failure.status,
      error: failure.status === 0 ? 'The application does not answer.' : failure.message,
    };
  }

  return { status: 0, error: String(failure) };
}

/** The environment the API calls go to (`env=`, added by the application's interceptor); null: none named. */
@Injectable({ providedIn: 'root' })
export class CurrentEnvironment {
  readonly name = signal<string | null>(null);
}

/** For the UI's refresh: the store's metadata version, and the open collection's version (null: unknown). */
export interface StoreStatus {
  metadataVersion: number;
  version: number | null;
}

/**
 * A configuration store, through the application's HTTP API (the environment is added to every call by the
 * application's interceptor). Names and keys go in query strings: they may hold anything.
 */
@Injectable({ providedIn: 'root' })
export class ConfigApi {
  private readonly http = inject(HttpClient);
  private readonly environment = inject(CurrentEnvironment);

  status(name: string | null): Observable<StoreStatus> {
    return this.http.get<StoreStatus>('/api/config/status', name === null ? {} : { params: { name } });
  }

  list(): Observable<CollectionList> {
    return this.http.get<CollectionList>('/api/config/collections');
  }

  create(name: string, document: string | null): Observable<ChangeResult> {
    return this.http.post<ChangeResult>('/api/config/collections', { name, document });
  }

  read(name: string): Observable<ConfigDocument> {
    return this.http.get<ConfigDocument>('/api/config/collection', { params: { name } });
  }

  /** Saves the whole document, on condition that the values it was edited from are unchanged (`versions`, as read). */
  save(name: string, document: string, versions: Record<string, number>): Observable<ChangeResult> {
    return this.http.put<ChangeResult>(
      '/api/config/collection',
      { document, versions },
      { params: { name } },
    );
  }

  remove(name: string): Observable<ChangeResult> {
    return this.http.delete<ChangeResult>('/api/config/collection', { params: { name } });
  }

  rename(name: string, newName: string): Observable<ChangeResult> {
    return this.http.post<ChangeResult>('/api/config/rename', { name, newName });
  }

  resolve(name: string, key?: string): Observable<Resolution> {
    let params = new HttpParams().set('name', name);
    if (key !== undefined) {
      params = params.set('key', key);
    }

    return this.http.get<Resolution>('/api/config/resolve', { params });
  }

  /** Every collection as a file (refused with 409 when two names differ only by case: one file on Windows). */
  exportAll(): Observable<ExportFile[]> {
    return this.http
      .get<{ files: ExportFile[] }>('/api/config/export')
      .pipe(map((answer) => answer.files));
  }

  /** The address of the same files as a zip, for browsers that can not write to a folder (a link: env in it). */
  get exportZipUrl(): string {
    const name = this.environment.name();
    return name === null ? '/api/config/export.zip' : `/api/config/export.zip?env=${encodeURIComponent(name)}`;
  }

  /**
   * Replaces each collection with the document of its file (created if needed); every file is checked first and
   * nothing is imported if one fails (422). `remove`: also remove the collections with no file; `dryRun`: change
   * nothing, answer what would be done.
   */
  importAll(
    files: { name: string; document: string }[],
    remove: boolean,
    dryRun: boolean,
  ): Observable<FileEntry[]> {
    return this.http
      .post<{ entries: FileEntry[] }>('/api/config/import', { files, delete: remove, dryRun })
      .pipe(map((answer) => answer.entries));
  }

  /** Sets one value (JSON, or text stored as a string) if it still has `version` (0: must not exist; null: any). */
  setValue(
    name: string,
    key: string,
    value: string,
    version: number | null,
  ): Observable<ChangeResult> {
    return this.http.put<ChangeResult>(
      '/api/config/value',
      { key, value, version },
      { params: { name } },
    );
  }

  deleteValue(name: string, key: string, version: number | null): Observable<ChangeResult> {
    let params = new HttpParams().set('name', name).set('key', key);
    if (version !== null) {
      params = params.set('version', version);
    }

    return this.http.delete<ChangeResult>('/api/config/value', { params });
  }
}
