import { rowLabel, rowValue } from './action-card';

describe('assistant cards', () => {
  it('shows the stored values, and a date as the same calendar day', () => {
    expect(rowValue({ label: 'Total', value: '999.60', type: 'Money' })).toContain('999');
    expect(rowValue({ label: 'Bill date', value: '2026-11-01', type: 'Date' })).toContain('1');
    expect(rowValue({ label: 'Bill date', value: '2026-11-01', type: 'Date' })).not.toContain('31');
    expect(rowLabel({ label: 'Raw materials', value: '1', type: 'Money' })).toBe('Raw materials');
  });
});
