import { HttpClient, HttpErrorResponse, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { vi } from 'vitest';
import { AnalyticsService } from '../services/analytics.service';
import { AuthService } from '../services/auth.service';
import { LinkService } from '../services/link.service';
import { authInterceptor, isApiRequest } from './auth.interceptor';

describe('isApiRequest', () => {
  it.each([
    '/api',
    '/api/links',
    '/api/links/abc123',
    '/api/analytics/abc123',
    '/api?check=1',
  ])('returns true for relative API URL %s', (url) => {
    expect(isApiRequest(url, '/api')).toBe(true);
    expect(isApiRequest(url, '/api/')).toBe(true);
  });

  it.each([
    '/apiv2/links',
    '/api-other/links',
    'https://evil.com/api/links',
    'http://localhost:8080/realms/shortener/.well-known/openid-configuration',
    'http://localhost:8080/realms/shortener/protocol/openid-connect/token',
    '',
  ])('returns false for non-API or third-party URL %s', (url) => {
    expect(isApiRequest(url, '/api')).toBe(false);
  });

  it('scopes absolute apiBase strictly to matching origin and prefix', () => {
    expect(isApiRequest('https://api.example.com/api/links', 'https://api.example.com/api')).toBe(
      true,
    );
    expect(isApiRequest('https://evil.com/api/links', 'https://api.example.com/api')).toBe(false);
    expect(
      isApiRequest('https://api.example.com/apiv2/links', 'https://api.example.com/api'),
    ).toBe(false);
  });
});

describe('authInterceptor', () => {
  let http: HttpClient;
  let httpTesting: HttpTestingController;
  let linkService: LinkService;
  let analyticsService: AnalyticsService;
  let authMock: {
    isLoggedIn: boolean;
    accessToken: string;
    logout: ReturnType<typeof vi.fn>;
  };

  beforeEach(() => {
    authMock = {
      isLoggedIn: true,
      accessToken: 'valid-jwt-token',
      logout: vi.fn(),
    };

    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([authInterceptor])),
        provideHttpClientTesting(),
        { provide: AuthService, useValue: authMock },
      ],
    });

    http = TestBed.inject(HttpClient);
    httpTesting = TestBed.inject(HttpTestingController);
    linkService = TestBed.inject(LinkService);
    analyticsService = TestBed.inject(AnalyticsService);
  });

  afterEach(() => {
    httpTesting.verify();
  });

  it('attaches Bearer token for LinkService and AnalyticsService API calls when logged in', () => {
    linkService.create({ url: 'https://example.com' }).subscribe();
    const createReq = httpTesting.expectOne('/api/links');
    expect(createReq.request.headers.get('Authorization')).toBe('Bearer valid-jwt-token');
    createReq.flush({ code: 'abc1234', shortUrl: 'https://sho.rt/abc1234', url: 'https://example.com', expiresAt: null });

    linkService.get('abc1234').subscribe();
    const getReq = httpTesting.expectOne('/api/links/abc1234');
    expect(getReq.request.headers.get('Authorization')).toBe('Bearer valid-jwt-token');
    getReq.flush({ code: 'abc1234', shortUrl: 'https://sho.rt/abc1234', url: 'https://example.com', expiresAt: null });

    linkService.delete('abc1234').subscribe();
    const deleteReq = httpTesting.expectOne('/api/links/abc1234');
    expect(deleteReq.request.headers.get('Authorization')).toBe('Bearer valid-jwt-token');
    deleteReq.flush(null);

    analyticsService.getStats('abc1234').subscribe();
    const statsReq = httpTesting.expectOne('/api/analytics/abc1234');
    expect(statsReq.request.headers.get('Authorization')).toBe('Bearer valid-jwt-token');
    statsReq.flush({ code: 'abc1234', totalClicks: 0, dailyClicks: [] });

    expect(authMock.logout).not.toHaveBeenCalled();
  });

  it('does not attach Authorization header or recover session for third-party requests', () => {
    let receivedError: HttpErrorResponse | undefined;
    http
      .post('http://localhost:8080/realms/shortener/protocol/openid-connect/token', {})
      .subscribe({
        error: (err: HttpErrorResponse) => {
          receivedError = err;
        },
      });

    const req = httpTesting.expectOne(
      'http://localhost:8080/realms/shortener/protocol/openid-connect/token',
    );
    expect(req.request.headers.has('Authorization')).toBe(false);
    req.flush({ error: 'invalid_grant' }, { status: 401, statusText: 'Unauthorized' });

    expect(receivedError?.status).toBe(401);
    expect(authMock.logout).not.toHaveBeenCalled();
  });

  it('does not attach token or send request when token is expired, and triggers logout recovery', () => {
    authMock.isLoggedIn = false;
    authMock.accessToken = 'stale-expired-token';

    let receivedError: HttpErrorResponse | undefined;
    linkService.get('abc1234').subscribe({
      error: (err: HttpErrorResponse) => {
        receivedError = err;
      },
    });

    httpTesting.expectNone('/api/links/abc1234');
    expect(authMock.logout).toHaveBeenCalledTimes(1);
    expect(receivedError).toBeInstanceOf(HttpErrorResponse);
    expect(receivedError?.status).toBe(401);
  });

  it.each(['', '   '])(
    'does not attach token or send request when accessToken is "%s", and triggers logout recovery',
    (emptyToken) => {
      authMock.isLoggedIn = true;
      authMock.accessToken = emptyToken;

      let receivedError: HttpErrorResponse | undefined;
      analyticsService.getStats('abc1234').subscribe({
        error: (err: HttpErrorResponse) => {
          receivedError = err;
        },
      });

      httpTesting.expectNone('/api/analytics/abc1234');
      expect(authMock.logout).toHaveBeenCalledTimes(1);
      expect(receivedError).toBeInstanceOf(HttpErrorResponse);
      expect(receivedError?.status).toBe(401);
    },
  );

  it('clears stale session via logout when API responds with 401 Unauthorized', () => {
    let receivedError: HttpErrorResponse | undefined;
    linkService.create({ url: 'https://example.com' }).subscribe({
      error: (err: HttpErrorResponse) => {
        receivedError = err;
      },
    });

    const req = httpTesting.expectOne('/api/links');
    expect(req.request.headers.get('Authorization')).toBe('Bearer valid-jwt-token');
    req.flush(null, { status: 401, statusText: 'Unauthorized' });

    expect(authMock.logout).toHaveBeenCalledTimes(1);
    expect(receivedError?.status).toBe(401);
  });

  it('does not call logout on non-401 API errors such as 404 or 500', () => {
    let receivedError: HttpErrorResponse | undefined;
    linkService.get('missing').subscribe({
      error: (err: HttpErrorResponse) => {
        receivedError = err;
      },
    });

    const req = httpTesting.expectOne('/api/links/missing');
    req.flush({ title: 'Not Found' }, { status: 404, statusText: 'Not Found' });

    expect(authMock.logout).not.toHaveBeenCalled();
    expect(receivedError?.status).toBe(404);
  });
});
