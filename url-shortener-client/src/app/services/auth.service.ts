import { HttpErrorResponse } from '@angular/common/http';
import { Injectable } from '@angular/core';
import { Router } from '@angular/router';
import { AuthConfig, OAuthService } from 'angular-oauth2-oidc';
import { environment } from '../../environments/environment';

export type LoginResult =
  | { ok: true }
  | { ok: false; reason: 'invalid_credentials' | 'service_unavailable' };

@Injectable({ providedIn: 'root' })
export class AuthService {
  private discoveryPromise: Promise<void> | null = null;

  constructor(
    private oauth: OAuthService,
    private router: Router,
  ) {}

  configure(): void {
    const config: AuthConfig = {
      issuer: environment.auth.issuer,
      clientId: environment.auth.clientId,
      scope: environment.auth.scope,
      requireHttps: environment.auth.requireHttps,
      showDebugInformation: environment.auth.showDebugInformation,
      oidc: environment.auth.oidc,
    };
    this.oauth.configure(config);
  }

  async init(): Promise<void> {
    try {
      await this.ensureDiscoveryLoaded();
    } catch (err) {
      // Discovery may fail if Keycloak is still starting; login() retries on demand.
      console.warn('OIDC discovery failed during startup; will retry on login.', err);
    }
  }

  /**
   * Login using Resource Owner Password Credentials grant.
   * Matches: curl ... -d grant_type=password -d client_id=shortener-api -d username=alice -d password=alice
   */
  async login(username: string, password: string): Promise<LoginResult> {
    try {
      await this.ensureDiscoveryLoaded();
    } catch (err) {
      console.error('Failed to load OIDC discovery document.', err);
      return { ok: false, reason: 'service_unavailable' };
    }

    try {
      await this.oauth.fetchTokenUsingPasswordFlow(username, password);
    } catch (err) {
      if (this.isInvalidCredentialsError(err)) {
        return { ok: false, reason: 'invalid_credentials' };
      }
      console.error('Authentication request failed.', err);
      return { ok: false, reason: 'service_unavailable' };
    }

    try {
      await this.oauth.loadUserProfile();
    } catch (err) {
      console.warn('Failed to load user profile; falling back to access token claims.', err);
    }

    return { ok: true };
  }

  logout(): void {
    // Password-flow logins do not store an id_token; suppress external IdP redirect
    // so the user is not stranded on Keycloak's logout page without id_token_hint.
    this.oauth.logOut(true);
    void this.router.navigate(['/login']);
  }

  get isLoggedIn(): boolean {
    return this.oauth.hasValidAccessToken();
  }

  get userName(): string {
    const claims = this.oauth.getIdentityClaims() as Record<string, unknown> | null;
    const identityName = this.extractUserName(claims);
    if (identityName) {
      return identityName;
    }

    const accessTokenClaims = this.decodeJwtPayload(this.oauth.getAccessToken());
    return this.extractUserName(accessTokenClaims);
  }

  get accessToken(): string {
    return this.oauth.getAccessToken();
  }

  private async ensureDiscoveryLoaded(): Promise<void> {
    if (this.oauth.tokenEndpoint) {
      return;
    }

    // Deduplicate concurrent discovery calls (e.g. startup init() racing with login()).
    if (!this.discoveryPromise) {
      this.discoveryPromise = this.oauth
        .loadDiscoveryDocument()
        .then(() => undefined)
        .finally(() => {
          this.discoveryPromise = null;
        });
    }

    await this.discoveryPromise;
  }

  private isInvalidCredentialsError(err: unknown): boolean {
    if (err instanceof HttpErrorResponse) {
      return err.status === 400 || err.status === 401;
    }
    if (typeof err === 'object' && err !== null && 'status' in err) {
      const status = (err as { status: unknown }).status;
      return status === 400 || status === 401;
    }
    return false;
  }

  private extractUserName(claims: Record<string, unknown> | null): string {
    if (!claims) {
      return '';
    }
    return (
      (claims['preferred_username'] as string) ||
      (claims['email'] as string) ||
      (claims['name'] as string) ||
      ''
    );
  }

  private decodeJwtPayload(token: string | null | undefined): Record<string, unknown> | null {
    if (!token) {
      return null;
    }
    const parts = token.split('.');
    if (parts.length !== 3) {
      return null;
    }

    try {
      const base64 = parts[1].replace(/-/g, '+').replace(/_/g, '/');
      const padded = base64.padEnd(base64.length + ((4 - (base64.length % 4)) % 4), '=');
      const binary = atob(padded);
      const bytes = Uint8Array.from(binary, (c) => c.charCodeAt(0));
      const json = new TextDecoder().decode(bytes);
      return JSON.parse(json) as Record<string, unknown>;
    } catch {
      return null;
    }
  }
}
