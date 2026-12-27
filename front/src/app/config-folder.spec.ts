import { ExportFile } from './config-api';
import { FolderHandle, collectionName, readPickedFiles, writeToFolder } from './config-folder';

/** A folder in memory, as the File System Access API shows one; names compared ignoring case, like Windows. */
class FakeFolder implements FolderHandle {
  readonly writes: string[] = [];

  constructor(
    readonly files: Map<string, string>,
    readonly folders: string[] = [],
  ) {}

  async *values() {
    for (const name of this.folders) {
      yield { kind: 'directory', name };
    }
    for (const name of this.files.keys()) {
      yield { kind: 'file', name };
    }
  }

  private find(name: string): string | undefined {
    return [...this.files.keys()].find((n) => n.toLowerCase() === name.toLowerCase());
  }

  async getFileHandle(name: string, options?: { create?: boolean }) {
    const actual = this.find(name) ?? (options?.create ? name : undefined);
    if (actual === undefined) {
      throw new DOMException('not found', 'NotFoundError');
    }

    return {
      getFile: async () => ({ text: async () => this.files.get(actual) ?? '' }),
      createWritable: async () => {
        let text = '';
        return {
          write: async (data: string) => {
            text += data;
          },
          close: async () => {
            this.files.set(actual, text);
            this.writes.push(actual);
          },
        };
      },
    };
  }

  async removeEntry(name: string) {
    this.files.delete(this.find(name)!);
  }
}

function exported(collection: string, file: string, document: string | null): ExportFile {
  return { collection, file, version: 3, document, error: document === null ? 'down' : null };
}

describe('config folder', () => {
  it('writes changed files only, keeps or deletes the others, and touches nothing else', async () => {
    const folder = new FakeFolder(
      new Map([
        ['same.json', '{\r\n  "a": 1\r\n}\r\n'], // a checkout with \r\n: same document
        ['changed.json', '{}\n'],
        ['gone.json', '{}\n'],
        ['README.md', '# config\n'],
      ]),
      ['sub'],
    );
    const files = [
      exported('same', 'same.json', '{\n  "a": 1\n}\n'),
      exported('changed', 'changed.json', '{\n  "b": 2\n}\n'),
      exported('shop/new', 'shop%2Fnew.json', '{}\n'),
      exported('broken', 'broken.json', null),
    ];

    const kept = await writeToFolder(folder, files, false);
    expect(kept.map((e) => [e.file, e.action])).toEqual([
      ['same.json', 'unchanged'],
      ['changed.json', 'written'],
      ['shop%2Fnew.json', 'written'],
      ['broken.json', 'failed'],
      ['gone.json', 'extra'],
    ]);
    expect(folder.writes).toEqual(['changed.json', 'shop%2Fnew.json']);
    expect(folder.files.get('changed.json')).toBe('{\n  "b": 2\n}\n');
    expect(folder.files.has('gone.json')).toBe(true);

    const deleted = await writeToFolder(folder, files, true);
    expect(deleted.find((e) => e.file === 'gone.json')?.action).toBe('deleted');
    expect([...folder.files.keys()].sort()).toEqual([
      'README.md',
      'changed.json',
      'same.json',
      'shop%2Fnew.json',
    ]);
  });

  it('decodes file names as the server does', () => {
    expect(collectionName('shop%2Forders.json')).toBe('shop/orders');
    expect(collectionName('%43ON.json')).toBe('CON');
    expect(collectionName('caf%C3%A9.json')).toBe('café');
    expect(collectionName('100%.json')).toBe('100%');
    expect(collectionName('a%zz.JSON')).toBe('a%zz');
  });

  it('reads the top-level .json files of a picked folder only', async () => {
    const file = (path: string, text: string) => {
      const f = new File([text], path.slice(path.lastIndexOf('/') + 1));
      Object.defineProperty(f, 'webkitRelativePath', { value: path });
      return f;
    };

    const read = await readPickedFiles([
      file('config/app.json', '{ "a": 1 }'),
      file('config/Infra.JSON', '{}'),
      file('config/README.md', '#'),
      file('config/old/app.json', '{}'),
      file('config/.json', '{}'),
    ]);
    expect(read).toEqual([
      { name: 'app.json', document: '{ "a": 1 }' },
      { name: 'Infra.JSON', document: '{}' },
    ]);
  });
});
