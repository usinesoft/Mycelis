import { Component, computed, inject, signal } from '@angular/core';
import { DatePipe, DecimalPipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { catchError, of, switchMap, timer } from 'rxjs';
import { ConfigEditor } from './config-editor';
import { Logo } from './logo';
import { Collection, MeshStatus, NodeStatus } from './mesh-status';

export const REFRESH_INTERVAL_MS = 2000;

/** The dashboard's tabs: the mesh, and the configuration store's editor on a configuration server. */
export type Tab = 'mesh' | 'config';

/** A node of the mesh diagram, in a 0–100 viewBox. */
interface GraphNode {
  x: number;
  y: number;
  /** Port label, placed outside the ring so it never sits on a link. */
  labelX: number;
  labelY: number;
  rank: number;
  port: string;
  address: string;
  isSelf: boolean;
  active: boolean;
  isController: boolean;
}

/** A link between this node and a connected peer. */
interface GraphLink {
  x1: number;
  y1: number;
  x2: number;
  y2: number;
  active: boolean;
}

const CENTER = 50;
const RADIUS = 33;

@Component({
  selector: 'app-root',
  imports: [DatePipe, DecimalPipe, Logo, ConfigEditor],
  templateUrl: './app.html',
  styleUrl: './app.css',
})
export class App {
  private readonly http = inject(HttpClient);

  protected readonly status = signal<MeshStatus | null>(null);
  protected readonly error = signal<string | null>(null);
  protected readonly updatedAt = signal<Date | null>(null);

  /** The tab chosen (kept in the address: #config); the Configuration tab exists only on a configuration server. */
  private readonly chosenTab = signal<Tab>(location.hash === '#config' ? 'config' : 'mesh');
  protected readonly hasConfig = computed(() => this.status()?.product === 'config');
  protected readonly tab = computed<Tab>(() => (this.hasConfig() ? this.chosenTab() : 'mesh'));

  /** This node's data version of each collection, for the Configuration tab to notice changes made elsewhere. */
  protected readonly dataVersions = computed(
    () => new Map((this.status()?.collections ?? []).filter((c) => c.dataVersion !== null).map((c) => [c.name, c.dataVersion!])),
  );

  protected choose(tab: Tab): void {
    this.chosenTab.set(tab);
    history.replaceState(null, '', tab === 'mesh' ? location.pathname + location.search : '#config');
  }

  /** The mesh as this node sees it: nodes on a ring in rank order, and its own links to its peers. */
  protected readonly graph = computed(() => {
    const s = this.status();
    if (!s) {
      return null;
    }

    const count = s.nodes.length;
    const nodes: GraphNode[] = s.nodes.map((node, i) => {
      const angle = -Math.PI / 2 + (2 * Math.PI * i) / count;
      const r = count === 1 ? 0 : RADIUS;
      const labelR = count === 1 ? 0 : r + 15;
      return {
        x: CENTER + r * Math.cos(angle),
        y: CENTER + r * Math.sin(angle),
        labelX: CENTER + labelR * Math.cos(angle),
        labelY: count === 1 ? CENTER + 15.5 : CENTER + labelR * Math.sin(angle) + 1.5,
        rank: node.rank,
        port: ':' + node.address.split(':').pop(),
        address: node.address,
        isSelf: node.isSelf,
        active: node.state === 'active',
        isController: node.address === s.controller,
      };
    });

    const self = nodes.find((n) => n.isSelf);
    const links: GraphLink[] = self
      ? s.nodes
          .map((node, i) => ({ node, point: nodes[i] }))
          .filter(({ node }) => !node.isSelf && node.isConnected)
          .map(({ node, point }) => ({
            x1: self.x,
            y1: self.y,
            x2: point.x,
            y2: point.y,
            active: node.state === 'active' && s.active,
          }))
      : [];

    return { nodes, links };
  });

  /** Highest metadata version among the nodes: a node below it has not caught up yet. */
  protected readonly latestVersion = computed(() => {
    const s = this.status();
    return s ? Math.max(s.metadataVersion, ...s.nodes.map((n) => n.metadataVersion ?? 0)) : 0;
  });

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

  protected bytes(value: number): string {
    if (value < 1024) {
      return `${value} B`;
    }

    const units = ['KB', 'MB', 'GB', 'TB'];
    let scaled = value / 1024;
    let unit = 0;
    while (scaled >= 1024 && unit < units.length - 1) {
      scaled /= 1024;
      unit++;
    }

    return `${scaled.toFixed(scaled < 10 ? 1 : 0)} ${units[unit]}`;
  }

  /** Whether a node is up: for this node, whether it is active; for a peer, whether its heartbeats arrive. */
  protected isUp(node: NodeStatus, s: MeshStatus): boolean {
    return node.isSelf ? s.active : node.state === 'active';
  }

  /** Two outbound-only nodes (this one and the peer) can not reach each other: no link, by design. */
  protected noLink(node: NodeStatus, s: MeshStatus): boolean {
    return !node.isSelf && node.outboundOnly && s.nodes.some((n) => n.isSelf && n.outboundOnly);
  }

  /**
   * The data version of each collection on its master (from the master's own card), or else the highest any node
   * reports: a copy below it is still catching up.
   */
  protected readonly latestData = computed(() => {
    const latest = new Map<string, number>();
    const fromMaster = new Set<string>();
    for (const node of this.status()?.nodes ?? []) {
      for (const c of node.collections ?? []) {
        if (c.dataVersion === null || fromMaster.has(c.name)) {
          continue;
        }

        if (c.master === node.address) {
          latest.set(c.name, c.dataVersion);
          fromMaster.add(c.name);
        } else {
          latest.set(c.name, Math.max(latest.get(c.name) ?? 0, c.dataVersion));
        }
      }
    }

    return latest;
  });

  /** Whether this node's copy of the collection is behind its master's (or has no store yet). */
  protected isSyncing(collection: Collection): boolean {
    const latest = this.latestData().get(collection.name);
    return latest !== undefined && (collection.dataVersion === null || collection.dataVersion < latest);
  }

  /** Whether any of the node's copies is still catching up. */
  protected nodeSyncing(node: NodeStatus): boolean {
    return node.collections?.some((c) => this.isSyncing(c)) ?? false;
  }

  /** The chip's tooltip: master, data, and the settings, keys named when the settings name them. */
  protected collectionTitle(collection: Collection): string {
    const lines = [`master: ${collection.master ?? 'none'}`];
    if (collection.dataVersion !== null) {
      lines.push(`data v${collection.dataVersion}, ${collection.itemCount} items`);
    }

    if (this.isSyncing(collection)) {
      lines.push(`syncing: the master is at v${this.latestData().get(collection.name)}`);
    }

    if (collection.settings) {
      lines.push(describeSettings(collection.settings));
    }

    return lines.join('\n');
  }

  /** How many collections the node is master of, according to its own metadata. */
  protected masterCount(node: NodeStatus): number {
    return node.collections?.filter((c) => c.master === node.address).length ?? 0;
  }

  protected peers(nodes: NodeStatus[]): number {
    return nodes.length - 1;
  }
}

/** Settings as text: a cache's keys by name ({"keys":["id","customer"]}) or count ({"keys":4}), anything else as is. */
export function describeSettings(settings: string): string {
  try {
    const keys = (JSON.parse(settings) as { keys?: unknown }).keys;
    if (Array.isArray(keys) && keys.every((k) => typeof k === 'string')) {
      return `keys: ${keys.join(', ')}`;
    }

    if (typeof keys === 'number') {
      return `${keys} keys, unnamed`;
    }
  } catch {
    // Not JSON: shown as is.
  }

  return `settings: ${settings}`;
}
