import { Injectable, inject, signal } from '@angular/core';
import {
  HttpClient,
  HttpErrorResponse,
  HttpHandlerFn,
  HttpInterceptorFn,
  HttpRequest,
} from '@angular/common/http';
import { Observable, catchError, tap, throwError } from 'rxjs';
import { CurrentEnvironment } from './config-api';

/** An environment the application edits: one configuration store (a mesh). */
export interface EnvironmentInfo {
  name: string;
  useTls: boolean;
  /** Whether this browser is signed in to it. */
  signedIn: boolean;
}

/** The header every change carries: a page of another site can not send it (with the SameSite cookie, against CSRF). */
export const REQUEST_HEADER = 'X-Mycelis-Request';

/**
 * The environments and this browser's sign-ins. The tokens never reach the page's script: the application keeps them
 * in an encrypted HttpOnly cookie. The environment shown is kept in the address (`#env=<name>`).
 */
@Injectable({ providedIn: 'root' })
export class Sessions {
  private readonly http = inject(HttpClient);
  private readonly current = inject(CurrentEnvironment);

  readonly environments = signal<EnvironmentInfo[] | null>(null);
  readonly error = signal<string | null>(null);
  /** The environment shown. */
  readonly name = this.current.name.asReadonly();

  load(): void {
    this.http.get<{ environments: EnvironmentInfo[] }>('/api/environments').subscribe({
      next: (answer) => {
        this.environments.set(answer.environments);
        this.error.set(null);
        const wanted = new URLSearchParams(location.hash.slice(1)).get('env');
        const known = (name: string | null) => answer.environments.find((e) => e.name === name)?.name ?? null;
        this.choose(known(this.current.name()) ?? known(wanted) ?? answer.environments[0]?.name ?? null);
      },
      error: (e: HttpErrorResponse) =>
        this.error.set(e.status === 0 ? 'The application does not answer.' : e.message),
    });
  }

  choose(name: string | null): void {
    this.current.name.set(name);
    history.replaceState(null, '', name === null ? location.pathname : `#env=${encodeURIComponent(name)}`);
  }

  /** Whether this browser is signed in to the environment shown. */
  signedIn(): boolean {
    const name = this.current.name();
    return this.environments()?.find((e) => e.name === name)?.signedIn ?? false;
  }

  /** Signs in to the environment shown with `token` (empty for a store without an access list). */
  signIn(token: string): Observable<EnvironmentInfo> {
    return this.http
      .post<EnvironmentInfo>('/api/session', { environment: this.current.name(), token })
      .pipe(tap((signed) => this.mark(signed.name, true)));
  }

  signOut(): void {
    const name = this.current.name();
    if (name !== null) {
      this.http.delete('/api/session', { params: { env: name } }).subscribe(() => this.mark(name, false));
    }
  }

  /** The application answered that this browser is not (or no longer) signed in to `name`. */
  mark(name: string, signedIn: boolean): void {
    this.environments.update((list) =>
      list?.map((e) => (e.name.toLowerCase() === name.toLowerCase() ? { ...e, signedIn } : e)) ?? null,
    );
  }
}

/**
 * Adds the environment shown to every configuration call (`env=`), the request header to every change, and notices a
 * sign-in that ended (401 naming its environment).
 */
export const apiInterceptor: HttpInterceptorFn = (request: HttpRequest<unknown>, next: HttpHandlerFn) => {
  const sessions = inject(Sessions);
  const current = inject(CurrentEnvironment).name();
  let sent = request;
  if (request.url.startsWith('/api/config/') && current !== null && !request.params.has('env')) {
    sent = sent.clone({ params: sent.params.set('env', current) });
  }

  if (request.method !== 'GET' && request.method !== 'HEAD') {
    sent = sent.clone({ setHeaders: { [REQUEST_HEADER]: '1' } });
  }

  return next(sent).pipe(
    catchError((e: unknown) => {
      const environment = e instanceof HttpErrorResponse && e.status === 401 ? (e.error as { environment?: string } | null)?.environment : undefined;
      if (typeof environment === 'string') {
        sessions.mark(environment, false);
      }

      return throwError(() => e);
    }),
  );
};
