import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import {
  HttpTestingController,
  TestRequest,
  provideHttpClientTesting,
} from '@angular/common/http/testing';
import { ConfigEditor } from './config-editor';
import { ConfigDocument } from './config-api';

const app: ConfigDocument = {
  name: 'app',
  version: 4,
  master: '127.0.0.1:6100',
  document: '{\n  "name": "shop",\n  "port": 80\n}\n',
  values: [
    { key: 'name', version: 1, json: '"shop"' },
    { key: 'port', version: 4, json: '80' },
  ],
};

describe('ConfigEditor', () => {
  let http: HttpTestingController;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [ConfigEditor],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  /** The editor with its collection list read and the 'app' document open. */
  async function open() {
    const fixture = TestBed.createComponent(ConfigEditor);
    await fixture.whenStable();
    http
      .expectOne('/api/config/collections')
      .flush({ collections: ['app', 'infra'], metadataVersion: 2 });
    await fixture.whenStable();

    const page = fixture.nativeElement as HTMLElement;
    const names = [...page.querySelectorAll<HTMLButtonElement>('.list li button')];
    expect(names.map((b) => b.textContent?.trim())).toEqual(['app', 'infra']);
    names[0].click();
    http
      .expectOne((r) => r.url === '/api/config/collection' && r.params.get('name') === 'app')
      .flush(app);
    await fixture.whenStable();
    return { fixture, page, editor: fixture.componentInstance };
  }

  function button(page: HTMLElement, text: string): HTMLButtonElement {
    return [...page.querySelectorAll<HTMLButtonElement>('button')].find(
      (b) => b.textContent?.trim() === text,
    )!;
  }

  it('opens a document in the editor and saves it with the versions it was read at', async () => {
    const { fixture, page, editor } = await open();
    expect(page.querySelector('.head h2')?.textContent).toContain('app');
    expect(page.querySelector('.cm-content')?.textContent).toContain('"shop"');
    expect(button(page, 'Save').disabled).toBe(true);

    editor['draft'].set('{ "name": "shop", "port": 81 }');
    await fixture.whenStable();
    expect(button(page, 'Save').disabled).toBe(false);
    button(page, 'Save').click();

    const save = http.expectOne((r) => r.method === 'PUT' && r.url === '/api/config/collection');
    expect(save.request.params.get('name')).toBe('app');
    expect(save.request.body).toEqual({
      document: '{ "name": "shop", "port": 81 }',
      versions: { name: 1, port: 4 },
    });
    save.flush({ status: 'done', version: 5 });
    http
      .expectOne('/api/config/collection?name=app')
      .flush({ ...app, version: 5, document: '{\n  "name": "shop",\n  "port": 81\n}\n' });
    await fixture.whenStable();

    expect(page.querySelector('.message.ok')?.textContent).toContain('Saved as v5');
    expect(button(page, 'Save').disabled).toBe(true);
    fixture.destroy();
  });

  it('refuses a draft that is not a JSON object, and keeps the draft on a conflict', async () => {
    const { fixture, page, editor } = await open();

    editor['draft'].set('[1, 2]');
    await fixture.whenStable();
    expect(page.querySelector('.toolbar .error')?.textContent).toContain('JSON object');
    expect(button(page, 'Save').disabled).toBe(true);

    editor['draft'].set('{ "port": 82 }');
    await fixture.whenStable();
    button(page, 'Save').click();
    http
      .expectOne((r) => r.method === 'PUT')
      .flush(
        { error: "'port' changed since it was read (now version 6).", key: 'port', version: 6 },
        { status: 409, statusText: 'Conflict' },
      );
    await fixture.whenStable();

    expect(page.querySelector('.message.conflict')?.textContent).toContain("'port' changed");
    expect(editor['draft']()).toBe('{ "port": 82 }');
    button(page, 'Reload').click();
    http.expectOne('/api/config/collection?name=app').flush({ ...app, version: 6 });
    await fixture.whenStable();
    expect(editor['draft']()).toBe(app.document);
    fixture.destroy();
  });

  it('edits, adds and resolves single values on condition', async () => {
    const { fixture, page } = await open();
    button(page, 'Values').click();
    await fixture.whenStable();

    const rows = page.querySelectorAll('.values tbody tr');
    expect(rows.length).toBe(2);
    expect(rows[1].textContent).toContain('v4');

    button(rows[1] as HTMLElement, 'Edit').click();
    await fixture.whenStable();
    const area = page.querySelector<HTMLTextAreaElement>('.values textarea')!;
    area.value = '8080';
    area.dispatchEvent(new Event('input'));
    button(rows[1] as HTMLElement, 'Save').click();
    const set = http.expectOne((r) => r.method === 'PUT' && r.url === '/api/config/value');
    expect(set.request.body).toEqual({ key: 'port', value: '8080', version: 4 });
    set.flush({ status: 'done', version: 5 });
    http.expectOne('/api/config/collection?name=app').flush(app);
    await fixture.whenStable();

    button(page, 'Add a value').click();
    await fixture.whenStable();
    const key = page.querySelector<HTMLInputElement>('input[aria-label="New key"]')!;
    key.value = 'db';
    key.dispatchEvent(new Event('input'));
    await fixture.whenStable();
    button(key.closest('tr')!, 'Add').click();
    const add = http.expectOne((r) => r.method === 'PUT' && r.url === '/api/config/value');
    expect(add.request.body).toEqual({ key: 'db', value: '', version: 0 });
    add.flush({ error: 'Not valid JSON' }, { status: 422, statusText: 'Unprocessable' });
    await fixture.whenStable();
    expect(page.querySelector('.message.error')?.textContent).toContain('Not valid JSON');

    button(page.querySelectorAll('.values tbody tr')[0] as HTMLElement, 'Resolve').click();
    http
      .expectOne((r) => r.url === '/api/config/resolve' && r.params.get('key') === 'name')
      .flush({ json: '"shop"\n', versions: { app: 5 } });
    await fixture.whenStable();
    expect(page.querySelector('.values pre.resolved')?.textContent).toContain('"shop"');
    fixture.destroy();
  });

  it('shows the resolved document, or why it can not be resolved', async () => {
    const { fixture, page } = await open();
    button(page, 'Resolved').click();
    http
      .expectOne('/api/config/resolve?name=app')
      .flush(
        { error: "'db': no collection 'infra2'" },
        { status: 422, statusText: 'Unprocessable' },
      );
    await fixture.whenStable();
    expect(page.querySelector('pre.message.error')?.textContent).toContain('infra2');

    button(page, 'Resolve again').click();
    http
      .expectOne('/api/config/resolve?name=app')
      .flush({ json: '{\n  "db": "db1"\n}\n', versions: { app: 4, infra: 2 } });
    await fixture.whenStable();
    expect(page.querySelector('.cm-content')?.textContent).toContain('"db1"');
    expect(page.querySelector('.toolbar .muted')?.textContent).toContain('app v4 · infra v2');
    fixture.destroy();
  });

  it('reads a document again when it changed elsewhere and nothing is being edited', async () => {
    const { fixture, editor } = await open();
    fixture.componentRef.setInput('dataVersions', new Map([['app', 5]]));
    await fixture.whenStable();
    http.expectOne('/api/config/collection?name=app').flush({ ...app, version: 5 });
    await fixture.whenStable();

    editor['draft'].set('{ "mine": 1 }');
    fixture.componentRef.setInput('dataVersions', new Map([['app', 6]]));
    await fixture.whenStable();
    http.expectNone('/api/config/collection?name=app');
    expect((fixture.nativeElement as HTMLElement).querySelector('.notice')?.textContent).toContain(
      'now v6',
    );
    fixture.destroy();
  });
  it('does not take line endings for edits: after a save, nothing is left unsaved', async () => {
    const { fixture, page, editor } = await open();
    const crlf = { ...app, version: 5, document: app.document.replace(/\n/g, '\r\n') };
    editor['draft'].set('{ "name": "shop", "port": 81 }');
    await fixture.whenStable();
    button(page, 'Save').click();
    http.expectOne((r) => r.method === 'PUT').flush({ status: 'done', version: 5 });
    http.expectOne('/api/config/collection?name=app').flush(crlf);
    await fixture.whenStable();

    expect(button(page, 'Save').disabled).toBe(true);
    expect(page.querySelector('.toolbar')?.textContent).not.toContain('unsaved');
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
    button(page, 'infra').click();
    http.expectOne('/api/config/collection?name=infra').flush({ ...app, name: 'infra' });
    expect(confirm).not.toHaveBeenCalled();
    confirm.mockRestore();
    fixture.destroy();
  });

  it('imports a folder after showing what it would do; a zip where folders can not be written', async () => {
    const fixture = TestBed.createComponent(ConfigEditor);
    await fixture.whenStable();
    http.expectOne('/api/config/collections').flush({ collections: ['old'], metadataVersion: 1 });
    await fixture.whenStable();
    const page = fixture.nativeElement as HTMLElement;

    button(page, 'Export / import a folder').click();
    await fixture.whenStable();
    // jsdom has no showDirectoryPicker, as Firefox and Safari
    expect(page.querySelector('a.button')?.getAttribute('href')).toBe('/api/config/export.zip');

    page.querySelector<HTMLInputElement>('input[type=checkbox]')!.click(); // also remove
    const file = (path: string, text: string) => {
      const f = new File([text], path.slice(path.lastIndexOf('/') + 1));
      Object.defineProperty(f, 'webkitRelativePath', { value: path });
      return f;
    };
    const picker = page.querySelector<HTMLInputElement>('input[type=file]')!;
    Object.defineProperty(picker, 'files', {
      value: [file('cfg/app.json', '{ "a": 1 }'), file('cfg/sub/x.json', '{}')],
    });
    picker.dispatchEvent(new Event('change'));

    const entries = [
      { collection: 'app', file: 'app.json', action: 'written', version: null, error: null },
      { collection: 'old', file: 'old.json', action: 'deleted', version: null, error: null },
    ];
    let request!: TestRequest;
    await vi.waitFor(() => (request = http.expectOne('/api/config/import')));
    expect(request.request.body).toEqual({
      files: [{ name: 'app.json', document: '{ "a": 1 }' }],
      delete: true,
      dryRun: true,
    });
    request.flush({ entries });
    await vi.waitFor(() => expect(page.textContent).toContain('would do: 1 written, 1 deleted'));
    expect(page.querySelector('.message.conflict')?.textContent).toContain('cfg');

    button(page, 'Import').click();
    await vi.waitFor(() => (request = http.expectOne('/api/config/import')));
    expect(request.request.body.dryRun).toBe(false);
    request.flush({ entries });
    await vi.waitFor(() => expect(page.textContent).toContain('Imported: 1 written, 1 deleted'));
    http.expectOne('/api/config/collections').flush({ collections: ['app'], metadataVersion: 3 });
    await fixture.whenStable();
    expect(button(page, 'Import')).toBeUndefined();
  });
});
