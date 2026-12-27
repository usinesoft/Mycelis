import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { App } from './app';
import { MeshStatus } from './mesh-status';

const sample: MeshStatus = {
  self: '127.0.0.1:6101',
  rank: 1,
  active: true,
  viewSource: null,
  role: 'slave',
  controller: '127.0.0.1:6100',
  metadataVersion: 0,
  collections: [],
  nodeCount: 3,
  connectedPeers: 1,
  activePeers: 1,
  connectedClients: 2,
  messagesSent: 5,
  messagesReceived: 7,
  nodes: [
    { address: '127.0.0.1:6100', rank: 0, isSelf: false, isConnected: true, direction: 'incoming', state: 'active', metadataVersion: 0, collections: [], role: 'controller', datacenter: 'dc1', rack: 'r1', outboundOnly: false, millisecondsSinceLastHeartbeat: 400, messagesSent: 5, messagesReceived: 7, bytesSent: 50, bytesReceived: 70, heartbeatsSent: 12, heartbeatsReceived: 12 },
    { address: '127.0.0.1:6101', rank: 1, isSelf: true, isConnected: false, direction: 'none', state: 'active', metadataVersion: 0, collections: [], role: 'slave', datacenter: null, rack: null, outboundOnly: false, millisecondsSinceLastHeartbeat: null, messagesSent: 0, messagesReceived: 0, bytesSent: 0, bytesReceived: 0, heartbeatsSent: 0, heartbeatsReceived: 0 },
    { address: '127.0.0.1:6102', rank: 2, isSelf: false, isConnected: true, direction: 'outgoing', state: 'disabled', metadataVersion: 0, collections: null, role: 'candidate', datacenter: null, rack: null, outboundOnly: false, millisecondsSinceLastHeartbeat: 3500, messagesSent: 0, messagesReceived: 0, bytesSent: 0, bytesReceived: 0, heartbeatsSent: 9, heartbeatsReceived: 9 },
  ],
};

