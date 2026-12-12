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
  nodeCount: 3,
  connectedPeers: 1,
  activePeers: 1,
  connectedClients: 2,
  messagesSent: 5,
  messagesReceived: 7,
  nodes: [
    { address: '127.0.0.1:6100', rank: 0, isSelf: false, isConnected: true, direction: 'incoming', state: 'active', metadataVersion: 0, role: 'controller', millisecondsSinceLastHeartbeat: 400, messagesSent: 5, messagesReceived: 7, bytesSent: 50, bytesReceived: 70, heartbeatsSent: 12, heartbeatsReceived: 12 },
    { address: '127.0.0.1:6101', rank: 1, isSelf: true, isConnected: false, direction: 'none', state: 'active', metadataVersion: 0, role: 'slave', millisecondsSinceLastHeartbeat: null, messagesSent: 0, messagesReceived: 0, bytesSent: 0, bytesReceived: 0, heartbeatsSent: 0, heartbeatsReceived: 0 },
    { address: '127.0.0.1:6102', rank: 2, isSelf: false, isConnected: true, direction: 'outgoing', state: 'disabled', metadataVersion: 0, role: 'candidate', millisecondsSinceLastHeartbeat: 3500, messagesSent: 0, messagesReceived: 0, bytesSent: 0, bytesReceived: 0, heartbeatsSent: 9, heartbeatsReceived: 9 },
  ],
};

describe('App', () => {
  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [App],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
  });

  it('renders one row per node with its heartbeat state', async () => {
    const fixture = TestBed.createComponent(App);
    const http = TestBed.inject(HttpTestingController);

    await new Promise((resolve) => setTimeout(resolve)); // let the first poll fire
    http.expectOne('/api/mesh').flush(sample);
    await fixture.whenStable();

    const rows = (fixture.nativeElement as HTMLElement).querySelectorAll('tbody tr');
    expect(rows.length).toBe(3);
    expect(rows[0].textContent).toContain('active');
    expect(rows[0].textContent).toContain('0.4 s ago');
    expect(rows[1].textContent).toContain('self');
    expect(rows[2].textContent).toContain('disabled');
    fixture.destroy();
  });

  it('shows the controller and highlights its row', async () => {
    const fixture = TestBed.createComponent(App);
    const http = TestBed.inject(HttpTestingController);

    await new Promise((resolve) => setTimeout(resolve));
    http.expectOne('/api/mesh').flush(sample);
    await fixture.whenStable();

    const page = fixture.nativeElement as HTMLElement;
    const rows = page.querySelectorAll('tbody tr');
    expect(page.querySelector('.controller-tile')?.textContent).toContain('127.0.0.1:6100');
    expect(rows[0].classList).toContain('controller-row');
    expect(rows[0].querySelector('.role-controller')).toBeTruthy();
    expect(page.textContent).toContain('Clients');
    expect(rows[2].querySelector('.badge.role-candidate')).toBeNull(); // a disabled node's last role is not shown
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
});
