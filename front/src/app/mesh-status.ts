/** Shape of GET /api/mesh (see back/src/Mycelis/MonitoringApi.cs). */
export interface MeshStatus {
  self: string;
  rank: number;
  role: NodeRole;
  /** Controller as seen by this node; null while none is elected. */
  controller: string | null;
  metadataVersion: number;
  nodeCount: number;
  connectedPeers: number;
  activePeers: number;
  messagesSent: number;
  messagesReceived: number;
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
