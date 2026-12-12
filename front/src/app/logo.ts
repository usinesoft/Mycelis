import { Component, input } from '@angular/core';

/**
 * The Mycelis mark ("Mesh M"): an M traced through five mesh nodes; the ringed centre node is the controller.
 * Drawn in the brand colour (`--brand`), so it follows light and dark mode. `public/favicon.svg` is its tile version.
 */
@Component({
  selector: 'app-logo',
  template: `
    <svg [attr.width]="size()" [attr.height]="size()" viewBox="0 0 64 64" aria-hidden="true">
      <g fill="none" stroke="currentColor" stroke-linecap="round" stroke-linejoin="round">
        <path d="M12 16H52M12 50H52" stroke-width="2.5" stroke-opacity=".35" />
        <path d="M12 50V16L32 38L52 16V50" stroke-width="5.5" />
      </g>
      <g fill="currentColor">
        <circle cx="12" cy="16" r="5.5" />
        <circle cx="52" cy="16" r="5.5" />
        <circle cx="12" cy="50" r="5.5" />
        <circle cx="52" cy="50" r="5.5" />
        <circle cx="32" cy="38" r="7.5" />
      </g>
      <circle cx="32" cy="38" r="3" fill="var(--bg)" />
    </svg>
  `,
  styles: `
    :host {
      display: inline-flex;
      color: var(--brand);
    }
  `,
})
export class Logo {
  readonly size = input(28);
}
