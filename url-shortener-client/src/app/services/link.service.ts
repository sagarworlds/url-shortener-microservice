import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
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

  constructor(private http: HttpClient) {}

  create(req: CreateLinkRequest): Observable<LinkResponse> {
    return this.http.post<LinkResponse>(this.base, req);
  }

  private itemUrl(code: string): string {
    // Encode the path segment so ?, #, /, %, and whitespace cannot inject queries or alter path routing.
    return `${this.base}/${encodeURIComponent(code)}`;
  }

  get(code: string): Observable<LinkResponse> {
    return this.http.get<LinkResponse>(this.itemUrl(code));
  }

  delete(code: string): Observable<void> {
    return this.http.delete<void>(this.itemUrl(code));
  }
}
