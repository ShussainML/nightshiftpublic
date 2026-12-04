import { CardRow } from '../core/assistant.service';
import { locale, t } from '../core/i18n';
import { day } from '../ui/format';

/** What each prepared change is called, written out so the translation check sees every one. */
export function cardTitle(kind: string): string {
  switch (kind) {
    case 'approve_bill': return t('Approve this bill and write it to your books?');
    case 'reject_bill': return t('Reject this bill?');
    case 'create_bill': return t('Save this draft bill?');
    case 'set_aside': return t('Set this document aside?');
    case 'put_back': return t('Put this document back?');
    case 'read_document': return t('Have the books agent read this document?');
    case 'read_waiting': return t('Have the books agent read the waiting documents?');
    case 'sync_books': return t('Copy the latest lists from QuickBooks?');
    case 'invite': return t('Create an invitation?');
    default: return kind;
  }
}

/** Fixed labels are translated; a label that is an account name stays as the books have it. */
export function rowLabel(row: CardRow): string {
  switch (row.label) {
    case 'Supplier': return t('Supplier');
    case 'Number': return t('Number');
    case 'Bill date': return t('Bill date');
    case 'Due date': return t('Due date');
    case 'Total': return t('Total');
    case 'Reason': return t('Reason');
    case 'Warning': return t('Warning');
    case 'Document': return t('Document');
    case 'Documents': return t('Documents');
    case 'Company': return t('Company');
    case 'Email': return t('Email');
    case 'Role': return t('Role');
    default: return row.label;
  }
}

export function rowValue(row: CardRow): string {
  switch (row.type) {
    case 'Money':
      return new Intl.NumberFormat(locale, { minimumFractionDigits: 2, maximumFractionDigits: 2 }).format(Number(row.value));
    case 'Date':
      // A calendar date: read as local, or it would show as the day before west of Greenwich.
      return day(`${row.value}T00:00:00`);
    case 'Role':
      return row.value === 'Approver' ? t('Approver') : t('Viewer');
    default:
      return row.label === 'Warning' && row.value === 'Possible duplicate' ? t('Possible duplicate') : row.value;
  }
}
