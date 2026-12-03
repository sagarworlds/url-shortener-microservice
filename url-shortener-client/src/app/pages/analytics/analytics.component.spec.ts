import { HttpErrorResponse } from '@angular/common/http';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, ParamMap, convertToParamMap, provideRouter } from '@angular/router';
import { BehaviorSubject, Observable, Subject, of, throwError } from 'rxjs';
import { vi } from 'vitest';
import { AnalyticsComponent } from './analytics.component';
import { AnalyticsResponse, AnalyticsService } from '../../services/analytics.service';
import { SESSION_EXPIRED_MESSAGE } from '../../utils/http-error.util';

describe('AnalyticsComponent', () => {
  let fixture: ComponentFixture<AnalyticsComponent>;
  let component: AnalyticsComponent;
  let host: HTMLElement;
  let paramMap$: BehaviorSubject<ParamMap>;
  let getStatsSpy: ReturnType<typeof vi.fn>;

  const statsFor = (code: string, totalClicks: number): AnalyticsResponse => ({
    code,
    totalClicks,
    dailyClicks: [{ date: '2026-12-01', count: totalClicks }],
  });

  beforeEach(async () => {
    paramMap$ = new BehaviorSubject<ParamMap>(convertToParamMap({ code: 'codeA' }));
    getStatsSpy = vi.fn().mockReturnValue(of(statsFor('codeA', 12)));

    await TestBed.configureTestingModule({
      imports: [AnalyticsComponent],
      providers: [
        provideRouter([]),
        {
          provide: ActivatedRoute,
          useValue: {
            paramMap: paramMap$.asObservable(),
          },
        },
        {
          provide: AnalyticsService,
          useValue: {
            getStats: getStatsSpy,
          },
        },
      ],
    }).compileComponents();

    fixture = TestBed.createComponent(AnalyticsComponent);
    component = fixture.componentInstance;
    host = fixture.nativeElement as HTMLElement;
  });

  it('loads stats for the initial route code param', () => {
    fixture.detectChanges();

    expect(getStatsSpy).toHaveBeenCalledTimes(1);
    expect(getStatsSpy).toHaveBeenCalledWith('codeA');
    expect(component.code).toBe('codeA');
    expect(component.loading).toBe(false);
    expect(component.error).toBe('');
    expect(component.stats?.totalClicks).toBe(12);
    expect(host.querySelector('h2 code')?.textContent).toBe('codeA');
    expect(host.querySelector('.stat-value')?.textContent).toBe('12');
  });

  it('reloads stats and resets stale stats when paramMap changes', () => {
    const codeB$ = new Subject<AnalyticsResponse>();
    getStatsSpy
      .mockReturnValueOnce(of(statsFor('codeA', 12)))
      .mockReturnValueOnce(codeB$.asObservable());

    fixture.detectChanges();
    expect(component.stats?.totalClicks).toBe(12);

    paramMap$.next(convertToParamMap({ code: 'codeB' }));
    fixture.detectChanges();

    expect(getStatsSpy).toHaveBeenCalledTimes(2);
    expect(getStatsSpy).toHaveBeenLastCalledWith('codeB');
    expect(component.code).toBe('codeB');
    expect(component.stats).toBeNull();
    expect(component.loading).toBe(true);
    expect(component.error).toBe('');
    expect(host.querySelector('.summary-grid')).toBeNull();
    expect(host.querySelector('.state-message')?.textContent).toContain('Loading analytics');

    codeB$.next(statsFor('codeB', 42));
    codeB$.complete();
    fixture.detectChanges();

    expect(component.loading).toBe(false);
    expect(component.stats?.code).toBe('codeB');
    expect(component.stats?.totalClicks).toBe(42);
    expect(host.querySelector('h2 code')?.textContent).toBe('codeB');
    expect(host.querySelector('.stat-value')?.textContent).toBe('42');
  });

  it('cancels superseded in-flight request when route code switches rapidly', () => {
    let codeAUnsubscribed = false;
    let codeAObsObserver: { next: (value: AnalyticsResponse) => void } | null = null;

    const codeA$ = new Observable<AnalyticsResponse>((observer) => {
      codeAObsObserver = observer;
      return () => {
        codeAUnsubscribed = true;
      };
    });
    const codeB$ = new Subject<AnalyticsResponse>();

    getStatsSpy.mockReturnValueOnce(codeA$).mockReturnValueOnce(codeB$.asObservable());

    fixture.detectChanges();
    expect(component.loading).toBe(true);
    expect(codeAUnsubscribed).toBe(false);

    paramMap$.next(convertToParamMap({ code: 'codeB' }));
    fixture.detectChanges();

    expect(codeAUnsubscribed).toBe(true);
    expect(component.code).toBe('codeB');
    expect(component.loading).toBe(true);

    // Even if a late emission were pushed to the cancelled observable, state must remain unaffected.
    codeAObsObserver!.next(statsFor('codeA', 999));
    expect(component.stats).toBeNull();
    expect(component.loading).toBe(true);

    codeB$.next(statsFor('codeB', 7));
    codeB$.complete();
    fixture.detectChanges();

    expect(component.stats?.code).toBe('codeB');
    expect(component.stats?.totalClicks).toBe(7);
    expect(component.loading).toBe(false);
  });

  it('clears prior error and keeps paramMap subscription alive after a failed request', () => {
    getStatsSpy
      .mockReturnValueOnce(throwError(() => ({ status: 404 })))
      .mockReturnValueOnce(of(statsFor('codeB', 25)));

    fixture.detectChanges();

    expect(component.code).toBe('codeA');
    expect(component.loading).toBe(false);
    expect(component.stats).toBeNull();
    expect(component.error).toBe('No analytics found for code "codeA".');

    paramMap$.next(convertToParamMap({ code: 'codeB' }));
    fixture.detectChanges();

    expect(getStatsSpy).toHaveBeenCalledTimes(2);
    expect(component.code).toBe('codeB');
    expect(component.error).toBe('');
    expect(component.loading).toBe(false);
    expect(component.stats?.totalClicks).toBe(25);
  });

  it('sets session expired message and clears loading on 401 with empty body', () => {
    getStatsSpy.mockReturnValueOnce(
      throwError(() => new HttpErrorResponse({ status: 401, statusText: 'Unauthorized', error: null })),
    );

    fixture.detectChanges();

    expect(component.code).toBe('codeA');
    expect(component.loading).toBe(false);
    expect(component.stats).toBeNull();
    expect(component.error).toBe(SESSION_EXPIRED_MESSAGE);
  });

  it('clears prior stats when the next route code fails', () => {
    getStatsSpy
      .mockReturnValueOnce(of(statsFor('codeA', 12)))
      .mockReturnValueOnce(throwError(() => ({ status: 500, error: { title: 'Server error' } })));

    fixture.detectChanges();
    expect(component.stats?.totalClicks).toBe(12);

    paramMap$.next(convertToParamMap({ code: 'codeB' }));
    fixture.detectChanges();

    expect(component.code).toBe('codeB');
    expect(component.stats).toBeNull();
    expect(component.loading).toBe(false);
    expect(component.error).toBe('Server error');
    expect(host.querySelector('.summary-grid')).toBeNull();
    expect(host.querySelector('.error-banner')?.textContent).toContain('Server error');
  });

  it('handles empty code param cleanly without leaving loading true', () => {
    fixture.detectChanges();
    expect(getStatsSpy).toHaveBeenCalledTimes(1);

    paramMap$.next(convertToParamMap({}));
    fixture.detectChanges();

    expect(getStatsSpy).toHaveBeenCalledTimes(1);
    expect(component.code).toBe('');
    expect(component.stats).toBeNull();
    expect(component.error).toBe('');
    expect(component.loading).toBe(false);
  });

  it('unsubscribes from paramMap and cancels in-flight request on destroy', () => {
    let requestUnsubscribed = false;
    const pending$ = new Observable<AnalyticsResponse>(() => {
      return () => {
        requestUnsubscribed = true;
      };
    });
    getStatsSpy.mockReturnValueOnce(pending$);

    fixture.detectChanges();
    expect(paramMap$.observed).toBe(true);
    expect(requestUnsubscribed).toBe(false);

    fixture.destroy();

    expect(requestUnsubscribed).toBe(true);
    expect(paramMap$.observed).toBe(false);
  });
});
