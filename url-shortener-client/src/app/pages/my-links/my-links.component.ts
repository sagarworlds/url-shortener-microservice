import { ChangeDetectorRef, Component, DestroyRef, inject } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { RouterLink, Router } from '@angular/router';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { EMPTY, Subject, catchError, switchMap, tap } from 'rxjs';
import { LinkService, LinkResponse } from '../../services/link.service';
import { getApiErrorMessage } from '../../utils/http-error.util';

@Component({
  selector: 'app-my-links',
  imports: [RouterLink, CommonModule, FormsModule],
  templateUrl: './my-links.component.html',
  styleUrls: ['./my-links.component.scss'],
})
export class MyLinksComponent {
  lookupCode = '';
  lookedUpLink: LinkResponse | null = null;
  loading = false;
  error = '';
  deleteCode = '';
  deleting = false;

  private readonly cdr = inject(ChangeDetectorRef);
  private readonly destroyRef = inject(DestroyRef);
  private readonly lookupRequests$ = new Subject<string>();

  constructor(private linkService: LinkService, private router: Router) {
    this.lookupRequests$
      .pipe(
        switchMap((code) =>
          this.linkService.get(code).pipe(
            tap((link) => {
              this.lookedUpLink = link;
              this.loading = false;
              this.cdr.markForCheck();
            }),
            catchError((err) => {
              this.error = getApiErrorMessage(
                err,
                'Failed to look up link.',
                `No link found with code "${code}".`,
              );
              this.loading = false;
              this.cdr.markForCheck();
              return EMPTY;
            }),
          ),
        ),
        takeUntilDestroyed(this.destroyRef),
      )
      .subscribe();
  }

  lookup(): void {
    const code = this.lookupCode.trim();
    if (!code) return;
    this.loading = true;
    this.error = '';
    this.lookedUpLink = null;
    this.cdr.markForCheck();
    this.lookupRequests$.next(code);
  }

  confirmDelete(code: string): void {
    if (this.deleting) return;
    this.deleteCode = code;
    this.cdr.markForCheck();
  }

  cancelDelete(): void {
    if (this.deleting) return;
    this.deleteCode = '';
    this.cdr.markForCheck();
  }

  doDelete(): void {
    if (this.deleting || !this.deleteCode) return;
    this.deleting = true;
    this.error = '';
    this.cdr.markForCheck();
    this.linkService
      .delete(this.deleteCode)
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: () => {
          this.deleting = false;
          this.deleteCode = '';
          this.lookedUpLink = null;
          this.lookupCode = '';
          this.cdr.markForCheck();
        },
        error: (err) => {
          this.error = getApiErrorMessage(err, 'Failed to delete link.');
          this.deleting = false;
          this.deleteCode = '';
          this.cdr.markForCheck();
        },
      });
  }
}
