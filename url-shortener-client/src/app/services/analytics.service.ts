import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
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

  constructor(private http: HttpClient) {}

  getStats(code: string): Observable<AnalyticsResponse> {
    // Encode the path segment so ?, #, /, %, and whitespace cannot inject queries or alter path routing.
    return this.http.get<AnalyticsResponse>(`${this.base}/${encodeURIComponent(code)}`);
  }
}
