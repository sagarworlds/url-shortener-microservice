import { Component, OnInit } from '@angular/core';
import { RouterLink } from '@angular/router';
import { CommonModule, DatePipe } from '@angular/common';
import { ActivatedRoute } from '@angular/router';
import { AnalyticsService, AnalyticsResponse, DailyClicksResponse } from '../../services/analytics.service';

@Component({
  selector: 'app-analytics',
  imports: [RouterLink, CommonModule, DatePipe],
  templateUrl: './analytics.component.html',
  styleUrls: ['./analytics.component.scss'],
})
export class AnalyticsComponent implements OnInit {
  code = '';
  stats: AnalyticsResponse | null = null;
  loading = false;
  error = '';

  constructor(
    private route: ActivatedRoute,
    private analyticsService: AnalyticsService,
  ) {}

  ngOnInit(): void {
    this.code = this.route.snapshot.paramMap.get('code') ?? '';
    if (this.code) {
      this.loadStats();
    }
  }

  private loadStats(): void {
    this.loading = true;
    this.error = '';

    this.analyticsService.getStats(this.code).subscribe({
      next: (data) => {
        this.stats = data;
        this.loading = false;
      },
      error: (err) => {
        this.error =
          err.status === 404
            ? `No analytics found for code "${this.code}".`
            : err.error?.title || 'Failed to load analytics.';
        this.loading = false;
      },
    });
  }

  get peakDay(): DailyClicksResponse | null {
    if (!this.stats?.dailyClicks.length) return null;
    return this.stats.dailyClicks.reduce((prev, curr) =>
      curr.count > prev.count ? curr : prev,
    );
  }

  barHeight(count: number): number {
    const max = this.peakDay?.count ?? 1;
    return max > 0 ? Math.max(4, (count / max) * 100) : 4;
  }
}
