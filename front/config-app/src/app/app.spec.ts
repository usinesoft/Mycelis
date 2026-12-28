import { TestBed } from '@angular/core/testing';
import { provideHttpClient, withInterceptors, HttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { App } from './app';
import { ConfigApi } from './config-api';
import { REQUEST_HEADER, apiInterceptor } from './session';

describe('App (configuration application)', () => {
  let http: HttpTestingController;

  beforeEach(async () => {
    history.replaceState(null, '', '/');
    await TestBed.configureTestingModule({
      imports: [App],
      providers: [provideHttpClient(withInterceptors([apiInterceptor])), provideHttpClientTesting()],
    }).compileComponents();
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  const environments = {
    environments: [
      { name: 'dev', useTls: false, signedIn: false },
      { name: 'prod', useTls: true, signedIn: true },
    ],
  };

  function button(page: HTMLElement, text: string): HTMLButtonElement {
    return [...page.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent?.trim().startsWith(text))!;
  }

  it('lists the environments and signs in to one with a token', async () => {
    const fixture = TestBed.createComponent(App);
    http.expectOne('/api/environments').flush(environments);
    await fixture.whenStable();
    const page = fixture.nativeElement as HTMLElement;

    expect([...page.querySelectorAll('.tabs button')].map((b) => b.textContent?.trim())).toEqual(['dev', 'prod ●']);
    expect(page.querySelector('.sign-in h2')?.textContent).toContain('Sign in to dev');
    expect(location.hash).toBe('#env=dev');

    const input = page.querySelector<HTMLInputElement>('.sign-in input')!;
    input.value = 'myc_wrong';
    input.dispatchEvent(new Event('input'));
    button(page, 'Sign in').click();
    const refused = http.expectOne('/api/session');
    expect(refused.request.body).toEqual({ environment: 'dev', token: 'myc_wrong' });
    expect(refused.request.headers.get(REQUEST_HEADER)).toBe('1');
    refused.flush({ error: 'The token is not valid in this mesh.' }, { status: 401, statusText: 'Unauthorized' });
    await fixture.whenStable();
    expect(page.querySelector('.sign-in .error')?.textContent).toContain('not valid');

    button(page, 'Sign in').click();
    http.expectOne('/api/session').flush({ name: 'dev', useTls: false, signedIn: true });
    await fixture.whenStable();
    expect(page.querySelector('.sign-in')).toBeNull();
    expect(page.querySelector('.account')?.textContent).toContain('Signed in to dev');
    fixture.destroy();
  });

  it('names the environment in every call, and a 401 shows the sign-in again', async () => {
    location.hash = '#env=prod';
    const fixture = TestBed.createComponent(App);
    http.expectOne('/api/environments').flush(environments);
    await fixture.whenStable();
    const page = fixture.nativeElement as HTMLElement;
    expect(page.querySelector('.sign-in')).toBeNull();

    TestBed.inject(ConfigApi).list().subscribe({ error: () => undefined });
    const list = http.expectOne((r) => r.url === '/api/config/collections');
    expect(list.request.params.get('env')).toBe('prod');
    expect(list.request.headers.has(REQUEST_HEADER)).toBe(false);
    expect(TestBed.inject(ConfigApi).exportZipUrl).toBe('/api/config/export.zip?env=prod');
    list.flush({ error: "Sign in to 'prod' first.", environment: 'prod' }, { status: 401, statusText: 'Unauthorized' });
    await fixture.whenStable();
    expect(page.querySelector('.sign-in h2')?.textContent).toContain('Sign in to prod');

    TestBed.inject(HttpClient).get('/api/environments').subscribe();
    http.expectOne((r) => r.url === '/api/environments' && !r.params.has('env')).flush(environments);
    http.match(() => true).forEach((r) => r.flush({}));
    fixture.destroy();
  });
});
