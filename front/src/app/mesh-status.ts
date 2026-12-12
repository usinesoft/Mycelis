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
}

export type NodeRole = 'slave' | 'candidate' | 'controller' | 'home-alone';

export interface NodeStatus {
  address: string;
  rank: number;
  isSelf: boolean;
  isConnected: boolean;
  direction: 'none' | 'outgoing' | 'incoming';
  state: 'active' | 'disabled';
  metadataVersion: number | null;
  role: NodeRole | null;
  millisecondsSinceLastHeartbeat: number | null;
  messagesSent: number;
  messagesReceived: number;
  bytesSent: number;
  bytesReceived: number;
  heartbeatsSent: number;
  heartbeatsReceived: number;
}
