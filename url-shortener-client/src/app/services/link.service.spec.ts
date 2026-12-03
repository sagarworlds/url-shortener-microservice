import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { OAuthService } from 'angular-oauth2-oidc';
import { vi } from 'vitest';
import { LinkResponse, LinkService } from './link.service';

describe('LinkService', () => {
  let service: LinkService;
  let httpTesting: HttpTestingController;
  let oauthMock: { getAccessToken: ReturnType<typeof vi.fn> };

  const stubLink: LinkResponse = {
    code: 'abc1234',
    shortUrl: 'https://sho.rt/abc1234',
    url: 'https://example.com',
    expiresAt: null,
  };

  beforeEach(() => {
    oauthMock = {
      getAccessToken: vi.fn().mockReturnValue('test-token'),
    };

    TestBed.configureTestingModule({
      providers: [
        LinkService,
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: OAuthService, useValue: oauthMock },
      ],
    });

    service = TestBed.inject(LinkService);
    httpTesting = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    httpTesting.verify();
  });

  it('get_WhenCodeIsPlain_RequestsSingleSegmentWithBearerToken', () => {
    let response: LinkResponse | undefined;
    service.get('abc1234').subscribe((res) => (response = res));

    const req = httpTesting.expectOne('/api/links/abc1234');
    expect(req.request.method).toBe('GET');
    expect(req.request.headers.get('Authorization')).toBe('Bearer test-token');
    req.flush(stubLink);

    expect(response).toEqual(stubLink);
  });

  it.each([
    ['question mark', 'abc1234?foo=1', '/api/links/abc1234%3Ffoo%3D1'],
    ['hash', 'abc1234#frag', '/api/links/abc1234%23frag'],
    ['slash', 'abc/1234', '/api/links/abc%2F1234'],
    ['percent', 'abc%2F1234', '/api/links/abc%252F1234'],
    ['spaces', 'abc 1234', '/api/links/abc%201234'],
    ['combined special characters', 'a?b#c/d%e f', '/api/links/a%3Fb%23c%2Fd%25e%20f'],
    ['pasted full URL', 'http://localhost:5295/abc1234', '/api/links/http%3A%2F%2Flocalhost%3A5295%2Fabc1234'],
  ])('get_WhenCodeContains%s_PercentEncodesIntoSinglePathSegment', (_label, rawCode, expectedUrl) => {
    service.get(rawCode).subscribe();

    const req = httpTesting.expectOne(expectedUrl);
    expect(req.request.method).toBe('GET');
    req.flush(stubLink);
  });

  it.each([
    ['question mark', 'abc1234?foo=1', '/api/links/abc1234%3Ffoo%3D1'],
    ['hash', 'abc1234#frag', '/api/links/abc1234%23frag'],
    ['slash', 'abc/1234', '/api/links/abc%2F1234'],
    ['percent', 'abc%2F1234', '/api/links/abc%252F1234'],
    ['spaces', 'abc 1234', '/api/links/abc%201234'],
    ['combined special characters', 'a?b#c/d%e f', '/api/links/a%3Fb%23c%2Fd%25e%20f'],
  ])('delete_WhenCodeContains%s_PercentEncodesIntoSinglePathSegment', (_label, rawCode, expectedUrl) => {
    service.delete(rawCode).subscribe();

    const req = httpTesting.expectOne(expectedUrl);
    expect(req.request.method).toBe('DELETE');
    expect(req.request.headers.get('Authorization')).toBe('Bearer test-token');
    req.flush(null);
  });
});
