import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { OAuthService } from 'angular-oauth2-oidc';
import { vi } from 'vitest';
import { AuthService } from './auth.service';

function makeJwt(payload: Record<string, unknown>): string {
  const header = btoa(JSON.stringify({ alg: 'RS256', typ: 'JWT' }))
    .replace(/\+/g, '-')
    .replace(/\//g, '_')
    .replace(/=+$/, '');
  const body = btoa(JSON.stringify(payload))
    .replace(/\+/g, '-')
    .replace(/\//g, '_')
    .replace(/=+$/, '');
  return `${header}.${body}.sig`;
}

describe('AuthService', () => {
  let service: AuthService;
  let oauthMock: {
    tokenEndpoint: string | null;
    configure: ReturnType<typeof vi.fn>;
    loadDiscoveryDocument: ReturnType<typeof vi.fn>;
    fetchTokenUsingPasswordFlow: ReturnType<typeof vi.fn>;
    loadUserProfile: ReturnType<typeof vi.fn>;
    logOut: ReturnType<typeof vi.fn>;
    hasValidAccessToken: ReturnType<typeof vi.fn>;
    getIdentityClaims: ReturnType<typeof vi.fn>;
    getAccessToken: ReturnType<typeof vi.fn>;
  };
  let routerMock: { navigate: ReturnType<typeof vi.fn> };

  beforeEach(() => {
    oauthMock = {
      tokenEndpoint: null,
      configure: vi.fn(),
      loadDiscoveryDocument: vi.fn(),
      fetchTokenUsingPasswordFlow: vi.fn(),
      loadUserProfile: vi.fn(),
      logOut: vi.fn(),
      hasValidAccessToken: vi.fn().mockReturnValue(false),
      getIdentityClaims: vi.fn().mockReturnValue(null),
      getAccessToken: vi.fn().mockReturnValue(''),
    };
    routerMock = {
      navigate: vi.fn().mockResolvedValue(true),
    };

    TestBed.configureTestingModule({
      providers: [
        AuthService,
        { provide: OAuthService, useValue: oauthMock },
        { provide: Router, useValue: routerMock },
      ],
    });

    service = TestBed.inject(AuthService);
  });

  it('configure_WhenCalled_ConfiguresPasswordFlowWithoutOidc', () => {
    service.configure();

    expect(oauthMock.configure).toHaveBeenCalledWith(
      expect.objectContaining({
        clientId: 'shortener-api',
        scope: 'openid profile email',
        oidc: false,
      }),
    );
  });

  it('userName_WhenIdentityClaimsPresent_ReturnsPreferredUsername', () => {
    oauthMock.getIdentityClaims.mockReturnValue({
      preferred_username: 'alice',
      email: 'alice@example.com',
    });

    expect(service.userName).toBe('alice');
  });

  it('userName_WhenIdentityClaimsNullAndJwtAccessTokenPresent_DecodesPreferredUsername', () => {
    oauthMock.getIdentityClaims.mockReturnValue(null);
    oauthMock.getAccessToken.mockReturnValue(
      makeJwt({ preferred_username: 'bob', email: 'bob@example.com' }),
    );

    expect(service.userName).toBe('bob');
  });

  it('userName_WhenNoClaimsAndNoToken_ReturnsEmptyString', () => {
    oauthMock.getIdentityClaims.mockReturnValue(null);
    oauthMock.getAccessToken.mockReturnValue('');

    expect(service.userName).toBe('');
  });

  it('login_WhenDiscoveryStillInFlightFromInit_AwaitsExistingDiscoveryWithoutDuplicateCall', async () => {
    let resolveDiscovery!: () => void;
    oauthMock.loadDiscoveryDocument.mockImplementation(
      () =>
        new Promise<void>((resolve) => {
          resolveDiscovery = () => {
            oauthMock.tokenEndpoint = 'http://localhost:8080/realms/shortener/protocol/openid-connect/token';
            resolve();
          };
        }),
    );
    oauthMock.fetchTokenUsingPasswordFlow.mockResolvedValue({ access_token: 'tok' });
    oauthMock.loadUserProfile.mockResolvedValue({ info: { preferred_username: 'alice' } });

    const initPromise = service.init();
    const loginPromise = service.login('alice', 'alice');

    expect(oauthMock.loadDiscoveryDocument).toHaveBeenCalledTimes(1);

    resolveDiscovery();
    await initPromise;
    const result = await loginPromise;

    expect(result).toEqual({ ok: true });
    expect(oauthMock.fetchTokenUsingPasswordFlow).toHaveBeenCalledWith('alice', 'alice');
    expect(oauthMock.loadUserProfile).toHaveBeenCalledTimes(1);
  });

  it('login_WhenStartupDiscoveryFailed_RetriesDiscoveryAndSucceedsOnceKeycloakReady', async () => {
    oauthMock.loadDiscoveryDocument
      .mockRejectedValueOnce(new HttpErrorResponse({ status: 0, statusText: 'Unknown Error' }))
      .mockImplementationOnce(async () => {
        oauthMock.tokenEndpoint = 'http://localhost:8080/realms/shortener/protocol/openid-connect/token';
      });
    oauthMock.fetchTokenUsingPasswordFlow.mockResolvedValue({ access_token: 'tok' });
    oauthMock.loadUserProfile.mockResolvedValue({ info: { preferred_username: 'alice' } });

    await service.init();
    expect(oauthMock.tokenEndpoint).toBeNull();

    const result = await service.login('alice', 'alice');

    expect(result).toEqual({ ok: true });
    expect(oauthMock.loadDiscoveryDocument).toHaveBeenCalledTimes(2);
    expect(oauthMock.fetchTokenUsingPasswordFlow).toHaveBeenCalledWith('alice', 'alice');
  });

  it('login_WhenDiscoveryFailsDuringLogin_ReturnsServiceUnavailable', async () => {
    oauthMock.loadDiscoveryDocument.mockRejectedValue(
      new HttpErrorResponse({ status: 0, statusText: 'Unknown Error' }),
    );

    const result = await service.login('alice', 'alice');

    expect(result).toEqual({ ok: false, reason: 'service_unavailable' });
    expect(oauthMock.fetchTokenUsingPasswordFlow).not.toHaveBeenCalled();
  });

  it('login_WhenCredentialsRejectedWith401_ReturnsInvalidCredentials', async () => {
    oauthMock.tokenEndpoint = 'http://localhost:8080/realms/shortener/protocol/openid-connect/token';
    oauthMock.fetchTokenUsingPasswordFlow.mockRejectedValue(
      new HttpErrorResponse({ status: 401, statusText: 'Unauthorized' }),
    );

    const result = await service.login('alice', 'wrong');

    expect(result).toEqual({ ok: false, reason: 'invalid_credentials' });
  });

  it('login_WhenTokenEndpointReturns503_ReturnsServiceUnavailable', async () => {
    oauthMock.tokenEndpoint = 'http://localhost:8080/realms/shortener/protocol/openid-connect/token';
    oauthMock.fetchTokenUsingPasswordFlow.mockRejectedValue(
      new HttpErrorResponse({ status: 503, statusText: 'Service Unavailable' }),
    );

    const result = await service.login('alice', 'alice');

    expect(result).toEqual({ ok: false, reason: 'service_unavailable' });
  });

  it('login_WhenUserProfileLoadFailsAfterTokenIssued_StillReturnsOk', async () => {
    oauthMock.tokenEndpoint = 'http://localhost:8080/realms/shortener/protocol/openid-connect/token';
    oauthMock.fetchTokenUsingPasswordFlow.mockResolvedValue({ access_token: 'tok' });
    oauthMock.loadUserProfile.mockRejectedValue(new HttpErrorResponse({ status: 503 }));

    const result = await service.login('alice', 'alice');

    expect(result).toEqual({ ok: true });
  });

  it('logout_WhenCalled_SuppressesIdpRedirectAndNavigatesToLogin', () => {
    service.logout();

    expect(oauthMock.logOut).toHaveBeenCalledWith(true);
    expect(routerMock.navigate).toHaveBeenCalledWith(['/login']);
  });
});
