import { target } from './screen-link';

describe('assistant screen links', () => {
  it('opens only screens of the app, and settings only for the owner', () => {
    expect(target({ screen: 'document', id: 'abc' }, false)?.path).toEqual(['inbox', 'abc']);
    expect(target({ screen: 'document', id: null }, false)).toBeNull();
    expect(target({ screen: 'settings', id: null }, false)).toBeNull();
    expect(target({ screen: 'settings', id: null }, true)?.path).toEqual(['settings']);
    expect(target({ screen: 'https://example.com', id: null }, true)).toBeNull();
  });
});
