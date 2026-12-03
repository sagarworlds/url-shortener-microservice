import { Injectable } from '@angular/core';
import { HttpClient, HttpHeaders } from '@angular/common/http';
import { OAuthService } from 'angular-oauth2-oidc';
import { Observable } from 'rxjs';
import { environment } from '../../environments/environment';

export interface LinkResponse {
  code: string;
  shortUrl: string;
  url: string;
  expiresAt: string | null;
}

export interface CreateLinkRequest {
  url: string;
  alias?: string | null;
  expiresAt?: string | null;
}

@Injectable({ providedIn: 'root' })
export class LinkService {
  private readonly base = `${environment.apiBase}/links`;

  constructor(private http: HttpClient, private oauth: OAuthService) {}

  private get headers(): HttpHeaders {
    return new HttpHeaders({
      Authorization: `Bearer ${this.oauth.getAccessToken()}`,
      'Content-Type': 'application/json',
    });
  }

  create(req: CreateLinkRequest): Observable<LinkResponse> {
    return this.http.post<LinkResponse>(this.base, req, {
      headers: this.headers,
    });
  }

  private itemUrl(code: string): string {
    // Encode the path segment so ?, #, /, %, and whitespace cannot inject queries or alter path routing.
    return `${this.base}/${encodeURIComponent(code)}`;
  }

  get(code: string): Observable<LinkResponse> {
    return this.http.get<LinkResponse>(this.itemUrl(code), {
      headers: this.headers,
    });
  }

  delete(code: string): Observable<void> {
    return this.http.delete<void>(this.itemUrl(code), {
      headers: this.headers,
    });
  }
}
