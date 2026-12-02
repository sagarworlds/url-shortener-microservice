import { Injectable } from '@angular/core';
import { OAuthService, AuthConfig } from 'angular-oauth2-oidc';
import { environment } from '../../environments/environment';

@Injectable({ providedIn: 'root' })
export class AuthService {
  constructor(private oauth: OAuthService) {}

  configure(): void {
    const config: AuthConfig = {
      issuer: environment.auth.issuer,
      clientId: environment.auth.clientId,
      scope: environment.auth.scope,
      requireHttps: environment.auth.requireHttps,
      showDebugInformation: environment.auth.showDebugInformation,
      oidc: false, // password grant — no discovery redirect needed
    };
    this.oauth.configure(config);
  }

  async init(): Promise<void> {
    try {
      await this.oauth.loadDiscoveryDocument();
    } catch {
      // Discovery may fail if Keycloak is not yet running — ignore
    }
  }

  /**
   * Login using Resource Owner Password Credentials grant.
   * Matches: curl ... -d grant_type=password -d client_id=shortener-api -d username=alice -d password=alice
   */
  async login(username: string, password: string): Promise<boolean> {
    try {
      await this.oauth.fetchTokenUsingPasswordFlow(username, password);
      return true;
    } catch {
      return false;
    }
  }

  logout(): void {
    this.oauth.logOut();
  }

  get isLoggedIn(): boolean {
    return this.oauth.hasValidAccessToken();
  }

  get userName(): string {
    const claims = this.oauth.getIdentityClaims() as Record<string, unknown>;
    if (!claims) return '';
    return (claims['preferred_username'] as string) ||
           (claims['email'] as string) || '';
  }

  get accessToken(): string {
    return this.oauth.getAccessToken();
  }
}