describe('App', () => {
  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [App],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
  });

  it('renders one card per node with its heartbeat state', async () => {
    const fixture = TestBed.createComponent(App);
    const http = TestBed.inject(HttpTestingController);

    await new Promise((resolve) => setTimeout(resolve)); // let the first poll fire
    http.expectOne('/api/mesh').flush(sample);
    await fixture.whenStable();

    const cards = (fixture.nativeElement as HTMLElement).querySelectorAll('.node-card');
    expect(cards.length).toBe(3);
    expect(cards[0].textContent).toContain('active');
    expect(cards[0].textContent).toContain('0.4 s ago');
    expect(cards[1].classList).toContain('self');
    expect(cards[1].textContent).toContain('this node');
    expect(cards[2].classList).toContain('down');
    expect(cards[2].textContent).toContain('disabled');
    fixture.destroy();
  });

  it('marks outbound-only nodes, and a pair of them as having no link', async () => {
    const fixture = TestBed.createComponent(App);
    const http = TestBed.inject(HttpTestingController);
    fixture.detectChanges();

    await new Promise((resolve) => setTimeout(resolve));
    const nodes = sample.nodes.map((n, i) => ({ ...n, outboundOnly: i > 0, isConnected: i === 0 }));
    http.expectOne('/api/mesh').flush({ ...sample, nodes });
    await fixture.whenStable();

    const cards = (fixture.nativeElement as HTMLElement).querySelectorAll('.node-card');
    expect(cards[0].querySelector('.outbound')).toBeNull();
    expect(cards[1].querySelector('.outbound')?.textContent).toContain('outbound-only'); // this node
    expect(cards[2].textContent).toContain('no link (both outbound-only)');
    expect(cards[0].textContent).not.toContain('no link');
    fixture.destroy();
  });

  it('shows the controller and highlights its card', async () => {
    const fixture = TestBed.createComponent(App);
    const http = TestBed.inject(HttpTestingController);

    await new Promise((resolve) => setTimeout(resolve));
    http.expectOne('/api/mesh').flush(sample);
    await fixture.whenStable();

    const page = fixture.nativeElement as HTMLElement;
    const cards = page.querySelectorAll('.node-card');
    expect(page.querySelector('.controller-tile')?.textContent).toContain('127.0.0.1:6100');
    expect(cards[0].classList).toContain('controller');
    expect(cards[0].querySelector('.role-controller')).toBeTruthy();
    expect(page.textContent).toContain('Clients');
    expect(cards[2].querySelector('.badge.role-candidate')).toBeNull(); // a disabled node's last role is not shown
    expect(cards[0].querySelector('.location')?.textContent).toContain('dc1/r1');
    expect(cards[1].querySelector('.location')).toBeNull(); // no location set
    fixture.destroy();
  });

  it('draws the mesh: one node per mesh node, links to connected peers, the controller ringed', async () => {
    const fixture = TestBed.createComponent(App);
    const http = TestBed.inject(HttpTestingController);

    await new Promise((resolve) => setTimeout(resolve));
    http.expectOne('/api/mesh').flush(sample);
    await fixture.whenStable();

    const svg = (fixture.nativeElement as HTMLElement).querySelector('.mesh-card svg')!;
    expect(svg.querySelectorAll('g.node').length).toBe(3);
    expect(svg.querySelectorAll('line.link').length).toBe(2);
    expect(svg.querySelectorAll('line.link.down').length).toBe(1); // to the disabled peer
    expect(svg.querySelectorAll('.controller-ring').length).toBe(1);
    expect(svg.querySelector('g.node.self')?.textContent).toContain('1');
    fixture.destroy();
  });

  it('lists each node\'s collections and flags a node behind the latest version', async () => {
    const fixture = TestBed.createComponent(App);
    const http = TestBed.inject(HttpTestingController);
    const orders = { name: 'orders', master: '127.0.0.1:6100', dataVersion: 7, itemCount: 2, settings: '{"keys":["id","customer"]}' };
    const myUsers = { name: 'my users', master: '127.0.0.1:6101', dataVersion: null, itemCount: null, settings: null };
    const nodes = [
      { ...sample.nodes[0], metadataVersion: 3, collections: [orders, myUsers] },
      { ...sample.nodes[1], metadataVersion: 3, collections: [orders, myUsers] },
      { ...sample.nodes[2], metadataVersion: 1, collections: [{ ...orders, master: '127.0.0.1:6102' }] },
    ];

    await new Promise((resolve) => setTimeout(resolve));
    http.expectOne('/api/mesh').flush({ ...sample, metadataVersion: 3, collections: [orders, myUsers], nodes });
    await fixture.whenStable();

    const page = fixture.nativeElement as HTMLElement;
    const cards = page.querySelectorAll('.node-card');
    expect(page.querySelector('.section-head')?.textContent).toContain('latest metadata v3');
    expect(cards[0].querySelectorAll('.chips li').length).toBe(2);
    expect(cards[0].textContent).toContain('my users');
    expect(cards[0].querySelector('.badge.synced')).toBeTruthy();
    expect(cards[2].querySelector('.version')?.textContent).toContain('v1');
    expect(cards[2].querySelector('.badge.behind')).toBeTruthy();
    // Each card highlights the collections its node is master of, from its own metadata.
    expect(cards[0].querySelector('.chips li.mastered')?.textContent).toContain('orders');
    expect(cards[1].querySelector('.chips li.mastered')?.textContent).toContain('my users');
    expect(cards[1].querySelector('.master-of')?.textContent).toContain('Master of 1 of 2');
    expect(cards[2].querySelectorAll('.chips li.mastered').length).toBe(1);
    // The data version and item count of each node's copy.
    expect(cards[0].querySelector('.chips li .data')?.textContent).toContain('v7 · 2');
    expect(cards[0].querySelectorAll('.chips li .data').length).toBe(1);
    // The tooltip: master, data, and the keys named in the settings.
    expect(cards[0].querySelector('.chips li')?.getAttribute('title')).toBe('master: 127.0.0.1:6100\ndata v7, 2 items\nkeys: id, customer');
    expect(cards[0].querySelectorAll('.chips li')[1].getAttribute('title')).toBe('master: 127.0.0.1:6101');
    fixture.destroy();
  });

  it('marks a node whose copies are still catching up as syncing', async () => {
    const fixture = TestBed.createComponent(App);
    const http = TestBed.inject(HttpTestingController);
    const invoices = { name: 'invoices', master: '127.0.0.1:6100', dataVersion: 7, itemCount: 1000, settings: '{"keys":4}' };
    const nodes = [
      { ...sample.nodes[0], metadataVersion: 3, collections: [invoices] },
      { ...sample.nodes[1], metadataVersion: 3, collections: [{ ...invoices, dataVersion: 0, itemCount: 0 }] },
      { ...sample.nodes[2], metadataVersion: 3, collections: [invoices] },
    ];

    await new Promise((resolve) => setTimeout(resolve));
    http.expectOne('/api/mesh').flush({ ...sample, metadataVersion: 3, collections: [invoices], nodes });
    await fixture.whenStable();

    const cards = (fixture.nativeElement as HTMLElement).querySelectorAll('.node-card');
    expect(cards[0].querySelector('.badge.synced')?.textContent).toContain('up to date');
    expect(cards[1].querySelector('.badge.behind')?.textContent).toContain('syncing');
    expect(cards[1].querySelector('.badge.synced')).toBeNull();
    expect(cards[1].querySelector('.chips li.syncing')).toBeTruthy();
    expect(cards[2].querySelector('.chips li.syncing')).toBeNull();
    expect(cards[1].querySelector('.chips li')?.getAttribute('title')).toBe(
      'master: 127.0.0.1:6100\ndata v0, 0 items\nsyncing: the master is at v7\n4 keys, unnamed',
    );
    fixture.destroy();
  });

  it('says when a node\'s collections are unknown', async () => {
    const fixture = TestBed.createComponent(App);
    const http = TestBed.inject(HttpTestingController);

    await new Promise((resolve) => setTimeout(resolve));
    http.expectOne('/api/mesh').flush(sample);
    await fixture.whenStable();

    const cards = (fixture.nativeElement as HTMLElement).querySelectorAll('.node-card');
    expect(cards[2].textContent).toContain('did not answer');
    expect(cards[0].textContent).toContain('No collections');
    fixture.destroy();
  });

  it('says when a node is home alone', async () => {
    const fixture = TestBed.createComponent(App);
    const http = TestBed.inject(HttpTestingController);

    await new Promise((resolve) => setTimeout(resolve));
    http.expectOne('/api/mesh').flush({ ...sample, role: 'home-alone', controller: null });
    await fixture.whenStable();

    const page = fixture.nativeElement as HTMLElement;
    expect(page.querySelector('.controller-tile')?.textContent).toContain('none');
    expect(page.querySelector('header .role-home-alone')?.textContent).toContain('home-alone');
    fixture.destroy();
  });

  it('flags an inactive node and does not claim an election', async () => {
    const fixture = TestBed.createComponent(App);
    const http = TestBed.inject(HttpTestingController);

    await new Promise((resolve) => setTimeout(resolve));
    http.expectOne('/api/mesh').flush({ ...sample, active: false, role: 'home-alone', controller: null });
    await fixture.whenStable();

    const page = fixture.nativeElement as HTMLElement;
    expect(page.querySelector('header .badge.down')?.textContent).toContain('inactive');
    expect(page.querySelector('.controller-tile')?.textContent).toContain('node inactive');
    expect(page.querySelector('.controller-tile')?.textContent).not.toContain('electing');
    expect(page.querySelector('.notice')?.textContent).toContain('not current');
    fixture.destroy();
  });

  it('shows the mesh view an inactive node got from an active one', async () => {
    const fixture = TestBed.createComponent(App);
    const http = TestBed.inject(HttpTestingController);

    await new Promise((resolve) => setTimeout(resolve));
    http.expectOne('/api/mesh').flush({ ...sample, active: false, role: 'home-alone', controller: '127.0.0.1:6100', viewSource: '127.0.0.1:6102' });
    await fixture.whenStable();

    const page = fixture.nativeElement as HTMLElement;
    expect(page.querySelector('.notice')?.textContent).toContain('Mesh view from 127.0.0.1:6102');
    expect(page.querySelector('.controller-tile')?.textContent).toContain('127.0.0.1:6100');
    fixture.destroy();
  });
  it('shows the Configuration tab only on a configuration server', async () => {
    const fixture = TestBed.createComponent(App);
    const http = TestBed.inject(HttpTestingController);

    await new Promise((resolve) => setTimeout(resolve));
    http.expectOne('/api/mesh').flush(sample);
    await fixture.whenStable();
    const page = fixture.nativeElement as HTMLElement;
    expect(page.querySelector('.tabs')).toBeNull();

    fixture.componentInstance['status'].set({ ...sample, product: 'config' });
    await fixture.whenStable();
    const tabs = page.querySelectorAll<HTMLButtonElement>('.tabs button');
    expect([...tabs].map((t) => t.textContent?.trim())).toEqual(['Mesh', 'Configuration']);
    expect(page.querySelector('.node-card')).toBeTruthy();

    tabs[1].click();
    await fixture.whenStable();
    expect(page.querySelector('.node-card')).toBeNull();
    expect(location.hash).toBe('#config');
    tabs[0].click();
    await fixture.whenStable();
    expect(page.querySelector('.node-card')).toBeTruthy();
    expect(location.hash).toBe('');
    fixture.destroy();
  });
});
