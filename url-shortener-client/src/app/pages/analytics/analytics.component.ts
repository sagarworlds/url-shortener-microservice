import { ChangeDetectorRef, Component, DestroyRef, OnInit, inject } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { CommonModule, DatePipe } from '@angular/common';
import { EMPTY, catchError, map, switchMap } from 'rxjs';
import {
  AnalyticsService,
  AnalyticsResponse,
  DailyClicksResponse,
} from '../../services/analytics.service';
import { getApiErrorMessage } from '../../utils/http-error.util';

@Component({
  selector: 'app-analytics',
  imports: [RouterLink, CommonModule, DatePipe],
  templateUrl: './analytics.component.html',
  styleUrls: ['./analytics.component.scss'],
})
export class AnalyticsComponent implements OnInit {
  private readonly destroyRef = inject(DestroyRef);
  private readonly cdr = inject(ChangeDetectorRef);

  code = '';
  stats: AnalyticsResponse | null = null;
  loading = false;
  error = '';

  constructor(
    private route: ActivatedRoute,
    private analyticsService: AnalyticsService,
  ) {}

  ngOnInit(): void {
    this.route.paramMap
      .pipe(
        map((params) => params.get('code') ?? ''),
        switchMap((code) => {
          this.code = code;
          this.stats = null;
          this.error = '';

          if (!code) {
            this.loading = false;
            this.cdr.markForCheck();
            return EMPTY;
          }

          this.loading = true;
          this.cdr.markForCheck();
          return this.analyticsService.getStats(code).pipe(
            catchError((err) => {
              this.error = getApiErrorMessage(
                err,
                'Failed to load analytics.',
                `No analytics found for code "${code}".`,
              );
              this.loading = false;
              this.cdr.markForCheck();
              return EMPTY;
            }),
          );
        }),
        takeUntilDestroyed(this.destroyRef),
      )
      .subscribe((data) => {
        this.stats = data;
        this.loading = false;
        this.cdr.markForCheck();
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
