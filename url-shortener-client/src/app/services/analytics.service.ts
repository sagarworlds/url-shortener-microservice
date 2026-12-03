import { Injectable } from '@angular/core';
import { HttpClient, HttpHeaders } from '@angular/common/http';
import { OAuthService } from 'angular-oauth2-oidc';
import { Observable } from 'rxjs';
import { environment } from '../../environments/environment';

export interface DailyClicksResponse {
  date: string;
  count: number;
}

export interface AnalyticsResponse {
  code: string;
  totalClicks: number;
  dailyClicks: DailyClicksResponse[];
}

@Injectable({ providedIn: 'root' })
export class AnalyticsService {
  private readonly base = `${environment.apiBase}/analytics`;

  constructor(private http: HttpClient, private oauth: OAuthService) {}

  private get headers(): HttpHeaders {
    return new HttpHeaders({
      Authorization: `Bearer ${this.oauth.getAccessToken()}`,
    });
  }

  getStats(code: string): Observable<AnalyticsResponse> {
    // Encode the path segment so ?, #, /, %, and whitespace cannot inject queries or alter path routing.
    return this.http.get<AnalyticsResponse>(`${this.base}/${encodeURIComponent(code)}`, {
      headers: this.headers,
    });
  }
}
