import type { SupportStatus } from './types';

export interface Transition {
  to: SupportStatus;
  label: string;
}

// UX convenience mirroring ADR-057 P3 / contract changeStatus text; the server stays authoritative (409 on drift).
export const ADMIN_TRANSITIONS: Readonly<Record<SupportStatus, readonly Transition[]>> = {
  OPEN: [
    { to: 'IN_PROGRESS', label: 'İşleme al' },
    { to: 'WAITING_ON_CUSTOMER', label: 'Müşteriden yanıt bekle' },
    { to: 'RESOLVED', label: 'Çözüldü yap' },
  ],
  IN_PROGRESS: [
    { to: 'WAITING_ON_CUSTOMER', label: 'Müşteriden yanıt bekle' },
    { to: 'RESOLVED', label: 'Çözüldü yap' },
  ],
  WAITING_ON_CUSTOMER: [
    { to: 'IN_PROGRESS', label: 'İşleme al' },
    { to: 'RESOLVED', label: 'Çözüldü yap' },
  ],
  RESOLVED: [{ to: 'IN_PROGRESS', label: 'Yeniden işleme al' }],
  CLOSED: [],
};

export function transitionsFrom(status: string): readonly Transition[] {
  return (ADMIN_TRANSITIONS as Record<string, readonly Transition[]>)[status] ?? [];
}
