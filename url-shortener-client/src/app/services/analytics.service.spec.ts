import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { OAuthService } from 'angular-oauth2-oidc';
import { vi } from 'vitest';
import { AnalyticsResponse, AnalyticsService } from './analytics.service';

describe('AnalyticsService', () => {
  let service: AnalyticsService;
  let httpTesting: HttpTestingController;
  let oauthMock: { getAccessToken: ReturnType<typeof vi.fn> };

  const stubStats: AnalyticsResponse = {
    code: 'abc1234',
    totalClicks: 42,
    dailyClicks: [{ date: '2026-12-01', count: 42 }],
  };

  beforeEach(() => {
    oauthMock = {
      getAccessToken: vi.fn().mockReturnValue('test-token'),
    };

    TestBed.configureTestingModule({
      providers: [
        AnalyticsService,
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: OAuthService, useValue: oauthMock },
      ],
    });

    service = TestBed.inject(AnalyticsService);
    httpTesting = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    httpTesting.verify();
  });

  it('getStats_WhenCodeIsPlain_RequestsSingleSegmentWithBearerToken', () => {
    let response: AnalyticsResponse | undefined;
    service.getStats('abc1234').subscribe((res) => (response = res));

    const req = httpTesting.expectOne('/api/analytics/abc1234');
    expect(req.request.method).toBe('GET');
    expect(req.request.headers.get('Authorization')).toBe('Bearer test-token');
    req.flush(stubStats);

    expect(response).toEqual(stubStats);
  });

  it.each([
    ['question mark', 'abc1234?foo=1', '/api/analytics/abc1234%3Ffoo%3D1'],
    ['hash', 'abc1234#frag', '/api/analytics/abc1234%23frag'],
    ['slash', 'abc/1234', '/api/analytics/abc%2F1234'],
    ['percent', 'abc%3Ffoo', '/api/analytics/abc%253Ffoo'],
    ['spaces', 'abc 1234', '/api/analytics/abc%201234'],
    ['combined special characters', 'a?b#c/d%e f', '/api/analytics/a%3Fb%23c%2Fd%25e%20f'],
  ])(
    'getStats_WhenCodeContains%s_PercentEncodesIntoSinglePathSegment',
    (_label, rawCode, expectedUrl) => {
      service.getStats(rawCode).subscribe();

      const req = httpTesting.expectOne(expectedUrl);
      expect(req.request.method).toBe('GET');
      req.flush(stubStats);
    },
  );
});
