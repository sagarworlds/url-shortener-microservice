import { validateHttpUrl } from './http-url.validator';

describe('validateHttpUrl', () => {
  it.each([
    'http://example.com',
    'https://example.com/some/path?query=1',
    'HTTP://EXAMPLE.COM',
    'http://localhost:5000/callback',
  ])('accepts valid absolute http/https URL: %s', (url) => {
    expect(validateHttpUrl(url)).toBeNull();
  });

  it.each(['', null, undefined])('defers empty value %s to required validator', (value) => {
    expect(validateHttpUrl(value)).toBeNull();
  });

  it.each([
    '   ',
    'not-a-url',
    'example.com',
    '/relative/path',
    'ftp://example.com/file.txt',
    'javascript:alert(1)',
    'https:example.com',
    'http://',
    'https://',
    'https://exa mple.com',
  ])('rejects invalid or non-http(s) URL: %s', (url) => {
    expect(validateHttpUrl(url)).toEqual({ httpUrl: true });
  });
});
