import { Component, effect, inject, signal, untracked } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { Subscription, catchError, of, switchMap, timer } from 'rxjs';
import { ConfigApi, configError } from './config-api';
import { ConfigEditor } from './config-editor';
import { Sessions } from './session';
import { Logo } from '../../../src/app/logo';

/** How often the open collection's version is read, to notice changes made by others. */
export const REFRESH_INTERVAL_MS = 3000;

/**
 * The configuration application: its environments (one configuration store each), a sign-in per environment with the
 * person's own token, and the editor of the environment shown.
 */
@Component({
  selector: 'app-root',
  imports: [ConfigEditor, Logo],
  templateUrl: './app.html',
  styleUrl: './app.css',
})
export class App {
  protected readonly sessions = inject(Sessions);
  private readonly api = inject(ConfigApi);

  protected readonly token = signal('');
  protected readonly signingIn = signal(false);
  protected readonly signInError = signal<string | null>(null);

  /** The open collection, and the versions read for the editor. */
  protected readonly open = signal<string | null>(null);
  protected readonly metadataVersion = signal(0);
  protected readonly dataVersions = signal<ReadonlyMap<string, number>>(new Map());
  private refresh: Subscription | null = null;

  constructor() {
    this.sessions.load();

    // While signed in to the environment shown, its versions are read every few seconds (the open collection's too).
    effect((onCleanup) => {
      const name = this.sessions.name();
      const signedIn = this.sessions.signedIn();
      untracked(() => {
        this.refresh?.unsubscribe();
        this.metadataVersion.set(0);
        this.dataVersions.set(new Map());
        if (name === null || !signedIn) {
          return;
        }

        this.refresh = timer(REFRESH_INTERVAL_MS, REFRESH_INTERVAL_MS)
          .pipe(switchMap(() => this.api.status(this.open()).pipe(catchError(() => of(null)))))
          .subscribe((status) => {
            if (status) {
              this.metadataVersion.set(status.metadataVersion);
              const open = this.open();
              this.dataVersions.set(open !== null && status.version !== null ? new Map([[open, status.version]]) : new Map());
            }
          });
      });
      onCleanup(() => this.refresh?.unsubscribe());
    });
  }

  protected choose(name: string): void {
    this.open.set(null);
    this.signInError.set(null);
    this.token.set('');
    this.sessions.choose(name);
  }

  protected signIn(event: Event): void {
    event.preventDefault();
    this.signingIn.set(true);
    this.signInError.set(null);
    this.sessions.signIn(this.token()).subscribe({
      next: () => {
        this.signingIn.set(false);
        this.token.set('');
      },
      error: (e: unknown) => {
        this.signingIn.set(false);
        this.signInError.set(e instanceof HttpErrorResponse ? configError(e).error : String(e));
      },
    });
  }

  protected signOut(): void {
    this.open.set(null);
    this.sessions.signOut();
  }
}
