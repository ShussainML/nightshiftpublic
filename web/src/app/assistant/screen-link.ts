import { ScreenLink } from '../core/assistant.service';
import { t } from '../core/i18n';

export interface Target {
  path: string[];
  label: string;
}

/** The screen an answer's button opens, or null for one this person should not be offered. */
export function target(link: ScreenLink, isOwner: boolean): Target | null {
  switch (link.screen) {
    case 'queue': return { path: ['queue'], label: t('Morning queue') };
    case 'inbox': return { path: ['inbox'], label: t('Inbox') };
    case 'new-bill': return { path: ['bills', 'new'], label: t('New bill') };
    case 'accounting': return { path: ['accounting'], label: t('Accounting') };
    case 'team': return { path: ['team'], label: t('Team') };
    case 'settings': return isOwner ? { path: ['settings'], label: t('Settings') } : null;
    case 'account': return { path: ['account'], label: t('Your account') };
    case 'activity': return { path: ['activity'], label: t('Activity') };
    case 'document': return link.id ? { path: ['inbox', link.id], label: t('Open the document') } : null;
    default: return null;
  }
}
