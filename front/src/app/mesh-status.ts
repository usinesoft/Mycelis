/** Shape of GET /api/mesh (see back/src/Mycelis/MonitoringApi.cs). */
export interface MeshStatus {
  self: string;
  rank: number;
  /** False after a client 'stop': the node sends no heartbeats and is seen disabled by its peers. */
  active: boolean;
  role: NodeRole;
  /** Controller as seen by this node; null while none is elected. */
  controller: string | null;
  metadataVersion: number;
  /** Collections of this node's metadata, in creation order. */
  collections: Collection[];
  nodeCount: number;
  connectedPeers: number;
  activePeers: number;
  /** MeshClient connections served by this node. */
  connectedClients: number;
  messagesSent: number;
  messagesReceived: number;
  /**
   * Set when this node is inactive: the active node whose view supplies the node states, roles and controller
   * (this node's own view is stale). Counters stay this node's.
   */
  viewSource: string | null;
  nodes: NodeStatus[];
  /** The product the node runs ('config' adds the Configuration tab); null or absent for the plain mesh. */
  product?: string | null;
}

/** A collection and its master: the node that manages its data changes. */
export interface Collection {
  name: string;
  master: string | null;
  /** Version of this node's copy of the data: + 1 for every change; null if the node has no store for it yet. */
  dataVersion: number | null;
  itemCount: number | null;
  /** The collection's settings, in its product's format (the cache's: {"keys":["id","customer"]}); null for none. */
  settings: string | null;
}

export type NodeRole = 'slave' | 'candidate' | 'controller' | 'home-alone';

export interface NodeStatus {
  address: string;
  rank: number;
  isSelf: boolean;
  isConnected: boolean;
  direction: 'none' | 'outgoing' | 'incoming';
  state: 'active' | 'disabled';
  /** Read from the node itself; else the version of its last heartbeat; null if never heard from. */
  metadataVersion: number | null;
  /** The collections of the node's own metadata, read from it; null if it did not answer. */
  collections: Collection[] | null;
  role: NodeRole | null;
  /** Where the node runs (its Mesh:Datacenter / Mesh:Rack); null when not set or not heard from. */
  datacenter: string | null;
  rack: string | null;
  /** The node can only open connections: nobody connects to it, and two such nodes are never connected. */
  outboundOnly: boolean;
  millisecondsSinceLastHeartbeat: number | null;
  messagesSent: number;
  messagesReceived: number;
  bytesSent: number;
  bytesReceived: number;
  heartbeatsSent: number;
  heartbeatsReceived: number;
}
