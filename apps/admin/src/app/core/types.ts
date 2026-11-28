// Hand-written from docs/contracts/platform-openapi.yaml 0.3.0 (platform realm only; never the company contract).
export type SupportStatus = 'OPEN' | 'IN_PROGRESS' | 'WAITING_ON_CUSTOMER' | 'RESOLVED' | 'CLOSED';
export type SupportPriority = 'LOW' | 'NORMAL' | 'HIGH';

export interface PlatformUser {
  userName: string;
  displayName: string;
  role: string;
  mustChangePassword: boolean;
  mfaEnabled: boolean;
}

export interface MfaChallenge {
  mfaRequired: true;
  expiresInSeconds: number;
}

/** Secret material: component memory only, never stored or logged. */
export interface MfaEnrollment {
  otpauthUri: string;
  manualKey: string;
  algorithm: string;
  digits: number;
  period: number;
}

export interface SupportRequestSummary {
  supportRequestId: string;
  number: number;
  category: string;
  priority: string;
  title: string;
  status: string;
  requesterDisplayName: string;
  requesterRoles: string[];
  createdAt: string;
  updatedAt: string;
  etag: string;
}

export interface SupportMessage {
  messageId: number;
  authorRealm: string;
  authorDisplayName: string;
  isOwn: boolean;
  body: string;
  createdAt: string;
}

export interface SupportEvent {
  eventId: number;
  eventType: string;
  fromStatus: string | null;
  toStatus: string | null;
  fromPriority: string | null;
  toPriority: string | null;
  actorRealm: string;
  actorDisplayName: string;
  traceId: string | null;
  occurredAt: string;
}

export interface SupportRequestDetail extends SupportRequestSummary {
  clientChannel: string;
  appVersion: string | null;
  route: string | null;
  lastTraceId: string | null;
  messages: SupportMessage[];
  events: SupportEvent[];
}

export interface SupportRequestPage {
  items: SupportRequestSummary[];
  nextCursor: string | null;
}

/** Body plus the ETag header exactly as received (quotes included). */
export interface Versioned<T> {
  body: T;
  etag: string | null;
}
