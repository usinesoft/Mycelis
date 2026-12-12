import { Component, inject, signal } from '@angular/core';
import { DatePipe, DecimalPipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { catchError, of, switchMap, timer } from 'rxjs';
import { MeshStatus } from './mesh-status';

export const REFRESH_INTERVAL_MS = 2000;

@Component({
  selector: 'app-root',
  imports: [DatePipe, DecimalPipe],
  templateUrl: './app.html',
  styleUrl: './app.css',
})
export class App {
  private readonly http = inject(HttpClient);

  protected readonly status = signal<MeshStatus | null>(null);
  protected readonly error = signal<string | null>(null);
  protected readonly updatedAt = signal<Date | null>(null);

  constructor() {
    timer(0, REFRESH_INTERVAL_MS)
      .pipe(
        switchMap(() =>
          this.http.get<MeshStatus>('/api/mesh').pipe(
            catchError(() => {
              this.error.set('Node unreachable');
              return of(null);
            }),
          ),
        ),
        takeUntilDestroyed(),
      )
      .subscribe((status) => {
        if (status) {
          this.status.set(status);
          this.error.set(null);
          this.updatedAt.set(new Date());
        }
      });
  }
}
